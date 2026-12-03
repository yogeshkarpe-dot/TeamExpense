using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using TeamExpense.Api.Data;
using TeamExpense.Api.Domain;
using TeamExpense.Api.Dtos;

namespace TeamExpense.Api.Services;

/// <summary>
/// Singleton per-key semaphore store coordinating cache-aside reads and cache invalidations
/// for a single API instance to prevent stale cache repopulation under concurrent load.
/// </summary>
public sealed class MonthlyTotalLockStore
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public SemaphoreSlim GetLock(string cacheKey) =>
        _locks.GetOrAdd(cacheKey, static _ => new SemaphoreSlim(1, 1));
}

public interface IMonthlyTotalCache
{
    Task<MonthlyTotalResponse> GetMonthlyTotalAsync(
        Guid companyId,
        int year,
        int month,
        CancellationToken cancellationToken);

    Task ExecuteWithInvalidationAsync(
        Guid companyId,
        DateOnly expenseDate,
        Func<CancellationToken, Task> mutationAction,
        CancellationToken cancellationToken);
}

/// <summary>
/// Cache-aside store for per-company approved monthly expense totals computed from the
/// authenticated tenant's dedicated database, using IMemoryCache (5-minute expiration) and
/// per-key SemaphoreSlim synchronization.
/// </summary>
public sealed class MonthlyTotalCache : IMonthlyTotalCache
{
    public static readonly TimeSpan CacheExpiration = TimeSpan.FromMinutes(5);

    private readonly IMemoryCache _cache;
    private readonly ITenantDbContextFactory _tenantDbFactory;
    private readonly MonthlyTotalLockStore _lockStore;

    public MonthlyTotalCache(
        IMemoryCache cache,
        ITenantDbContextFactory tenantDbFactory,
        MonthlyTotalLockStore lockStore)
    {
        _cache = cache;
        _tenantDbFactory = tenantDbFactory;
        _lockStore = lockStore;
    }

    public static string BuildCacheKey(Guid companyId, int year, int month) =>
        $"expenses:monthly-total:{companyId:D}:{year}:{month}";

    public async Task<MonthlyTotalResponse> GetMonthlyTotalAsync(
        Guid companyId,
        int year,
        int month,
        CancellationToken cancellationToken)
    {
        var key = BuildCacheKey(companyId, year, month);
        if (_cache.TryGetValue(key, out MonthlyTotalResponse? cached) && cached is not null)
        {
            return cached;
        }

        var keyLock = _lockStore.GetLock(key);
        await keyLock.WaitAsync(cancellationToken);
        try
        {
            if (_cache.TryGetValue(key, out cached) && cached is not null)
            {
                return cached;
            }

            var start = new DateOnly(year, month, 1);
            var end = start.AddMonths(1).AddDays(-1);

            await using var db = await _tenantDbFactory.CreateDbContextAsync(cancellationToken);

            var totalMinorUnits = await db.Expenses
                .AsNoTracking()
                .Where(e =>
                    e.CompanyId == companyId &&
                    e.ExpenseDate >= start &&
                    e.ExpenseDate <= end &&
                    e.Status == ExpenseStatus.Approved)
                .SumAsync(e => (long?)e.AmountMinorUnits, cancellationToken) ?? 0L;

            var result = new MonthlyTotalResponse(
                companyId,
                year,
                month,
                totalMinorUnits,
                totalMinorUnits / 100m,
                "USD",
                DateTime.UtcNow);

            _cache.Set(key, result, CacheExpiration);
            return result;
        }
        finally
        {
            keyLock.Release();
        }
    }

    public async Task ExecuteWithInvalidationAsync(
        Guid companyId,
        DateOnly expenseDate,
        Func<CancellationToken, Task> mutationAction,
        CancellationToken cancellationToken)
    {
        var key = BuildCacheKey(companyId, expenseDate.Year, expenseDate.Month);
        var keyLock = _lockStore.GetLock(key);

        await keyLock.WaitAsync(cancellationToken);
        try
        {
            await mutationAction(cancellationToken);
            _cache.Remove(key);
        }
        finally
        {
            keyLock.Release();
        }
    }
}
