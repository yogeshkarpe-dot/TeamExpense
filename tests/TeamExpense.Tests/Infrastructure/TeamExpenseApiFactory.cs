using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TeamExpense.Api.Auth;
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
    private readonly string _databasePath;

    public const string AcmeEmployeeKey = "demo-acme-employee-key";
    public const string AcmeApproverKey = "demo-acme-approver-key";
    public const string GlobexEmployeeKey = "demo-globex-employee-key";
    public const string GlobexApproverKey = "demo-globex-approver-key";

    public TeamExpenseApiFactory()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), "teamexpense-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDirectory);
        _databasePath = Path.Combine(_tempDirectory, "teamexpense-test.db");
    }

    public string ConnectionString => $"Data Source={_databasePath}";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");

        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = ConnectionString
            });
        });

        builder.ConfigureServices(services =>
        {
            services.AddTransient<IStartupFilter, TestProbeStartupFilter>();
        });
    }

    public HttpClient CreateAuthenticatedClient(string apiKey)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add(ApiKeyAuthenticationHandler.HeaderName, apiKey);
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

        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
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

