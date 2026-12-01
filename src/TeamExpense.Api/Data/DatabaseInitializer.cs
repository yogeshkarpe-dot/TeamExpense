using Microsoft.EntityFrameworkCore;
using TeamExpense.Api.Domain;

namespace TeamExpense.Api.Data;

public static class DemoSeedIds
{
    public static readonly Guid AcmeCompanyId = Guid.Parse("11111111-1111-1111-1111-111111111100");
    public static readonly Guid AcmeEmployeeId = Guid.Parse("11111111-1111-1111-1111-111111111101");
    public static readonly Guid AcmeApproverId = Guid.Parse("11111111-1111-1111-1111-111111111102");

    public static readonly Guid GlobexCompanyId = Guid.Parse("22222222-2222-2222-2222-222222222200");
    public static readonly Guid GlobexEmployeeId = Guid.Parse("22222222-2222-2222-2222-222222222201");
    public static readonly Guid GlobexApproverId = Guid.Parse("22222222-2222-2222-2222-222222222202");
}

/// <summary>
/// Applies EF Core migrations and idempotently seeds two demo companies with an employee and approver each.
/// </summary>
public sealed class DatabaseInitializer
{
    private readonly ISystemDbContextFactory _systemDbFactory;
    private readonly ILogger<DatabaseInitializer> _logger;

    public DatabaseInitializer(
        ISystemDbContextFactory systemDbFactory,
        ILogger<DatabaseInitializer> logger)
    {
        _systemDbFactory = systemDbFactory;
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var db = _systemDbFactory.CreateDbContext();

        await db.Database.MigrateAsync(cancellationToken);

        // Enable WAL mode once at startup for better concurrent read/write behavior in SQLite.
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode = WAL;", cancellationToken);

        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        var companies = new[]
        {
            new Company
            {
                Id = DemoSeedIds.AcmeCompanyId,
                Slug = "acme",
                Name = "Acme Corp",
                CreatedAtUtc = now
            },
            new Company
            {
                Id = DemoSeedIds.GlobexCompanyId,
                Slug = "globex",
                Name = "Globex Inc",
                CreatedAtUtc = now
            }
        };

        // Startup seeding runs outside a tenant HTTP request and inspects all seeded companies/users.
        var existingCompanyIds = await db.Companies
            .IgnoreQueryFilters()
            .Select(c => c.Id)
            .ToListAsync(cancellationToken);

        var missingCompanies = companies
            .Where(c => !existingCompanyIds.Contains(c.Id))
            .ToArray();

        if (missingCompanies.Length > 0)
        {
            await db.Companies.AddRangeAsync(missingCompanies, cancellationToken);
        }

        var users = new[]
        {
            new User
            {
                Id = DemoSeedIds.AcmeEmployeeId,
                CompanyId = DemoSeedIds.AcmeCompanyId,
                Email = "alice@acme.example",
                DisplayName = "Alice Employee (Acme)",
                Role = "Employee",
                CreatedAtUtc = now
            },
            new User
            {
                Id = DemoSeedIds.AcmeApproverId,
                CompanyId = DemoSeedIds.AcmeCompanyId,
                Email = "bob@acme.example",
                DisplayName = "Bob Approver (Acme)",
                Role = "Approver",
                CreatedAtUtc = now
            },
            new User
            {
                Id = DemoSeedIds.GlobexEmployeeId,
                CompanyId = DemoSeedIds.GlobexCompanyId,
                Email = "carol@globex.example",
                DisplayName = "Carol Employee (Globex)",
                Role = "Employee",
                CreatedAtUtc = now
            },
            new User
            {
                Id = DemoSeedIds.GlobexApproverId,
                CompanyId = DemoSeedIds.GlobexCompanyId,
                Email = "dave@globex.example",
                DisplayName = "Dave Approver (Globex)",
                Role = "Approver",
                CreatedAtUtc = now
            }
        };

        var existingUserIds = await db.Users
            .IgnoreQueryFilters()
            .Select(u => u.Id)
            .ToListAsync(cancellationToken);

        var missingUsers = users
            .Where(u => !existingUserIds.Contains(u.Id))
            .ToArray();

        if (missingUsers.Length > 0)
        {
            await db.Users.AddRangeAsync(missingUsers, cancellationToken);
        }

        if (missingCompanies.Length > 0 || missingUsers.Length > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation(
                "Database initialized and seeded ({CompanyCount} new companies, {UserCount} new users).",
                missingCompanies.Length, missingUsers.Length);
        }
        else
        {
            _logger.LogInformation("Database initialized; seed data already present.");
        }
    }
}

