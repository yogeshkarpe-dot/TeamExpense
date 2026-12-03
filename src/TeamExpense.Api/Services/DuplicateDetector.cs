using System.Text;
using Microsoft.EntityFrameworkCore;
using TeamExpense.Api.Data;
using TeamExpense.Api.Dtos;

namespace TeamExpense.Api.Services;

public interface IDuplicateDetector
{
    Task<IReadOnlyList<DuplicateWarningDto>> FindPotentialDuplicatesAsync(
        Guid companyId,
        Guid userId,
        long amountMinorUnits,
        DateOnly expenseDate,
        string description,
        CancellationToken cancellationToken);
}

/// <summary>
/// Detects potential duplicate expenses using indexed database candidate filtering
/// (same company, same user, exact same minor-unit amount, within ±3 days) followed by
/// normalized unique-token Jaccard similarity (>= 0.60) in memory.
/// </summary>
public sealed class DuplicateDetector : IDuplicateDetector
{
    public const int DayWindow = 3;
    public const double DefaultSimilarityThreshold = 0.60;

    private readonly ITenantDbContextFactory _tenantDbFactory;

    public DuplicateDetector(ITenantDbContextFactory tenantDbFactory)
    {
        _tenantDbFactory = tenantDbFactory;
    }

    public async Task<IReadOnlyList<DuplicateWarningDto>> FindPotentialDuplicatesAsync(
        Guid companyId,
        Guid userId,
        long amountMinorUnits,
        DateOnly expenseDate,
        string description,
        CancellationToken cancellationToken)
    {
        var minDate = expenseDate.AddDays(-DayWindow);
        var maxDate = expenseDate.AddDays(DayWindow);

        await using var db = await _tenantDbFactory.CreateDbContextAsync(cancellationToken);

        // Narrows candidates in SQL using IX_Expenses_CompanyId_SubmittedByUserId_AmountMinorUnits_ExpenseDate.
        var candidates = await db.Expenses
            .AsNoTracking()
            .Where(e =>
                e.CompanyId == companyId &&
                e.SubmittedByUserId == userId &&
                e.AmountMinorUnits == amountMinorUnits &&
                e.ExpenseDate >= minDate &&
                e.ExpenseDate <= maxDate)
            .Select(e => new
            {
                e.Id,
                e.ExpenseDate,
                e.Description,
                e.Status
            })
            .ToListAsync(cancellationToken);

        if (candidates.Count == 0)
        {
            return [];
        }

        var targetTokens = Tokenize(description);
        var warnings = new List<DuplicateWarningDto>();

        foreach (var candidate in candidates)
        {
            var similarity = ComputeJaccardSimilarity(targetTokens, Tokenize(candidate.Description));
            if (similarity >= DefaultSimilarityThreshold)
            {
                warnings.Add(new DuplicateWarningDto(
                    candidate.Id,
                    candidate.ExpenseDate,
                    candidate.Description,
                    candidate.Status,
                    Math.Round(similarity, 4)));
            }
        }

        return warnings
            .OrderByDescending(w => w.SimilarityScore)
            .ThenByDescending(w => w.ExpenseDate)
            .ThenByDescending(w => w.ExistingExpenseId)
            .ToArray();
    }

    public static double ComputeJaccardSimilarity(string left, string right) =>
        ComputeJaccardSimilarity(Tokenize(left), Tokenize(right));

    private static double ComputeJaccardSimilarity(HashSet<string> leftTokens, HashSet<string> rightTokens)
    {
        if (leftTokens.Count == 0 || rightTokens.Count == 0)
        {
            return 0.0;
        }

        var intersectionCount = 0;
        foreach (var token in leftTokens)
        {
            if (rightTokens.Contains(token))
            {
                intersectionCount++;
            }
        }

        var unionCount = leftTokens.Count + rightTokens.Count - intersectionCount;
        return unionCount == 0 ? 0.0 : (double)intersectionCount / unionCount;
    }

    public static HashSet<string> Tokenize(string? text)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(text))
        {
            return tokens;
        }

        var current = new StringBuilder();
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                current.Append(char.ToLowerInvariant(ch));
            }
            else if (current.Length > 0)
            {
                tokens.Add(current.ToString());
                current.Clear();
            }
        }

        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }
}
