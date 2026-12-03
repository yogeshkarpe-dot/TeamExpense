using System.Net.Http.Headers;
using System.Collections.Concurrent;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TeamExpense.Api.Auth;
using TeamExpense.Api.Background;
using TeamExpense.Api.Data;
using TeamExpense.Api.Domain;
using TeamExpense.Api.Exceptions;

namespace TeamExpense.Tests.Infrastructure;

/// <summary>
/// Spins up the real API against an isolated, file-backed SQLite database per factory instance.
/// Registers minimal /__test/* endpoints solely within the test host to exercise auth, policies,
/// global query filters, and write validation end-to-end without polluting production code.
/// </summary>
public sealed class TeamExpenseApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly string _tempDirectory;
    private readonly bool _ownsTempDirectory;
    private readonly bool _disableOutboxWorker;
    private readonly Dictionary<string, string?> _configOverrides;
    private readonly Action<IServiceCollection>? _configureTestServices;

    public const string AcmeEmployeeKey = "demo-acme-employee-key";
    public const string AcmeApproverKey = "demo-acme-approver-key";
    public const string GlobexEmployeeKey = "demo-globex-employee-key";
    public const string GlobexApproverKey = "demo-globex-approver-key";
    public const string DemoSeedPassword = "DemoPassword123!";
    public const string WebhookSecret = "demo-payment-webhook-secret";
    public const string TestJwtSigningKey = "test-only-256-bit-signing-key-for-team-expense-integration-tests";

    public TeamExpenseApiFactory()
        : this(existingDatabasePath: null, disableOutboxWorker: false, configOverrides: null, configureTestServices: null)
    {
    }

    private TeamExpenseApiFactory(
        string? existingDatabasePath,
        bool disableOutboxWorker,
        Dictionary<string, string?>? configOverrides,
        Action<IServiceCollection>? configureTestServices)
    {
        _disableOutboxWorker = disableOutboxWorker;
        _configOverrides = configOverrides ?? new Dictionary<string, string?>(StringComparer.Ordinal);
        _configureTestServices = configureTestServices;

        if (string.IsNullOrWhiteSpace(existingDatabasePath))
        {
            _tempDirectory = Path.Combine(Path.GetTempPath(), "teamexpense-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDirectory);
            DatabasePath = Path.Combine(_tempDirectory, "teamexpense-test.db");
            _ownsTempDirectory = true;
        }
        else
        {
            _tempDirectory = Path.GetDirectoryName(existingDatabasePath)!;
            DatabasePath = existingDatabasePath;
            _ownsTempDirectory = false;
        }
    }

    public string DatabasePath { get; }
    public string ConnectionString => $"Data Source={DatabasePath}";
    public ConcurrentQueue<string> CapturedLogs { get; } = new();

    public static TeamExpenseApiFactory Create(
        string? existingDatabasePath = null,
        bool disableOutboxWorker = false,
        Dictionary<string, string?>? configOverrides = null,
        Action<IServiceCollection>? configureTestServices = null) =>
        new(existingDatabasePath, disableOutboxWorker, configOverrides, configureTestServices);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");

        builder.ConfigureAppConfiguration((_, config) =>
        {
            var settings = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["ConnectionStrings:DefaultConnection"] = ConnectionString,
                ["Outbox:PollingIntervalMs"] = "100",
                ["Webhook:Secret"] = WebhookSecret,
                ["Jwt:SigningKey"] = TestJwtSigningKey,
                ["Jwt:Issuer"] = "TeamExpense.Api",
                ["Jwt:Audience"] = "TeamExpense.Client",
                ["Jwt:ExpirationMinutes"] = "60",
                ["DemoAuth:SeededUserPassword"] = DemoSeedPassword
            };

            foreach (var kvp in _configOverrides)
            {
                settings[kvp.Key] = kvp.Value;
            }

            config.AddInMemoryCollection(settings);
        });

        builder.ConfigureLogging(logging =>
        {
            logging.AddProvider(new CapturingLoggerProvider(CapturedLogs));
        });

        builder.ConfigureServices(services =>
        {
            services.AddTransient<IStartupFilter, TestProbeStartupFilter>();

            if (_disableOutboxWorker)
            {
                var hostedDescriptors = services
                    .Where(d => d.ServiceType == typeof(IHostedService) &&
                                d.ImplementationType == typeof(OutboxProcessorHostedService))
                    .ToArray();

                foreach (var descriptor in hostedDescriptors)
                {
                    services.Remove(descriptor);
                }
            }

            _configureTestServices?.Invoke(services);
        });
    }

    public HttpClient CreateAuthenticatedClient(string apiKey)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add(ApiKeyAuthenticationHandler.HeaderName, apiKey);
        return client;
    }

    public HttpClient CreateBearerClient(string accessToken)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return client;
    }

    public AppDbContext CreateSystemDbContext() =>
        Services.GetRequiredService<ISystemDbContextFactory>().CreateDbContext();

    public Task InitializeAsync()
    {
        // Force host creation so migrations and seed data run immediately.
        _ = Services;
        return Task.CompletedTask;
    }

    public new async Task DisposeAsync()
    {
        await base.DisposeAsync();
        SqliteConnection.ClearAllPools();

        if (_ownsTempDirectory && Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }

    private sealed class CapturingLoggerProvider(ConcurrentQueue<string> logs) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, logs);
        public void Dispose() { }

        private sealed class CapturingLogger(string category, ConcurrentQueue<string> logs) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (!IsEnabled(logLevel))
                {
                    return;
                }

                logs.Enqueue($"[{logLevel}] {category}: {formatter(state, exception)}");
            }
        }
    }

    private sealed class TestProbeStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        {
            return app =>
            {
                next(app);

                app.UseEndpoints(endpoints =>
                {
                    endpoints.MapGet("/__test/whoami", [Authorize] (ITenantContext tenant) =>
                        Results.Ok(new
                        {
                            tenant.CompanyId,
                            tenant.UserId,
                            tenant.Permissions
                        }));

                    endpoints.MapGet("/__test/approver-only", [Authorize(Policy = ApiKeyAuthenticationHandler.ApproverPermission)] () =>
                        Results.Ok(new { authorized = true }));

                    endpoints.MapGet("/__test/expenses", [Authorize] async (AppDbContext db, CancellationToken ct) =>
                    {
                        var rows = await db.Expenses
                            .AsNoTracking()
                            .Select(e => new { e.Id, e.CompanyId, e.Description })
                            .ToListAsync(ct);
                        return Results.Ok(rows);
                    });

                    endpoints.MapPost("/__test/expenses/write-for-company", [Authorize] async (
                        WriteCompanyRequest request,
                        ITenantContext tenant,
                        AppDbContext db,
                        CancellationToken ct) =>
                    {
                        var now = DateTime.UtcNow;
                        db.Expenses.Add(new Expense
                        {
                            Id = Guid.NewGuid(),
                            CompanyId = request.TargetCompanyId,
                            SubmittedByUserId = tenant.UserId,
                            AmountMinorUnits = 1500,
                            Currency = "USD",
                            ExpenseDate = new DateOnly(2026, 12, 1),
                            Description = "Probe expense",
                            Category = "Travel",
                            Status = ExpenseStatus.Pending,
                            CreatedAtUtc = now,
                            UpdatedAtUtc = now,
                            ConcurrencyToken = Guid.NewGuid()
                        });

                        await db.SaveChangesAsync(ct);
                        return Results.Created("/__test/expenses", new { ok = true });
                    });

                    endpoints.MapGet("/__test/conflict", [AllowAnonymous] () =>
                    {
                        throw new ConflictException("Simulated conflict error.");
                    });
                });
            };
        }
    }

    public sealed record WriteCompanyRequest(Guid TargetCompanyId);
}
