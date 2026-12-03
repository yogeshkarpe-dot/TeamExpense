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
/// Migrates MasterDbContext, upgrades existing active tenant databases that exist on disk,
/// and in Development/Testing idempotently seeds Acme Corp and Globex Inc alongside provisioning
/// their separate physical SQLite tenant databases.
/// </summary>
public sealed class DatabaseInitializer
{
    private readonly IDbContextFactory<MasterDbContext> _masterDbFactory;
    private readonly ITenantProvisioningService _provisioningService;
    private readonly TenantPathResolver _pathResolver;
    private readonly IHostEnvironment _environment;
    private readonly IOptions<DemoAuthOptions> _demoAuthOptions;
    private readonly IPasswordHasher<User> _passwordHasher;
    private readonly ILogger<DatabaseInitializer> _logger;

    public DatabaseInitializer(
        IDbContextFactory<MasterDbContext> masterDbFactory,
        ITenantProvisioningService provisioningService,
        TenantPathResolver pathResolver,
        IHostEnvironment environment,
        IOptions<DemoAuthOptions> demoAuthOptions,
        IPasswordHasher<User> passwordHasher,
        ILogger<DatabaseInitializer> logger)
    {
        _masterDbFactory = masterDbFactory;
        _provisioningService = provisioningService;
        _pathResolver = pathResolver;
        _environment = environment;
        _demoAuthOptions = demoAuthOptions;
        _passwordHasher = passwordHasher;
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var masterDb = await _masterDbFactory.CreateDbContextAsync(cancellationToken);

        await masterDb.Database.MigrateAsync(cancellationToken);
        await masterDb.Database.ExecuteSqlRawAsync("PRAGMA journal_mode = WAL;", cancellationToken);

        // Migrate any existing Active tenant databases that already exist on disk (never silently recreate missing ones).
        var existingActiveCompanies = await masterDb.Companies
            .AsNoTracking()
            .Where(c => c.ProvisioningStatus == TenantProvisioningStatus.Active)
            .Select(c => new { c.Id, c.DatabaseName })
            .ToListAsync(cancellationToken);

        foreach (var company in existingActiveCompanies)
        {
            var fullPath = _pathResolver.ValidateAndResolvePath(company.DatabaseName);
            if (File.Exists(fullPath))
            {
                await _provisioningService.ProvisionAndVerifyTenantDatabaseAsync(
                    company.Id,
                    company.DatabaseName,
                    cancellationToken);
            }
        }

        if (!_environment.IsDevelopment() && !_environment.IsEnvironment("Testing"))
        {
            _logger.LogInformation(
                "Master database migrated; demo data seeding is restricted to Development and Testing environments.");
            return;
        }

        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var acmeDbName = TenantPathResolver.GenerateTrustedDatabaseName(DemoSeedIds.AcmeCompanyId);
        var globexDbName = TenantPathResolver.GenerateTrustedDatabaseName(DemoSeedIds.GlobexCompanyId);

        var seedCompanies = new[]
        {
            new Company
            {
                Id = DemoSeedIds.AcmeCompanyId,
                Slug = "acme",
                Name = "Acme Corp",
                DatabaseName = acmeDbName,
                ProvisioningStatus = TenantProvisioningStatus.Provisioning,
                IsActive = true,
                CreatedAtUtc = now
            },
            new Company
            {
                Id = DemoSeedIds.GlobexCompanyId,
                Slug = "globex",
                Name = "Globex Inc",
                DatabaseName = globexDbName,
                ProvisioningStatus = TenantProvisioningStatus.Provisioning,
                IsActive = true,
                CreatedAtUtc = now
            }
        };

        var seedCompanyIds = seedCompanies.Select(c => c.Id).ToHashSet();
        var existingSeedCompanies = await masterDb.Companies
            .Where(c => seedCompanyIds.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, cancellationToken);

        var addedCompanies = 0;
        var seedCompanyEntities = new List<Company>(2);

        foreach (var seed in seedCompanies)
        {
            if (!existingSeedCompanies.TryGetValue(seed.Id, out var existing))
            {
                await masterDb.Companies.AddAsync(seed, cancellationToken);
                seedCompanyEntities.Add(seed);
                addedCompanies++;
            }
            else
            {
                if (string.IsNullOrWhiteSpace(existing.DatabaseName))
                {
                    existing.DatabaseName = seed.DatabaseName;
                }

                seedCompanyEntities.Add(existing);
            }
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

        var seededUserIds = seededUsers.Select(u => u.Id).ToHashSet();
        var existingSeedUsers = await masterDb.Users
            .Where(u => seededUserIds.Contains(u.Id))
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

                await masterDb.Users.AddAsync(seedUser, cancellationToken);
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

        if (addedCompanies > 0 || addedUsers > 0 || updatedUsers > 0)
        {
            await masterDb.SaveChangesAsync(cancellationToken);
        }

        // Provision each seeded company's dedicated SQLite database idempotently and activate when verified.
        var activated = 0;
        foreach (var company in seedCompanyEntities)
        {
            await _provisioningService.ProvisionAndVerifyTenantDatabaseAsync(
                company.Id,
                company.DatabaseName,
                cancellationToken);

            if (company.ProvisioningStatus != TenantProvisioningStatus.Active)
            {
                company.ProvisioningStatus = TenantProvisioningStatus.Active;
                company.IsActive = true;
                activated++;
            }
        }

        if (activated > 0)
        {
            await masterDb.SaveChangesAsync(cancellationToken);
        }

        _logger.LogInformation(
            "Database initialized (newCompanies={CompanyCount}, newDemoUsers={UserCount}, updatedDemoUsers={UpdatedCount}, activatedTenants={Activated}).",
            addedCompanies, addedUsers, updatedUsers, activated);
    }
}
