using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TeamExpense.Api.Auth;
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
/// Applies EF Core migrations safely preserving existing data, and idempotently seeds the two demo
/// companies/accounts ONLY in Development or Testing environments when enabled.
/// </summary>
public sealed class DatabaseInitializer
{
    private readonly ISystemDbContextFactory _systemDbFactory;
    private readonly IHostEnvironment _environment;
    private readonly IOptions<DemoAuthOptions> _demoAuthOptions;
    private readonly IPasswordHasher<User> _passwordHasher;
    private readonly ILogger<DatabaseInitializer> _logger;

    public DatabaseInitializer(
        ISystemDbContextFactory systemDbFactory,
        IHostEnvironment environment,
        IOptions<DemoAuthOptions> demoAuthOptions,
        IPasswordHasher<User> passwordHasher,
        ILogger<DatabaseInitializer> logger)
    {
        _systemDbFactory = systemDbFactory;
        _environment = environment;
        _demoAuthOptions = demoAuthOptions;
        _passwordHasher = passwordHasher;
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var db = _systemDbFactory.CreateDbContext();

        await db.Database.MigrateAsync(cancellationToken);

        // Enable WAL mode once at startup for better concurrent read/write behavior in SQLite.
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode = WAL;", cancellationToken);

        if (!_environment.IsDevelopment() && !_environment.IsEnvironment("Testing"))
        {
            _logger.LogInformation(
                "Database migrated; demo data seeding is restricted to Development and Testing environments.");
            return;
        }

        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        var companies = new[]
        {
            new Company
            {
                Id = DemoSeedIds.AcmeCompanyId,
                Slug = "acme",
                Name = "Acme Corp",
                IsActive = true,
                CreatedAtUtc = now
            },
            new Company
            {
                Id = DemoSeedIds.GlobexCompanyId,
                Slug = "globex",
                Name = "Globex Inc",
                IsActive = true,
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

        var demoPassword = _demoAuthOptions.Value.Enabled
            ? _demoAuthOptions.Value.SeededUserPassword
            : null;

        var seededUsers = new[]
        {
            new User
            {
                Id = DemoSeedIds.AcmeEmployeeId,
                CompanyId = DemoSeedIds.AcmeCompanyId,
                Email = "alice@acme.example",
                DisplayName = "Alice Employee (Acme)",
                Role = AppPermissions.Employee,
                Permissions = AppPermissions.Employee,
                IsActive = true,
                CreatedAtUtc = now
            },
            new User
            {
                Id = DemoSeedIds.AcmeApproverId,
                CompanyId = DemoSeedIds.AcmeCompanyId,
                Email = "bob@acme.example",
                DisplayName = "Bob Approver (Acme)",
                Role = AppPermissions.Approver,
                Permissions = AppPermissions.Approver,
                IsActive = true,
                CreatedAtUtc = now
            },
            new User
            {
                Id = DemoSeedIds.GlobexEmployeeId,
                CompanyId = DemoSeedIds.GlobexCompanyId,
                Email = "carol@globex.example",
                DisplayName = "Carol Employee (Globex)",
                Role = AppPermissions.Employee,
                Permissions = AppPermissions.Employee,
                IsActive = true,
                CreatedAtUtc = now
            },
            new User
            {
                Id = DemoSeedIds.GlobexApproverId,
                CompanyId = DemoSeedIds.GlobexCompanyId,
                Email = "dave@globex.example",
                DisplayName = "Dave Approver (Globex)",
                Role = AppPermissions.Approver,
                Permissions = AppPermissions.Approver,
                IsActive = true,
                CreatedAtUtc = now
            }
        };

        var seededIds = seededUsers.Select(u => u.Id).ToHashSet();
        var existingSeedUsers = await db.Users
            .IgnoreQueryFilters()
            .Where(u => seededIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, cancellationToken);

        var addedUsers = 0;
        var updatedUsers = 0;

        foreach (var seedUser in seededUsers)
        {
            if (!existingSeedUsers.TryGetValue(seedUser.Id, out var existing))
            {
                if (!string.IsNullOrWhiteSpace(demoPassword))
                {
                    seedUser.PasswordHash = _passwordHasher.HashPassword(seedUser, demoPassword);
                }

                await db.Users.AddAsync(seedUser, cancellationToken);
                addedUsers++;
            }
            else
            {
                if (string.IsNullOrWhiteSpace(existing.Permissions))
                {
                    existing.Permissions = seedUser.Permissions;
                    updatedUsers++;
                }

                if (string.IsNullOrEmpty(existing.PasswordHash) && !string.IsNullOrWhiteSpace(demoPassword))
                {
                    existing.PasswordHash = _passwordHasher.HashPassword(existing, demoPassword);
                    updatedUsers++;
                }
            }
        }

        if (missingCompanies.Length > 0 || addedUsers > 0 || updatedUsers > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation(
                "Database initialized ({CompanyCount} new companies, {UserCount} new demo users, {UpdatedCount} updated demo users).",
                missingCompanies.Length, addedUsers, updatedUsers);
        }
        else
        {
            _logger.LogInformation("Database initialized; seed data already present.");
        }
    }
}
