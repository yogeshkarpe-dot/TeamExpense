using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TeamExpense.Api.Domain;

namespace TeamExpense.Api.Data;

/// <summary>
/// Optional CLI utility for seeding 100,000 realistic synthetic expenses into a single tenant's
/// dedicated SQLite database and running representative listing/aggregation benchmarks with
/// SQLite EXPLAIN QUERY PLAN inspection.
/// </summary>
public static class PerformanceSeeder
{
    private static readonly string[] Categories = ["Travel", "Meals", "Software", "Lodging", "Supplies"];
    private static readonly string[] Descriptions =
    [
        "Uber ride to downtown airport terminal",
        "Client lunch meeting at Bistro Grill",
        "Monthly cloud hosting and CI runner usage",
        "Hotel overnight stay for customer workshop",
        "Ergonomic keyboard and USB-C hub supplies",
        "Train ticket for regional partner visit",
        "Team dinner after quarterly planning",
        "Annual IDE developer license renewal"
    ];
    private static readonly string[] StatusNames = ["Pending", "Approved", "Rejected", "Paid"];

    public static async Task SeedAsync(
        IDbContextFactory<MasterDbContext> masterDbFactory,
        ISystemTenantDbContextFactory systemTenantDbFactory,
        TenantPathResolver pathResolver,
        Guid tenantCompanyId,
        int targetCount,
        CancellationToken cancellationToken = default)
    {
        var (companyId, databaseName, submitterIds) = await ResolveTargetTenantAsync(
            masterDbFactory, tenantCompanyId, cancellationToken);

        await using var tenantDb = systemTenantDbFactory.CreateExistingDbContext(companyId, databaseName);
        var existingCount = await tenantDb.Expenses.CountAsync(cancellationToken);

        if (existingCount >= targetCount)
        {
            Console.WriteLine($"Tenant database '{databaseName}' already contains {existingCount:N0} expenses (target: {targetCount:N0}). Skipping seed.");
            return;
        }

        var toInsert = targetCount - existingCount;
        var resolved = pathResolver.ResolveExistingDatabase(companyId, databaseName);
        var sw = Stopwatch.StartNew();

        await using var connection = new SqliteConnection(resolved.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var pragmaCmd = connection.CreateCommand();
        pragmaCmd.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
        await pragmaCmd.ExecuteNonQueryAsync(cancellationToken);

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = (SqliteTransaction)transaction;
        cmd.CommandText = """
            INSERT INTO Expenses
            (Id, CompanyId, SubmittedByUserId, AmountMinorUnits, Currency, ExpenseDate, Description, Category, Status, CreatedAtUtc, UpdatedAtUtc, ConcurrencyToken)
            VALUES
            ($id, $companyId, $userId, $amount, 'USD', $date, $desc, $category, $status, $now, $now, $token);
            """;

        var pId = cmd.Parameters.Add("$id", SqliteType.Text);
        var pCompany = cmd.Parameters.Add("$companyId", SqliteType.Text);
        var pUser = cmd.Parameters.Add("$userId", SqliteType.Text);
        var pAmount = cmd.Parameters.Add("$amount", SqliteType.Integer);
        var pDate = cmd.Parameters.Add("$date", SqliteType.Text);
        var pDesc = cmd.Parameters.Add("$desc", SqliteType.Text);
        var pCategory = cmd.Parameters.Add("$category", SqliteType.Text);
        var pStatus = cmd.Parameters.Add("$status", SqliteType.Text);
        var pNow = cmd.Parameters.Add("$now", SqliteType.Text);
        var pToken = cmd.Parameters.Add("$token", SqliteType.Text);

        var companyStr = companyId.ToString("D").ToUpperInvariant();
        var userStrs = submitterIds.Select(id => id.ToString("D").ToUpperInvariant()).ToArray();
        var startDate = new DateOnly(2026, 1, 1);
        var nowStr = DateTime.UtcNow.ToString("O");

        for (var i = 0; i < toInsert; i++)
        {
            pId.Value = Guid.NewGuid().ToString("D").ToUpperInvariant();
            pCompany.Value = companyStr;
            pUser.Value = userStrs[i % userStrs.Length];
            pAmount.Value = 500L + ((i * 137) % 45000);
            pDate.Value = startDate.AddDays(i % 365).ToString("yyyy-MM-dd");
            pDesc.Value = $"{Descriptions[i % Descriptions.Length]} #{i}";
            pCategory.Value = Categories[i % Categories.Length];
            pStatus.Value = StatusNames[(i / 2) % StatusNames.Length];
            pNow.Value = nowStr;
            pToken.Value = Guid.NewGuid().ToString("D").ToUpperInvariant();

            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        await tenantDb.Database.ExecuteSqlRawAsync("ANALYZE;", cancellationToken);
        sw.Stop();

        Console.WriteLine($"Seeded {toInsert:N0} synthetic expenses into tenant '{databaseName}' (total: {targetCount:N0}) in {sw.Elapsed.TotalMilliseconds:F1} ms.");
    }

    public static async Task RunBenchmarkAsync(
        IDbContextFactory<MasterDbContext> masterDbFactory,
        ISystemTenantDbContextFactory systemTenantDbFactory,
        TenantPathResolver pathResolver,
        Guid tenantCompanyId,
        CancellationToken cancellationToken = default)
    {
        var (companyId, databaseName, submitterIds) = await ResolveTargetTenantAsync(
            masterDbFactory, tenantCompanyId, cancellationToken);

        await using var db = systemTenantDbFactory.CreateExistingDbContext(companyId, databaseName);
        var totalRows = await db.Expenses.CountAsync(cancellationToken);
        Console.WriteLine($"Benchmarking tenant '{databaseName}' (CompanyId={companyId}) across {totalRows:N0} expense rows...");

        var fromDate = new DateOnly(2026, 6, 1);
        var toDate = new DateOnly(2026, 6, 30);

        // Warm-up query
        _ = await db.Expenses.AsNoTracking()
            .Where(e => e.CompanyId == companyId)
            .OrderByDescending(e => e.ExpenseDate).ThenByDescending(e => e.Id)
            .Take(20)
            .ToListAsync(cancellationToken);

        await MeasureQueryAsync("Q1: Unfiltered Page 1 (pageSize=20)", async () =>
        {
            var count = await db.Expenses.AsNoTracking()
                .Where(e => e.CompanyId == companyId)
                .CountAsync(cancellationToken);
            var page = await db.Expenses.AsNoTracking()
                .Where(e => e.CompanyId == companyId)
                .OrderByDescending(e => e.ExpenseDate).ThenByDescending(e => e.Id)
                .Take(20)
                .Select(e => new { e.Id, e.ExpenseDate, e.AmountMinorUnits, e.Status })
                .ToListAsync(cancellationToken);
            return $"rows={page.Count}, total={count}";
        });

        await MeasureQueryAsync("Q2: Date Range Filter Page 1 (2026-06-01..2026-06-30)", async () =>
        {
            var count = await db.Expenses.AsNoTracking()
                .Where(e => e.CompanyId == companyId && e.ExpenseDate >= fromDate && e.ExpenseDate <= toDate)
                .CountAsync(cancellationToken);
            var page = await db.Expenses.AsNoTracking()
                .Where(e => e.CompanyId == companyId && e.ExpenseDate >= fromDate && e.ExpenseDate <= toDate)
                .OrderByDescending(e => e.ExpenseDate).ThenByDescending(e => e.Id)
                .Take(20)
                .Select(e => new { e.Id, e.ExpenseDate, e.AmountMinorUnits, e.Status })
                .ToListAsync(cancellationToken);
            return $"rows={page.Count}, total={count}";
        });

        await MeasureQueryAsync("Q3: Status=Approved + Date Range Page 1", async () =>
        {
            var count = await db.Expenses.AsNoTracking()
                .Where(e => e.CompanyId == companyId && e.Status == ExpenseStatus.Approved && e.ExpenseDate >= fromDate && e.ExpenseDate <= toDate)
                .CountAsync(cancellationToken);
            var page = await db.Expenses.AsNoTracking()
                .Where(e => e.CompanyId == companyId && e.Status == ExpenseStatus.Approved && e.ExpenseDate >= fromDate && e.ExpenseDate <= toDate)
                .OrderByDescending(e => e.ExpenseDate).ThenByDescending(e => e.Id)
                .Take(20)
                .Select(e => new { e.Id, e.ExpenseDate, e.AmountMinorUnits, e.Status })
                .ToListAsync(cancellationToken);
            return $"rows={page.Count}, total={count}";
        });

        await MeasureQueryAsync("Q4: Status=Approved + Date Range Deep Page (page=50, offset=980)", async () =>
        {
            var page = await db.Expenses.AsNoTracking()
                .Where(e => e.CompanyId == companyId && e.Status == ExpenseStatus.Approved && e.ExpenseDate >= fromDate && e.ExpenseDate <= toDate)
                .OrderByDescending(e => e.ExpenseDate).ThenByDescending(e => e.Id)
                .Skip(980)
                .Take(20)
                .Select(e => new { e.Id, e.ExpenseDate, e.AmountMinorUnits, e.Status })
                .ToListAsync(cancellationToken);
            return $"rows={page.Count}";
        });

        await MeasureQueryAsync("Q5: Deep Unfiltered Offset (page=1000, offset=19980)", async () =>
        {
            var page = await db.Expenses.AsNoTracking()
                .Where(e => e.CompanyId == companyId)
                .OrderByDescending(e => e.ExpenseDate).ThenByDescending(e => e.Id)
                .Skip(19980)
                .Take(20)
                .Select(e => new { e.Id, e.ExpenseDate, e.AmountMinorUnits, e.Status })
                .ToListAsync(cancellationToken);
            return $"rows={page.Count}";
        });

        var resolved = pathResolver.ResolveExistingDatabase(companyId, databaseName);
        await using var connection = new SqliteConnection(resolved.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        var companyStr = companyId.ToString("D").ToUpperInvariant();
        var userStr = submitterIds[0].ToString("D").ToUpperInvariant();

        await PrintQueryPlanAsync(connection, "EQP Q1 (Unfiltered listing)", $"""
            EXPLAIN QUERY PLAN
            SELECT Id, ExpenseDate, AmountMinorUnits, Status FROM Expenses
            WHERE CompanyId = '{companyStr}'
            ORDER BY ExpenseDate DESC, Id DESC
            LIMIT 20 OFFSET 0;
            """, cancellationToken);

        await PrintQueryPlanAsync(connection, "EQP Q2 (Date range listing)", $"""
            EXPLAIN QUERY PLAN
            SELECT Id, ExpenseDate, AmountMinorUnits, Status FROM Expenses
            WHERE CompanyId = '{companyStr}' AND ExpenseDate >= '2026-06-01' AND ExpenseDate <= '2026-06-30'
            ORDER BY ExpenseDate DESC, Id DESC
            LIMIT 20 OFFSET 0;
            """, cancellationToken);

        await PrintQueryPlanAsync(connection, "EQP Q3 (Status + date range listing)", $"""
            EXPLAIN QUERY PLAN
            SELECT Id, ExpenseDate, AmountMinorUnits, Status FROM Expenses
            WHERE CompanyId = '{companyStr}' AND Status = 'Approved' AND ExpenseDate >= '2026-06-01' AND ExpenseDate <= '2026-06-30'
            ORDER BY ExpenseDate DESC, Id DESC
            LIMIT 20 OFFSET 0;
            """, cancellationToken);

        await PrintQueryPlanAsync(connection, "EQP Duplicate Lookup", $"""
            EXPLAIN QUERY PLAN
            SELECT Id, ExpenseDate, Description, Status FROM Expenses
            WHERE CompanyId = '{companyStr}' AND SubmittedByUserId = '{userStr}' AND AmountMinorUnits = 2500 AND ExpenseDate >= '2026-06-01' AND ExpenseDate <= '2026-06-07';
            """, cancellationToken);

        await PrintQueryPlanAsync(connection, "EQP Monthly Total SUM", $"""
            EXPLAIN QUERY PLAN
            SELECT COALESCE(SUM(AmountMinorUnits), 0) FROM Expenses
            WHERE CompanyId = '{companyStr}' AND Status = 'Approved' AND ExpenseDate >= '2026-06-01' AND ExpenseDate <= '2026-06-30';
            """, cancellationToken);
    }

    private static async Task<(Guid CompanyId, string DatabaseName, Guid[] SubmitterIds)> ResolveTargetTenantAsync(
        IDbContextFactory<MasterDbContext> masterDbFactory,
        Guid tenantCompanyId,
        CancellationToken cancellationToken)
    {
        await using var masterDb = await masterDbFactory.CreateDbContextAsync(cancellationToken);

        var company = await masterDb.Companies
            .AsNoTracking()
            .Where(c => c.Id == tenantCompanyId && c.ProvisioningStatus == TenantProvisioningStatus.Active)
            .Select(c => new { c.Id, c.DatabaseName })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new InvalidOperationException($"Active tenant '{tenantCompanyId}' was not found in MasterDbContext.");

        var userIds = await masterDb.Users
            .AsNoTracking()
            .Where(u => u.CompanyId == tenantCompanyId)
            .Select(u => u.Id)
            .ToArrayAsync(cancellationToken);

        if (userIds.Length == 0)
        {
            userIds = [Guid.NewGuid()];
        }

        return (company.Id, company.DatabaseName, userIds);
    }

    private static async Task MeasureQueryAsync(string label, Func<Task<string>> action)
    {
        var sw = Stopwatch.StartNew();
        var summary = await action();
        sw.Stop();
        Console.WriteLine($"{label}: {sw.Elapsed.TotalMilliseconds:F2} ms ({summary})");
    }

    private static async Task PrintQueryPlanAsync(
        SqliteConnection connection,
        string label,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        Console.WriteLine($"--- {label} ---");
        while (await reader.ReadAsync(cancellationToken))
        {
            Console.WriteLine($"  detail: {reader.GetString(3)}");
        }
    }
}
