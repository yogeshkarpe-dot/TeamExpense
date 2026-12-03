using Microsoft.Extensions.Options;
using TeamExpense.Api.Dtos;
using TeamExpense.Api.Exceptions;

namespace TeamExpense.Api.Services;

public sealed class CategorySuggestionOptions
{
    public const string SectionName = "CategorySuggestion";

    public int TimeoutMs { get; set; } = 500;
}

public interface ICategoryModel
{
    Task<string?> PredictCategoryAsync(string description, CancellationToken cancellationToken);
}

/// <summary>
/// Deterministic local/mock category classifier for zero-cost offline execution.
/// </summary>
public sealed class MockKeywordCategoryModel : ICategoryModel
{
    private static readonly (string Category, string[] Keywords)[] Rules =
    [
        ("Travel", ["flight", "airline", "uber", "lyft", "taxi", "train", "rail", "parking", "mileage", "toll", "transit"]),
        ("Lodging", ["hotel", "motel", "airbnb", "lodging", "stay", "accommodation", "resort"]),
        ("Meals", ["lunch", "dinner", "breakfast", "coffee", "cafe", "restaurant", "meal", "catering", "chipotle"]),
        ("Software", ["software", "license", "subscription", "saas", "github", "jetbrains", "cloud", "hosting", "domain"]),
        ("Supplies", ["supplies", "paper", "pen", "notebook", "keyboard", "mouse", "monitor", "cable", "stationery"])
    ];

    public Task<string?> PredictCategoryAsync(string description, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var tokens = DuplicateDetector.Tokenize(description);
        foreach (var (category, keywords) in Rules)
        {
            foreach (var keyword in keywords)
            {
                if (tokens.Contains(keyword))
                {
                    return Task.FromResult<string?>(category);
                }
            }
        }

        return Task.FromResult<string?>("Other");
    }
}

public interface ICategorySuggester
{
    Task<SuggestCategoryResponse> SuggestAsync(string description, CancellationToken cancellationToken);
}

/// <summary>
/// Wraps the category model with a bounded timeout and strict allow-list validation,
/// falling back to "Other" when the model times out, errors, or returns an invalid category.
/// </summary>
public sealed class ResilientCategorySuggester : ICategorySuggester
{
    public const string FallbackCategory = "Other";

    private static readonly HashSet<string> AllowedCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Travel",
        "Lodging",
        "Meals",
        "Software",
        "Supplies",
        "Other"
    };

    private readonly ICategoryModel _model;
    private readonly IOptionsMonitor<CategorySuggestionOptions> _options;
    private readonly ILogger<ResilientCategorySuggester> _logger;

    public ResilientCategorySuggester(
        ICategoryModel model,
        IOptionsMonitor<CategorySuggestionOptions> options,
        ILogger<ResilientCategorySuggester> logger)
    {
        _model = model;
        _options = options;
        _logger = logger;
    }

    public async Task<SuggestCategoryResponse> SuggestAsync(
        string description,
        CancellationToken cancellationToken)
    {
        var trimmed = description?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > 500)
        {
            throw new ValidationException("Description must be between 1 and 500 characters.");
        }

        var timeoutMs = Math.Clamp(_options.CurrentValue.TimeoutMs, 50, 10_000);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeoutMs);

        try
        {
            var rawPrediction = await _model.PredictCategoryAsync(trimmed, timeoutCts.Token);
            var normalized = rawPrediction?.Trim() ?? string.Empty;

            if (AllowedCategories.TryGetValue(normalized, out var canonicalCategory))
            {
                return new SuggestCategoryResponse(canonicalCategory, FallbackUsed: false, FallbackReason: null);
            }

            _logger.LogWarning(
                "Category model returned invalid category '{RawCategory}'. Falling back to '{Fallback}'.",
                rawPrediction,
                FallbackCategory);

            return new SuggestCategoryResponse(
                FallbackCategory,
                FallbackUsed: true,
                FallbackReason: "Model returned an invalid category; defaulted to 'Other'.");
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Category suggestion timed out after {TimeoutMs}ms. Falling back to '{Fallback}'.",
                timeoutMs,
                FallbackCategory);

            return new SuggestCategoryResponse(
                FallbackCategory,
                FallbackUsed: true,
                FallbackReason: "Category model did not respond in time; defaulted to 'Other'.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Category suggestion model failed. Falling back to '{Fallback}'.",
                FallbackCategory);

            return new SuggestCategoryResponse(
                FallbackCategory,
                FallbackUsed: true,
                FallbackReason: "Category model was unavailable; defaulted to 'Other'.");
        }
    }
}

