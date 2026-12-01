using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using TeamExpense.Api.Data;
using TeamExpense.Api.Domain;
using TeamExpense.Api.Dtos;

namespace TeamExpense.Api.Services;

public interface IMonthlyTotalCache
{
    Task<MonthlyTotalResponse> GetMonthlyTotalAsync(
        Guid companyId,
        int year,
        int month,
        CancellationToken cancellationToken);

    void Invalidate(Guid companyId, DateOnly expenseDate);
}

/// <summary>
/// Caches per-company monthly totals (non-rejected expenses) in IMemoryCache
/// and provides deterministic invalidation when expenses in that company-month change.
/// </summary>
public sealed class MonthlyTotalCache : IMonthlyTotalCache
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);

    private readonly IMemoryCache _cache;
    private readonly AppDbContext _db;

    public MonthlyTotalCache(IMemoryCache cache, AppDbContext db)
    {
        _cache = cache;
        _db = db;
    }

    public static string BuildCacheKey(Guid companyId, int year, int month) =>
        $"monthly-total:{companyId:D}:{year:D4}-{month:D2}";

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

        var start = new DateOnly(year, month, 1);
        var end = start.AddMonths(1).AddDays(-1);

        var totalMinorUnits = await _db.Expenses
            .AsNoTracking()
            .Where(e =>
                e.CompanyId == companyId &&
                e.ExpenseDate >= start &&
                e.ExpenseDate <= end &&
                e.Status != ExpenseStatus.Rejected)
            .SumAsync(e => (long?)e.AmountMinorUnits, cancellationToken) ?? 0L;

        var result = new MonthlyTotalResponse(
            companyId,
            year,
            month,
            totalMinorUnits,
            totalMinorUnits / 100m,
            "USD",
            DateTime.UtcNow);

        _cache.Set(key, result, CacheDuration);
        return result;
    }

    public void Invalidate(Guid companyId, DateOnly expenseDate) =>
        Invalidate(_cache, companyId, expenseDate);

    public static void Invalidate(IMemoryCache cache, Guid companyId, DateOnly expenseDate) =>
        cache.Remove(BuildCacheKey(companyId, expenseDate.Year, expenseDate.Month));
}
