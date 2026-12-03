using TeamExpense.Api.Domain;

namespace TeamExpense.Api.Services;

/// <summary>
/// Deterministic offline category classifier using normalized keyword matching.
/// Used automatically when Gemini integration is disabled or no API key is configured.
/// </summary>
public sealed class MockCategorySuggestionProvider : ICategorySuggestionProvider
{
    private static readonly (string Category, string[] Keywords)[] Rules =
    [
        ("Travel", ["flight", "airline", "uber", "lyft", "taxi", "train", "rail", "parking", "mileage", "toll", "transit", "airport", "bus"]),
        ("Lodging", ["hotel", "motel", "airbnb", "lodging", "stay", "accommodation", "resort"]),
        ("Meals", ["lunch", "dinner", "breakfast", "coffee", "cafe", "restaurant", "meal", "catering", "chipotle"]),
        ("Software", ["software", "license", "subscription", "saas", "github", "jetbrains", "cloud", "hosting", "domain"]),
        ("Supplies", ["supplies", "paper", "pen", "pens", "notebook", "notebooks", "keyboard", "mouse", "monitor", "cable", "cables", "stationery"])
    ];

    public Task<ProviderSuggestionResult> SuggestCategoryAsync(
        string normalizedDescription,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var tokens = DuplicateDetector.Tokenize(normalizedDescription);
        foreach (var (category, keywords) in Rules)
        {
            foreach (var keyword in keywords)
            {
                if (tokens.Contains(keyword))
                {
                    return Task.FromResult(ProviderSuggestionResult.Success(category));
                }
            }
        }

        return Task.FromResult(ProviderSuggestionResult.Success(ExpenseCategories.Fallback));
    }
}

