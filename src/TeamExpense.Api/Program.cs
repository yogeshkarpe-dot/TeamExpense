using System.Globalization;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TeamExpense.Api.Auth;
using TeamExpense.Api.Background;
using TeamExpense.Api.Data;
using TeamExpense.Api.Domain;
using TeamExpense.Api.Dtos;
using TeamExpense.Api.Exceptions;
using TeamExpense.Api.OpenApi;
using TeamExpense.Api.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<DemoAuthOptions>(
    builder.Configuration.GetSection(DemoAuthOptions.SectionName));
builder.Services.Configure<JwtOptions>(
    builder.Configuration.GetSection(JwtOptions.SectionName));
builder.Services.Configure<RateLimitingSettings>(
    builder.Configuration.GetSection(RateLimitingSettings.SectionName));
builder.Services.Configure<OutboxOptions>(
    builder.Configuration.GetSection(OutboxOptions.SectionName));
builder.Services.Configure<WebhookOptions>(
    builder.Configuration.GetSection(WebhookOptions.SectionName));
builder.Services.Configure<GeminiOptions>(
    builder.Configuration.GetSection(GeminiOptions.SectionName));

builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ITenantContext, HttpTenantContext>();
builder.Services.AddSingleton<SqlitePragmaInterceptor>();
builder.Services.AddMemoryCache();

builder.Services.AddDbContext<AppDbContext>((sp, options) =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var connectionString = configuration.GetConnectionString("DefaultConnection")
        ?? "Data Source=teamexpense.db";

    options.UseSqlite(connectionString);
    options.AddInterceptors(sp.GetRequiredService<SqlitePragmaInterceptor>());
}, optionsLifetime: ServiceLifetime.Singleton);

builder.Services.AddSingleton<ISystemDbContextFactory, SystemDbContextFactory>();
builder.Services.AddSingleton<IPasswordHasher<User>, PasswordHasher<User>>();
builder.Services.AddSingleton<JwtSigningKeyProvider>();
builder.Services.AddSingleton<IConfigureOptions<JwtBearerOptions>, ConfigureJwtBearerOptions>();
builder.Services.AddSingleton<IJwtTokenService, JwtTokenService>();

builder.Services.AddScoped<DatabaseInitializer>();
builder.Services.AddScoped<ICompanyOnboardingService, CompanyOnboardingService>();
builder.Services.AddScoped<IAuthService, AuthService>();
builder.Services.AddScoped<IDuplicateDetector, DuplicateDetector>();
builder.Services.AddSingleton<MonthlyTotalLockStore>();
builder.Services.AddScoped<IMonthlyTotalCache, MonthlyTotalCache>();
builder.Services.AddScoped<IExpenseService, ExpenseService>();
builder.Services.AddScoped<IPaymentWebhookService, PaymentWebhookService>();
builder.Services.AddHttpClient<GeminiCategorySuggestionProvider>(client =>
{
    // CategorySuggestionService owns the configurable TimeoutSeconds CTS so incoming caller
    // cancellation and provider timeouts can be distinguished cleanly without premature abort.
    client.Timeout = TimeSpan.FromSeconds(100);
});
builder.Services.AddKeyedTransient<ICategorySuggestionProvider>(
    CategorySuggestionSources.Gemini,
    (sp, _) => sp.GetRequiredService<GeminiCategorySuggestionProvider>());
builder.Services.AddKeyedSingleton<ICategorySuggestionProvider, MockCategorySuggestionProvider>(
    CategorySuggestionSources.Mock);
builder.Services.AddScoped<ICategorySuggestionService, CategorySuggestionService>();

builder.Services.AddScoped<IApprovalNotificationSender, LoggingApprovalNotificationSender>();
builder.Services.AddScoped<IOutboxProcessor, OutboxProcessor>();
builder.Services.AddHostedService<OutboxProcessorHostedService>();

const string defaultAuthScheme = "BearerOrApiKey";

builder.Services
    .AddAuthentication(options =>
    {
        options.DefaultScheme = defaultAuthScheme;
        options.DefaultAuthenticateScheme = defaultAuthScheme;
        options.DefaultChallengeScheme = defaultAuthScheme;
        options.DefaultForbidScheme = defaultAuthScheme;
    })
    .AddPolicyScheme(defaultAuthScheme, "JWT Bearer or Demo API Key", options =>
    {
        options.ForwardDefaultSelector = context =>
        {
            if (context.Request.Headers.TryGetValue("Authorization", out var authHeaders) &&
                authHeaders.Any(v => !string.IsNullOrWhiteSpace(v)))
            {
                return JwtBearerDefaults.AuthenticationScheme;
            }

            if (context.Request.Headers.ContainsKey(ApiKeyAuthenticationHandler.HeaderName))
            {
                return ApiKeyAuthenticationHandler.SchemeName;
            }

            return JwtBearerDefaults.AuthenticationScheme;
        };
    })
    .AddJwtBearer()
    .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(
        ApiKeyAuthenticationHandler.SchemeName,
        _ => { });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(AppPermissions.Approver, policy =>
        policy.RequireAuthenticatedUser()
              .RequireClaim(HttpTenantContext.PermissionClaimType, AppPermissions.Approver));

    options.AddPolicy(AppPermissions.CompanyAdmin, policy =>
        policy.RequireAuthenticatedUser()
              .RequireClaim(HttpTenantContext.PermissionClaimType, AppPermissions.CompanyAdmin));
});

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, _) =>
    {
        context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            context.HttpContext.Response.Headers.RetryAfter =
                ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        }

        var problemDetailsService = context.HttpContext.RequestServices.GetRequiredService<IProblemDetailsService>();
        await problemDetailsService.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = context.HttpContext,
            ProblemDetails = new ProblemDetails
            {
                Status = StatusCodes.Status429TooManyRequests,
                Title = "Too Many Requests",
                Detail = "Too many requests. Please retry after a brief wait.",
                Instance = context.HttpContext.Request.Path
            }
        });
    };

    // Shared global quota limiter applied specifically to the AI category suggestion endpoint
    // after authentication/authorization succeed.
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
    {
        if (!HttpMethods.IsPost(httpContext.Request.Method) ||
            !httpContext.Request.Path.Equals("/api/expenses/suggest-category", StringComparison.OrdinalIgnoreCase) ||
            httpContext.User.Identity?.IsAuthenticated != true)
        {
            return RateLimitPartition.GetNoLimiter("unlimited");
        }

        var settings = httpContext.RequestServices.GetRequiredService<IOptionsMonitor<RateLimitingSettings>>().CurrentValue;
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: "ai-global",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = Math.Max(1, settings.CategorySuggestionGlobalPermitLimit),
                Window = TimeSpan.FromSeconds(Math.Max(1, settings.CategorySuggestionWindowSeconds)),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0,
                AutoReplenishment = true
            });
    });

    options.AddPolicy(RateLimitingPolicies.Registration, httpContext =>
    {
        var settings = httpContext.RequestServices.GetRequiredService<IOptionsMonitor<RateLimitingSettings>>().CurrentValue;
        var partition = httpContext.Connection.RemoteIpAddress?.ToString() ?? "local";
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: $"reg:{partition}",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = Math.Max(1, settings.RegistrationPermitLimit),
                Window = TimeSpan.FromSeconds(Math.Max(1, settings.RegistrationWindowSeconds)),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0,
                AutoReplenishment = true
            });
    });

    options.AddPolicy(RateLimitingPolicies.Login, httpContext =>
    {
        var settings = httpContext.RequestServices.GetRequiredService<IOptionsMonitor<RateLimitingSettings>>().CurrentValue;
        var partition = httpContext.Connection.RemoteIpAddress?.ToString() ?? "local";
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: $"login:{partition}",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = Math.Max(1, settings.LoginPermitLimit),
                Window = TimeSpan.FromSeconds(Math.Max(1, settings.LoginWindowSeconds)),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0,
                AutoReplenishment = true
            });
    });

    options.AddPolicy(RateLimitingPolicies.CategorySuggestion, httpContext =>
    {
        var settings = httpContext.RequestServices.GetRequiredService<IOptionsMonitor<RateLimitingSettings>>().CurrentValue;
        var companyId = httpContext.User.FindFirstValue(HttpTenantContext.CompanyIdClaimType);
        var userId = httpContext.User.FindFirstValue(HttpTenantContext.UserIdClaimType);
        var partition = !string.IsNullOrWhiteSpace(userId)
            ? $"ai-user:{companyId}:{userId}"
            : $"ai-ip:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "local"}";

        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: partition,
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = Math.Max(1, settings.CategorySuggestionPerUserPermitLimit),
                Window = TimeSpan.FromSeconds(Math.Max(1, settings.CategorySuggestionWindowSeconds)),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0,
                AutoReplenishment = true
            });
    });
});

builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
    });

builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddTeamExpenseOpenApi();

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    // Fail fast on startup if JWT signing configuration is invalid/missing outside Development.
    _ = scope.ServiceProvider.GetRequiredService<JwtSigningKeyProvider>();

    var initializer = scope.ServiceProvider.GetRequiredService<DatabaseInitializer>();
    await initializer.InitializeAsync();

    var seedPerfArg = args.FirstOrDefault(a => a.StartsWith("--seed-perf", StringComparison.OrdinalIgnoreCase));
    var runBenchmark = args.Any(a => string.Equals(a, "--benchmark-perf", StringComparison.OrdinalIgnoreCase));

    if (seedPerfArg is not null || runBenchmark)
    {
        var systemDbFactory = scope.ServiceProvider.GetRequiredService<ISystemDbContextFactory>();
        if (seedPerfArg is not null)
        {
            var count = 100_000;
            var parts = seedPerfArg.Split('=', 2);
            if (parts.Length == 2 && int.TryParse(parts[1], out var parsed) && parsed > 0)
            {
                count = parsed;
            }

            await PerformanceSeeder.SeedAsync(systemDbFactory, count);
        }

        if (runBenchmark)
        {
            await PerformanceSeeder.RunBenchmarkAsync(systemDbFactory);
        }

        return;
    }

    var demoAuth = scope.ServiceProvider.GetRequiredService<IOptions<DemoAuthOptions>>().Value;
    if (demoAuth.Enabled)
    {
        app.Logger.LogWarning(
            "Demo authentication is ENABLED with {KeyCount} configured local demo API keys. Do not use DemoAuth in production.",
            demoAuth.ApiKeys.Count);
    }
}

app.UseExceptionHandler();
app.UseStatusCodePages();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/openapi/v1.json", "Team Expense API v1");
        options.RoutePrefix = "swagger";
        options.DocumentTitle = "Team Expense API";
    });
}
else
{
    app.UseHttpsRedirection();
}

app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapControllers();

app.Run();

public partial class Program;
