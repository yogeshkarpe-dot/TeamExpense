namespace TeamExpense.Api.Domain;

/// <summary>
/// Canonical expense categories supported by AI classification and schema validation.
/// </summary>
public static class ExpenseCategories
{
    public const string Fallback = "Other";

    public static readonly IReadOnlyList<string> Supported =
    [
        "Travel",
        "Lodging",
        "Meals",
        "Software",
        "Supplies",
        "Other"
    ];

    private static readonly Dictionary<string, string> CanonicalMap =
        Supported.ToDictionary(c => c, c => c, StringComparer.OrdinalIgnoreCase);

    public static bool TryNormalize(string? rawCategory, out string canonicalCategory)
    {
        if (!string.IsNullOrWhiteSpace(rawCategory) &&
            CanonicalMap.TryGetValue(rawCategory.Trim(), out var match))
        {
            canonicalCategory = match;
            return true;
        }

        canonicalCategory = string.Empty;
        return false;
    }
}

