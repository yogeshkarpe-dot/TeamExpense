namespace TeamExpense.Api.Services;

public sealed record ProviderSuggestionResult(
    bool Succeeded,
    string? RawCategory,
    string? FailureReason = null)
{
    public static ProviderSuggestionResult Success(string rawCategory) =>
        new(true, rawCategory, null);

    public static ProviderSuggestionResult Failure(string reason) =>
        new(false, null, reason);
}

public interface ICategorySuggestionProvider
{
    Task<ProviderSuggestionResult> SuggestCategoryAsync(
        string normalizedDescription,
        CancellationToken cancellationToken);
}

