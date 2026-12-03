using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TeamExpense.Api.Domain;

namespace TeamExpense.Api.Data;

public interface ITenantProvisioningService
{
    Task ProvisionAndVerifyTenantDatabaseAsync(
        Guid companyId,
        string databaseName,
        CancellationToken cancellationToken = default);

    Task CompensateFailedProvisioningAsync(
        Guid companyId,
        string databaseName,
        Guid? reservedAdminUserId = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Idempotently creates, migrates, WAL-configures, and schema-verifies physical tenant SQLite databases,
/// with cleanup compensation if partial provisioning fails.
/// </summary>
public sealed class TenantProvisioningService : ITenantProvisioningService
{
    private readonly ISystemTenantDbContextFactory _systemTenantDbFactory;
    private readonly IDbContextFactory<MasterDbContext> _masterDbFactory;
    private readonly TenantPathResolver _pathResolver;
    private readonly ILogger<TenantProvisioningService> _logger;

    public TenantProvisioningService(
        ISystemTenantDbContextFactory systemTenantDbFactory,
        IDbContextFactory<MasterDbContext> masterDbFactory,
        TenantPathResolver pathResolver,
        ILogger<TenantProvisioningService> logger)
    {
        _systemTenantDbFactory = systemTenantDbFactory;
        _masterDbFactory = masterDbFactory;
        _pathResolver = pathResolver;
        _logger = logger;
    }

    public async Task ProvisionAndVerifyTenantDatabaseAsync(
        Guid companyId,
        string databaseName,
        CancellationToken cancellationToken = default)
    {
        await using var tenantDb = _systemTenantDbFactory.CreateProvisioningDbContext(companyId, databaseName);

        await tenantDb.Database.MigrateAsync(cancellationToken);
        await tenantDb.Database.ExecuteSqlRawAsync("PRAGMA journal_mode = WAL;", cancellationToken);

        var pending = await tenantDb.Database.GetPendingMigrationsAsync(cancellationToken);
        if (pending.Any())
        {
            throw new InvalidOperationException(
                $"Tenant database '{databaseName}' still has pending migrations after MigrateAsync.");
        }

        // Explicitly confirm required operational tables were created and queryable.
        var tableCount = 0;
        var conn = tenantDb.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
        {
            await conn.OpenAsync(cancellationToken);
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT COUNT(*)
                FROM sqlite_master
                WHERE type = 'table' AND name IN ('Expenses', 'OutboxMessages');
                """;
            var scalar = await cmd.ExecuteScalarAsync(cancellationToken);
            tableCount = Convert.ToInt32(scalar);
        }

        if (tableCount != 2)
        {
            throw new InvalidOperationException(
                $"Tenant database '{databaseName}' failed schema verification (expected 2 tables, found {tableCount}).");
        }
    }

    public async Task CompensateFailedProvisioningAsync(
        Guid companyId,
        string databaseName,
        Guid? reservedAdminUserId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await using var masterDb = await _masterDbFactory.CreateDbContextAsync(cancellationToken);

            var company = await masterDb.Companies.FirstOrDefaultAsync(c => c.Id == companyId, cancellationToken);
            if (company is not null && company.ProvisioningStatus != TenantProvisioningStatus.Active)
            {
                company.ProvisioningStatus = TenantProvisioningStatus.Failed;
                company.IsActive = false;
            }

            if (reservedAdminUserId.HasValue)
            {
                var admin = await masterDb.Users.FirstOrDefaultAsync(u => u.Id == reservedAdminUserId.Value, cancellationToken);
                if (admin is not null)
                {
                    admin.IsActive = false;
                }
            }

            await masterDb.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to update MasterDbContext failure status during provisioning compensation for company {CompanyId}.", companyId);
        }

        try
        {
            var fullPath = _pathResolver.ValidateAndResolvePath(databaseName);
            SqliteConnection.ClearAllPools();

            foreach (var candidate in new[] { fullPath, $"{fullPath}-wal", $"{fullPath}-shm" })
            {
                if (File.Exists(candidate))
                {
                    File.Delete(candidate);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to clean up orphaned tenant SQLite file for company {CompanyId} ({DatabaseName}).", companyId, databaseName);
        }
    }
}

