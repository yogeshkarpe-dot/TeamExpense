using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TeamExpense.Api.Domain;

namespace TeamExpense.Api.Data;

public sealed record TenantMigrationSummary(
    Guid CompanyId,
    string DatabaseName,
    int ExpensesCopied,
    int TotalExpensesVerified,
    int OutboxMessagesCopied,
    int TotalOutboxVerified,
    long TotalMinorUnitsVerified,
    long ApprovedMinorUnitsVerified);

public sealed record LegacyMigrationReport(
    string SourceDatabasePath,
    int CompaniesCopied,
    int UsersCopied,
    int InvitationsCopied,
    int WebhookEventsCopied,
    int TotalCompaniesVerified,
    int TotalUsersVerified,
    int TotalInvitationsVerified,
    int TotalWebhookEventsVerified,
    IReadOnlyList<TenantMigrationSummary> TenantSummaries);

/// <summary>
/// Non-destructive offline migration utility that takes an application-consistent SQLite backup snapshot
/// of the legacy shared database (accounting for WAL frames without mutating the source file), copies
/// control-plane data into MasterDbContext and tenant data into dedicated per-company SQLite databases,
/// prevents duplicate rows on repeated/resumed runs, and verifies counts, ownership, and minor-unit totals
/// before marking migrated tenants Active.
/// </summary>
public sealed class LegacyDatabaseMigrator
{
    private readonly IDbContextFactory<MasterDbContext> _masterDbFactory;
    private readonly ISystemTenantDbContextFactory _systemTenantDbFactory;
    private readonly ITenantProvisioningService _provisioningService;
    private readonly IHostEnvironment _environment;
    private readonly ILogger<LegacyDatabaseMigrator> _logger;

    public LegacyDatabaseMigrator(
        IDbContextFactory<MasterDbContext> masterDbFactory,
        ISystemTenantDbContextFactory systemTenantDbFactory,
        ITenantProvisioningService provisioningService,
        IHostEnvironment environment,
        ILogger<LegacyDatabaseMigrator> logger)
    {
        _masterDbFactory = masterDbFactory;
        _systemTenantDbFactory = systemTenantDbFactory;
        _provisioningService = provisioningService;
        _environment = environment;
        _logger = logger;
    }

    public async Task<LegacyMigrationReport> MigrateAsync(
        string sourceDatabasePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceDatabasePath))
        {
            throw new ArgumentException("Source SQLite database path is required.", nameof(sourceDatabasePath));
        }

        var resolvedSource = Path.IsPathRooted(sourceDatabasePath)
            ? Path.GetFullPath(sourceDatabasePath)
            : Path.GetFullPath(Path.Combine(_environment.ContentRootPath, sourceDatabasePath));

        if (!File.Exists(resolvedSource))
        {
            throw new FileNotFoundException($"Legacy SQLite database was not found at '{resolvedSource}'.", resolvedSource);
        }

        var snapshotDir = Path.Combine(Path.GetTempPath(), "teamexpense-legacy-snapshot", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(snapshotDir);
        var snapshotPath = Path.Combine(snapshotDir, "legacy-snapshot.db");

        try
        {
            // Application-consistent SQLite online backup snapshot (safely captures committed WAL pages without modifying source).
            await CreateConsistentSnapshotAsync(resolvedSource, snapshotPath, cancellationToken);

            var legacyData = await ReadLegacySnapshotAsync(snapshotPath, cancellationToken);

            await using var masterDb = await _masterDbFactory.CreateDbContextAsync(cancellationToken);
            await masterDb.Database.MigrateAsync(cancellationToken);
            await masterDb.Database.ExecuteSqlRawAsync("PRAGMA journal_mode = WAL;", cancellationToken);

            var (companiesCopied, usersCopied, invitationsCopied, webhooksCopied) =
                await CopyMasterEntitiesIdempotentlyAsync(masterDb, legacyData, cancellationToken);

            var tenantSummaries = new List<TenantMigrationSummary>(legacyData.Companies.Count);

            foreach (var legacyCompany in legacyData.Companies)
            {
                var companyEntity = await masterDb.Companies.SingleAsync(c => c.Id == legacyCompany.Id, cancellationToken);
                var databaseName = companyEntity.DatabaseName;

                await _provisioningService.ProvisionAndVerifyTenantDatabaseAsync(
                    companyEntity.Id,
                    databaseName,
                    cancellationToken);

                var summary = await CopyAndVerifyTenantDataAsync(
                    legacyCompany,
                    databaseName,
                    legacyData.Expenses.Where(e => e.CompanyId == legacyCompany.Id).ToArray(),
                    legacyData.OutboxMessages.Where(m => m.CompanyId == legacyCompany.Id).ToArray(),
                    cancellationToken);

                // Mark tenant Active ONLY after schema, counts, ownership, and minor-unit aggregates match 100%.
                companyEntity.ProvisioningStatus = legacyCompany.IsActive
                    ? TenantProvisioningStatus.Active
                    : TenantProvisioningStatus.Suspended;
                await masterDb.SaveChangesAsync(cancellationToken);

                tenantSummaries.Add(summary);
            }

            // Final verification of Master control-plane record counts against snapshot.
            var masterCompanyCount = await masterDb.Companies.CountAsync(cancellationToken);
            var masterUserCount = await masterDb.Users.CountAsync(cancellationToken);
            var masterInvitationCount = await masterDb.CompanyInvitations.CountAsync(cancellationToken);
            var masterWebhookCount = await masterDb.PaymentWebhookEvents.CountAsync(cancellationToken);

            if (masterCompanyCount < legacyData.Companies.Count ||
                masterUserCount < legacyData.Users.Count ||
                masterInvitationCount < legacyData.Invitations.Count ||
                masterWebhookCount < legacyData.WebhookEvents.Count)
            {
                throw new InvalidOperationException("Master database verification failed: expected record counts are lower than snapshot.");
            }

            var report = new LegacyMigrationReport(
                resolvedSource,
                companiesCopied,
                usersCopied,
                invitationsCopied,
                webhooksCopied,
                masterCompanyCount,
                masterUserCount,
                masterInvitationCount,
                masterWebhookCount,
                tenantSummaries);

            _logger.LogInformation(
                "Legacy migration verified from '{SourcePath}': Companies={Companies}, Users={Users}, Invitations={Invitations}, Webhooks={Webhooks}, Tenants={TenantCount}.",
                resolvedSource,
                masterCompanyCount,
                masterUserCount,
                masterInvitationCount,
                masterWebhookCount,
                tenantSummaries.Count);

            return report;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(snapshotDir))
            {
                Directory.Delete(snapshotDir, recursive: true);
            }
        }
    }

    private static async Task CreateConsistentSnapshotAsync(
        string sourcePath,
        string snapshotPath,
        CancellationToken cancellationToken)
    {
        var sourceCsb = new SqliteConnectionStringBuilder
        {
            DataSource = sourcePath,
            Mode = SqliteOpenMode.ReadWrite // Allows SQLite WAL shared-memory attachment while we issue zero writes.
        };
        var destCsb = new SqliteConnectionStringBuilder
        {
            DataSource = snapshotPath,
            Mode = SqliteOpenMode.ReadWriteCreate
        };

        await using var sourceConn = new SqliteConnection(sourceCsb.ConnectionString);
        await using var destConn = new SqliteConnection(destCsb.ConnectionString);

        await sourceConn.OpenAsync(cancellationToken);
        await destConn.OpenAsync(cancellationToken);

        sourceConn.BackupDatabase(destConn);
    }

    private static async Task<(int Companies, int Users, int Invitations, int Webhooks)> CopyMasterEntitiesIdempotentlyAsync(
        MasterDbContext masterDb,
        LegacySnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var existingCompanyIds = (await masterDb.Companies.AsNoTracking().Select(c => c.Id).ToListAsync(cancellationToken)).ToHashSet();
        var existingUserIds = (await masterDb.Users.AsNoTracking().Select(u => u.Id).ToListAsync(cancellationToken)).ToHashSet();
        var existingInvitationIds = (await masterDb.CompanyInvitations.AsNoTracking().Select(i => i.Id).ToListAsync(cancellationToken)).ToHashSet();
        var existingWebhookEventIds = (await masterDb.PaymentWebhookEvents.AsNoTracking().Select(w => w.EventId).ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);

        var companiesAdded = 0;
        var usersAdded = 0;
        var invitationsAdded = 0;
        var webhooksAdded = 0;

        await using var tx = await masterDb.Database.BeginTransactionAsync(cancellationToken);

        foreach (var company in snapshot.Companies)
        {
            if (existingCompanyIds.Contains(company.Id))
            {
                continue;
            }

            masterDb.Companies.Add(new Company
            {
                Id = company.Id,
                Slug = company.Slug,
                Name = company.Name,
                DatabaseName = TenantPathResolver.GenerateTrustedDatabaseName(company.Id),
                ProvisioningStatus = TenantProvisioningStatus.Provisioning,
                IsActive = company.IsActive,
                CreatedAtUtc = company.CreatedAtUtc
            });
            companiesAdded++;
        }

        foreach (var user in snapshot.Users)
        {
            if (existingUserIds.Contains(user.Id))
            {
                continue;
            }

            masterDb.Users.Add(new User
            {
                Id = user.Id,
                CompanyId = user.CompanyId,
                Email = user.Email,
                DisplayName = user.DisplayName,
                Role = user.Role,
                Permissions = string.IsNullOrWhiteSpace(user.Permissions) ? user.Role : user.Permissions,
                PasswordHash = user.PasswordHash,
                IsActive = user.IsActive,
                CreatedAtUtc = user.CreatedAtUtc
            });
            usersAdded++;
        }

        foreach (var inv in snapshot.Invitations)
        {
            if (existingInvitationIds.Contains(inv.Id))
            {
                continue;
            }

            masterDb.CompanyInvitations.Add(new CompanyInvitation
            {
                Id = inv.Id,
                CompanyId = inv.CompanyId,
                CreatedByUserId = inv.CreatedByUserId,
                InvitedEmail = inv.InvitedEmail,
                Permission = inv.Permission,
                CodeHash = inv.CodeHash,
                CreatedAtUtc = inv.CreatedAtUtc,
                ExpiresAtUtc = inv.ExpiresAtUtc,
                ConsumedAtUtc = inv.ConsumedAtUtc,
                ConsumedByUserId = inv.ConsumedByUserId
            });
            invitationsAdded++;
        }

        foreach (var evt in snapshot.WebhookEvents)
        {
            if (existingWebhookEventIds.Contains(evt.EventId))
            {
                continue;
            }

            masterDb.PaymentWebhookEvents.Add(new PaymentWebhookEvent
            {
                Id = evt.Id,
                EventId = evt.EventId,
                ProcessedAtUtc = evt.ProcessedAtUtc
            });
            webhooksAdded++;
        }

        await masterDb.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        return (companiesAdded, usersAdded, invitationsAdded, webhooksAdded);
    }

    private async Task<TenantMigrationSummary> CopyAndVerifyTenantDataAsync(
        Company company,
        string databaseName,
        Expense[] sourceExpenses,
        OutboxMessage[] sourceOutboxMessages,
        CancellationToken cancellationToken)
    {
        await using var tenantDb = _systemTenantDbFactory.CreateExistingDbContext(company.Id, databaseName);

        var existingExpenseIds = (await tenantDb.Expenses.AsNoTracking().Select(e => e.Id).ToListAsync(cancellationToken)).ToHashSet();
        var existingOutboxIds = (await tenantDb.OutboxMessages.AsNoTracking().Select(m => m.Id).ToListAsync(cancellationToken)).ToHashSet();

        var expensesCopied = 0;
        var outboxCopied = 0;

        await using var tx = await tenantDb.Database.BeginTransactionAsync(cancellationToken);

        foreach (var exp in sourceExpenses)
        {
            if (existingExpenseIds.Contains(exp.Id))
            {
                continue;
            }

            tenantDb.Expenses.Add(new Expense
            {
                Id = exp.Id,
                CompanyId = exp.CompanyId,
                SubmittedByUserId = exp.SubmittedByUserId,
                AmountMinorUnits = exp.AmountMinorUnits,
                Currency = exp.Currency,
                ExpenseDate = exp.ExpenseDate,
                Description = exp.Description,
                Category = exp.Category,
                Status = exp.Status,
                RejectionReason = exp.RejectionReason,
                ReviewedByUserId = exp.ReviewedByUserId,
                ReviewedAtUtc = exp.ReviewedAtUtc,
                PaidAtUtc = exp.PaidAtUtc,
                CreatedAtUtc = exp.CreatedAtUtc,
                UpdatedAtUtc = exp.UpdatedAtUtc,
                ConcurrencyToken = exp.ConcurrencyToken
            });
            expensesCopied++;
        }

        foreach (var msg in sourceOutboxMessages)
        {
            if (existingOutboxIds.Contains(msg.Id))
            {
                continue;
            }

            tenantDb.OutboxMessages.Add(new OutboxMessage
            {
                Id = msg.Id,
                CompanyId = msg.CompanyId,
                ExpenseId = msg.ExpenseId,
                EventType = msg.EventType,
                PayloadJson = msg.PayloadJson,
                CreatedAtUtc = msg.CreatedAtUtc,
                ProcessedAtUtc = msg.ProcessedAtUtc,
                NextAttemptAtUtc = msg.NextAttemptAtUtc,
                Attempts = msg.Attempts,
                LastError = msg.LastError
            });
            outboxCopied++;
        }

        await tenantDb.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        // Strict verification: counts, foreign-tenant isolation, pending/processed outbox counts, and financial aggregates.
        var foreignExpenseCount = await tenantDb.Expenses.IgnoreQueryFilters().CountAsync(e => e.CompanyId != company.Id, cancellationToken);
        var foreignOutboxCount = await tenantDb.OutboxMessages.IgnoreQueryFilters().CountAsync(m => m.CompanyId != company.Id, cancellationToken);
        if (foreignExpenseCount != 0 || foreignOutboxCount != 0)
        {
            throw new InvalidOperationException($"Tenant ownership violation detected inside '{databaseName}'.");
        }

        var verifiedExpenseCount = await tenantDb.Expenses.AsNoTracking().CountAsync(cancellationToken);
        var verifiedOutboxCount = await tenantDb.OutboxMessages.AsNoTracking().CountAsync(cancellationToken);
        var verifiedPendingOutbox = await tenantDb.OutboxMessages.AsNoTracking().CountAsync(m => m.ProcessedAtUtc == null, cancellationToken);
        var verifiedProcessedOutbox = await tenantDb.OutboxMessages.AsNoTracking().CountAsync(m => m.ProcessedAtUtc != null, cancellationToken);
        var verifiedTotalMinorUnits = await tenantDb.Expenses.AsNoTracking().SumAsync(e => (long?)e.AmountMinorUnits, cancellationToken) ?? 0L;
        var verifiedApprovedMinorUnits = await tenantDb.Expenses.AsNoTracking()
            .Where(e => e.Status == ExpenseStatus.Approved)
            .SumAsync(e => (long?)e.AmountMinorUnits, cancellationToken) ?? 0L;

        var expectedPendingOutbox = sourceOutboxMessages.Count(m => m.ProcessedAtUtc == null);
        var expectedProcessedOutbox = sourceOutboxMessages.Count(m => m.ProcessedAtUtc != null);
        var expectedTotalMinorUnits = sourceExpenses.Sum(e => e.AmountMinorUnits);
        var expectedApprovedMinorUnits = sourceExpenses.Where(e => e.Status == ExpenseStatus.Approved).Sum(e => e.AmountMinorUnits);

        if (verifiedExpenseCount != sourceExpenses.Length ||
            verifiedOutboxCount != sourceOutboxMessages.Length ||
            verifiedPendingOutbox != expectedPendingOutbox ||
            verifiedProcessedOutbox != expectedProcessedOutbox ||
            verifiedTotalMinorUnits != expectedTotalMinorUnits ||
            verifiedApprovedMinorUnits != expectedApprovedMinorUnits)
        {
            throw new InvalidOperationException(
                $"Verification mismatch for company '{company.Id}' ({databaseName}): " +
                $"Expenses={verifiedExpenseCount}/{sourceExpenses.Length}, " +
                $"Outbox={verifiedOutboxCount}/{sourceOutboxMessages.Length}, " +
                $"TotalMinorUnits={verifiedTotalMinorUnits}/{expectedTotalMinorUnits}, " +
                $"ApprovedMinorUnits={verifiedApprovedMinorUnits}/{expectedApprovedMinorUnits}.");
        }

        return new TenantMigrationSummary(
            company.Id,
            databaseName,
            expensesCopied,
            verifiedExpenseCount,
            outboxCopied,
            verifiedOutboxCount,
            verifiedTotalMinorUnits,
            verifiedApprovedMinorUnits);
    }

    private static async Task<LegacySnapshot> ReadLegacySnapshotAsync(
        string snapshotPath,
        CancellationToken cancellationToken)
    {
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = snapshotPath,
            Mode = SqliteOpenMode.ReadOnly
        };

        await using var conn = new SqliteConnection(csb.ConnectionString);
        await conn.OpenAsync(cancellationToken);

        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var tblCmd = conn.CreateCommand())
        {
            tblCmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table';";
            await using var reader = await tblCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                tables.Add(reader.GetString(0));
            }
        }

        var companyCols = await GetTableColumnsAsync(conn, "Companies", cancellationToken);
        var userCols = await GetTableColumnsAsync(conn, "Users", cancellationToken);
        var outboxCols = await GetTableColumnsAsync(conn, "OutboxMessages", cancellationToken);

        var companies = new List<Company>();
        await using (var cmd = conn.CreateCommand())
        {
            var hasIsActive = companyCols.Contains("IsActive");
            cmd.CommandText = hasIsActive
                ? "SELECT Id, Slug, Name, IsActive, CreatedAtUtc FROM Companies;"
                : "SELECT Id, Slug, Name, 1 AS IsActive, CreatedAtUtc FROM Companies;";

            await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await r.ReadAsync(cancellationToken))
            {
                companies.Add(new Company
                {
                    Id = ParseGuid(r.GetString(0)),
                    Slug = r.GetString(1),
                    Name = r.GetString(2),
                    IsActive = r.GetBoolean(3),
                    CreatedAtUtc = ParseDateTimeUtc(r.GetString(4))
                });
            }
        }

        var users = new List<User>();
        await using (var cmd = conn.CreateCommand())
        {
            var permissionsExpr = userCols.Contains("Permissions") ? "Permissions" : "Role";
            var passwordHashExpr = userCols.Contains("PasswordHash") ? "PasswordHash" : "NULL";
            var isActiveExpr = userCols.Contains("IsActive") ? "IsActive" : "1";
            cmd.CommandText = $"""
                SELECT Id, CompanyId, Email, DisplayName, Role, {permissionsExpr}, {passwordHashExpr}, {isActiveExpr}, CreatedAtUtc
                FROM Users;
                """;

            await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await r.ReadAsync(cancellationToken))
            {
                var role = r.GetString(4);
                var rawPerms = r.IsDBNull(5) ? role : r.GetString(5);
                users.Add(new User
                {
                    Id = ParseGuid(r.GetString(0)),
                    CompanyId = ParseGuid(r.GetString(1)),
                    Email = r.GetString(2).Trim().ToLowerInvariant(),
                    DisplayName = r.GetString(3),
                    Role = role,
                    Permissions = string.IsNullOrWhiteSpace(rawPerms) ? role : rawPerms,
                    PasswordHash = r.IsDBNull(6) ? null : r.GetString(6),
                    IsActive = r.GetBoolean(7),
                    CreatedAtUtc = ParseDateTimeUtc(r.GetString(8))
                });
            }
        }

        var invitations = new List<CompanyInvitation>();
        if (tables.Contains("CompanyInvitations"))
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT Id, CompanyId, CreatedByUserId, InvitedEmail, Permission, CodeHash,
                       CreatedAtUtc, ExpiresAtUtc, ConsumedAtUtc, ConsumedByUserId
                FROM CompanyInvitations;
                """;
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await r.ReadAsync(cancellationToken))
            {
                invitations.Add(new CompanyInvitation
                {
                    Id = ParseGuid(r.GetString(0)),
                    CompanyId = ParseGuid(r.GetString(1)),
                    CreatedByUserId = ParseGuid(r.GetString(2)),
                    InvitedEmail = r.GetString(3).Trim().ToLowerInvariant(),
                    Permission = r.GetString(4),
                    CodeHash = r.GetString(5),
                    CreatedAtUtc = ParseDateTimeUtc(r.GetString(6)),
                    ExpiresAtUtc = ParseDateTimeUtc(r.GetString(7)),
                    ConsumedAtUtc = r.IsDBNull(8) ? null : ParseDateTimeUtc(r.GetString(8)),
                    ConsumedByUserId = r.IsDBNull(9) ? null : ParseGuid(r.GetString(9))
                });
            }
        }

        var expenses = new List<Expense>();
        if (tables.Contains("Expenses"))
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT Id, CompanyId, SubmittedByUserId, AmountMinorUnits, Currency, ExpenseDate,
                       Description, Category, Status, RejectionReason, ReviewedByUserId,
                       ReviewedAtUtc, PaidAtUtc, CreatedAtUtc, UpdatedAtUtc, ConcurrencyToken
                FROM Expenses;
                """;
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await r.ReadAsync(cancellationToken))
            {
                expenses.Add(new Expense
                {
                    Id = ParseGuid(r.GetString(0)),
                    CompanyId = ParseGuid(r.GetString(1)),
                    SubmittedByUserId = ParseGuid(r.GetString(2)),
                    AmountMinorUnits = r.GetInt64(3),
                    Currency = r.GetString(4),
                    ExpenseDate = DateOnly.Parse(r.GetString(5), CultureInfo.InvariantCulture),
                    Description = r.GetString(6),
                    Category = r.GetString(7),
                    Status = Enum.Parse<ExpenseStatus>(r.GetString(8), ignoreCase: true),
                    RejectionReason = r.IsDBNull(9) ? null : r.GetString(9),
                    ReviewedByUserId = r.IsDBNull(10) ? null : ParseGuid(r.GetString(10)),
                    ReviewedAtUtc = r.IsDBNull(11) ? null : ParseDateTimeUtc(r.GetString(11)),
                    PaidAtUtc = r.IsDBNull(12) ? null : ParseDateTimeUtc(r.GetString(12)),
                    CreatedAtUtc = ParseDateTimeUtc(r.GetString(13)),
                    UpdatedAtUtc = ParseDateTimeUtc(r.GetString(14)),
                    ConcurrencyToken = ParseGuid(r.GetString(15))
                });
            }
        }

        var outboxMessages = new List<OutboxMessage>();
        if (tables.Contains("OutboxMessages"))
        {
            await using var cmd = conn.CreateCommand();
            var nextAttemptExpr = outboxCols.Contains("NextAttemptAtUtc") ? "NextAttemptAtUtc" : "NULL";
            cmd.CommandText = $"""
                SELECT Id, CompanyId, ExpenseId, EventType, PayloadJson, CreatedAtUtc,
                       ProcessedAtUtc, {nextAttemptExpr}, Attempts, LastError
                FROM OutboxMessages;
                """;
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await r.ReadAsync(cancellationToken))
            {
                outboxMessages.Add(new OutboxMessage
                {
                    Id = ParseGuid(r.GetString(0)),
                    CompanyId = ParseGuid(r.GetString(1)),
                    ExpenseId = ParseGuid(r.GetString(2)),
                    EventType = r.GetString(3),
                    PayloadJson = r.GetString(4),
                    CreatedAtUtc = ParseDateTimeUtc(r.GetString(5)),
                    ProcessedAtUtc = r.IsDBNull(6) ? null : ParseDateTimeUtc(r.GetString(6)),
                    NextAttemptAtUtc = r.IsDBNull(7) ? null : ParseDateTimeUtc(r.GetString(7)),
                    Attempts = r.GetInt32(8),
                    LastError = r.IsDBNull(9) ? null : r.GetString(9)
                });
            }
        }

        var webhookEvents = new List<PaymentWebhookEvent>();
        if (tables.Contains("PaymentWebhookEvents"))
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Id, EventId, ProcessedAtUtc FROM PaymentWebhookEvents;";
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await r.ReadAsync(cancellationToken))
            {
                webhookEvents.Add(new PaymentWebhookEvent
                {
                    Id = ParseGuid(r.GetString(0)),
                    EventId = r.GetString(1),
                    ProcessedAtUtc = ParseDateTimeUtc(r.GetString(2))
                });
            }
        }

        return new LegacySnapshot(companies, users, invitations, expenses, outboxMessages, webhookEvents);
    }

    private static async Task<HashSet<string>> GetTableColumnsAsync(
        SqliteConnection conn,
        string tableName,
        CancellationToken cancellationToken)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info(\"{tableName}\");";
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            cols.Add(reader.GetString(1));
        }

        return cols;
    }

    private static Guid ParseGuid(string raw) => Guid.Parse(raw);

    private static DateTime ParseDateTimeUtc(string raw) =>
        DateTime.Parse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    private sealed record LegacySnapshot(
        List<Company> Companies,
        List<User> Users,
        List<CompanyInvitation> Invitations,
        List<Expense> Expenses,
        List<OutboxMessage> OutboxMessages,
        List<PaymentWebhookEvent> WebhookEvents);
}

