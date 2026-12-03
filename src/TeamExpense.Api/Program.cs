using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TeamExpense.Api.Auth;
using TeamExpense.Api.Background;
using TeamExpense.Api.Data;
using TeamExpense.Api.Exceptions;
using TeamExpense.Api.OpenApi;
using TeamExpense.Api.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<DemoAuthOptions>(
    builder.Configuration.GetSection(DemoAuthOptions.SectionName));
builder.Services.Configure<OutboxOptions>(
    builder.Configuration.GetSection(OutboxOptions.SectionName));
builder.Services.Configure<WebhookOptions>(
    builder.Configuration.GetSection(WebhookOptions.SectionName));
builder.Services.Configure<CategorySuggestionOptions>(
    builder.Configuration.GetSection(CategorySuggestionOptions.SectionName));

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
builder.Services.AddScoped<DatabaseInitializer>();
builder.Services.AddScoped<IDuplicateDetector, DuplicateDetector>();
builder.Services.AddSingleton<MonthlyTotalLockStore>();
builder.Services.AddScoped<IMonthlyTotalCache, MonthlyTotalCache>();
builder.Services.AddScoped<IExpenseService, ExpenseService>();
builder.Services.AddScoped<IPaymentWebhookService, PaymentWebhookService>();
builder.Services.AddSingleton<ICategoryModel, MockKeywordCategoryModel>();
builder.Services.AddScoped<ICategorySuggester, ResilientCategorySuggester>();

builder.Services.AddScoped<IApprovalNotificationSender, LoggingApprovalNotificationSender>();
builder.Services.AddScoped<IOutboxProcessor, OutboxProcessor>();
builder.Services.AddHostedService<OutboxProcessorHostedService>();

builder.Services
    .AddAuthentication(ApiKeyAuthenticationHandler.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(
        ApiKeyAuthenticationHandler.SchemeName,
        _ => { });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(ApiKeyAuthenticationHandler.ApproverPermission, policy =>
        policy.RequireAuthenticatedUser()
              .RequireClaim(HttpTenantContext.PermissionClaimType, ApiKeyAuthenticationHandler.ApproverPermission));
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
            "Demo API-key authentication is ENABLED with {KeyCount} configured local demo credentials. Do not use DemoAuth in production.",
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

app.MapControllers();

app.Run();

public partial class Program;
