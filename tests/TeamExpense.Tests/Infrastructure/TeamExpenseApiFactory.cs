using System.Collections.Concurrent;
using System.Net.Http.Headers;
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
/// Spins up the real API against isolated temporary Master and per-tenant SQLite databases per factory instance.
/// Supports shared root directories for restart-recovery tests while cleaning up only temporary directories created by the factory.
/// </summary>
public sealed class TeamExpenseApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly string _tempRootDirectory;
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
        : this(existingRootDirectory: null, disableOutboxWorker: false, configOverrides: null, configureTestServices: null)
    {
    }

    private TeamExpenseApiFactory(
        string? existingRootDirectory,
        bool disableOutboxWorker,
        Dictionary<string, string?>? configOverrides,
        Action<IServiceCollection>? configureTestServices)
    {
        _disableOutboxWorker = disableOutboxWorker;
        _configOverrides = configOverrides ?? new Dictionary<string, string?>(StringComparer.Ordinal);
        _configureTestServices = configureTestServices;

        if (string.IsNullOrWhiteSpace(existingRootDirectory))
        {
            _tempRootDirectory = Path.Combine(Path.GetTempPath(), "teamexpense-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRootDirectory);
            _ownsTempDirectory = true;
        }
        else
        {
            _tempRootDirectory = Path.GetFullPath(existingRootDirectory);
            Directory.CreateDirectory(_tempRootDirectory);
            _ownsTempDirectory = false;
        }

        MasterDatabasePath = Path.Combine(_tempRootDirectory, "master-test.db");
        TenantDatabaseRootPath = Path.Combine(_tempRootDirectory, "tenants");
    }

    public string RootDirectory => _tempRootDirectory;
    public string MasterDatabasePath { get; }
    public string TenantDatabaseRootPath { get; }
    public string MasterConnectionString => $"Data Source={MasterDatabasePath}";
    public ConcurrentQueue<string> CapturedLogs { get; } = new();

    public static TeamExpenseApiFactory Create(
        string? existingRootDirectory = null,
        bool disableOutboxWorker = false,
        Dictionary<string, string?>? configOverrides = null,
        Action<IServiceCollection>? configureTestServices = null) =>
        new(existingRootDirectory, disableOutboxWorker, configOverrides, configureTestServices);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");

        builder.ConfigureAppConfiguration((_, config) =>
        {
            var settings = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["ConnectionStrings:MasterConnection"] = MasterConnectionString,
                ["Tenancy:TenantDatabaseDirectory"] = TenantDatabaseRootPath,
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

    public MasterDbContext CreateMasterDbContext() =>
        Services.GetRequiredService<IDbContextFactory<MasterDbContext>>().CreateDbContext();

    public string GetTenantDatabaseName(Guid companyId)
    {
        using var masterDb = CreateMasterDbContext();
        return masterDb.Companies
            .AsNoTracking()
            .Where(c => c.Id == companyId)
            .Select(c => c.DatabaseName)
            .Single();
    }

    public string GetTenantDatabasePath(Guid companyId)
    {
        var dbName = GetTenantDatabaseName(companyId);
        return Services.GetRequiredService<TenantPathResolver>().ValidateAndResolvePath(dbName);
    }

    public string GetTenantConnectionString(Guid companyId)
    {
        var dbName = GetTenantDatabaseName(companyId);
        return Services.GetRequiredService<TenantPathResolver>().ResolveExistingDatabase(companyId, dbName).ConnectionString;
    }

    public TenantDbContext CreateTenantDbContext(Guid companyId)
    {
        var dbName = GetTenantDatabaseName(companyId);
        return Services.GetRequiredService<ISystemTenantDbContextFactory>().CreateExistingDbContext(companyId, dbName);
    }

    public Task InitializeAsync()
    {
        _ = Services;
        return Task.CompletedTask;
    }

    public new async Task DisposeAsync()
    {
        await base.DisposeAsync();
        SqliteConnection.ClearAllPools();

        if (_ownsTempDirectory && Directory.Exists(_tempRootDirectory))
        {
            Directory.Delete(_tempRootDirectory, recursive: true);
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

                    endpoints.MapGet("/__test/approver-only", [Authorize(Policy = AppPermissions.Approver)] () =>
                        Results.Ok(new { authorized = true }));

                    endpoints.MapGet("/__test/expenses", [Authorize] async (ITenantDbContextFactory tenantDbFactory, CancellationToken ct) =>
                    {
                        await using var db = await tenantDbFactory.CreateDbContextAsync(ct);
                        var rows = await db.Expenses
                            .AsNoTracking()
                            .Select(e => new { e.Id, e.CompanyId, e.Description })
                            .ToListAsync(ct);
                        return Results.Ok(rows);
                    });

                    endpoints.MapPost("/__test/expenses/write-for-company", [Authorize] async (
                        WriteCompanyRequest request,
                        ITenantContext tenant,
                        ITenantDbContextFactory tenantDbFactory,
                        CancellationToken ct) =>
                    {
                        await using var db = await tenantDbFactory.CreateDbContextAsync(ct);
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
