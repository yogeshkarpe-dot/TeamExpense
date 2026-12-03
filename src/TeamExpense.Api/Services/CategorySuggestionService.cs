using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TeamExpense.Api.Domain;
using TeamExpense.Api.Dtos;
using TeamExpense.Api.Exceptions;

namespace TeamExpense.Api.Services;

public interface ICategorySuggestionService
{
    Task<SuggestCategoryResponse> SuggestAsync(string description, CancellationToken cancellationToken);
}

/// <summary>
/// Routes category suggestion to Gemini when enabled and configured with an API key,
/// or to the deterministic local Mock provider otherwise.
/// Enforces bounded timeouts, preserves incoming cancellation, validates output categories,
/// and degrades safely to Fallback when Gemini fails or returns invalid output.
/// </summary>
public sealed class CategorySuggestionService : ICategorySuggestionService
{
    public const string FallbackMessage = "AI categorization is temporarily unavailable.";

    private readonly ICategorySuggestionProvider _geminiProvider;
    private readonly ICategorySuggestionProvider _mockProvider;
    private readonly IOptionsMonitor<GeminiOptions> _options;
    private readonly ILogger<CategorySuggestionService> _logger;

    public CategorySuggestionService(
        [FromKeyedServices(CategorySuggestionSources.Gemini)] ICategorySuggestionProvider geminiProvider,
        [FromKeyedServices(CategorySuggestionSources.Mock)] ICategorySuggestionProvider mockProvider,
        IOptionsMonitor<GeminiOptions> options,
        ILogger<CategorySuggestionService> logger)
    {
        _geminiProvider = geminiProvider;
        _mockProvider = mockProvider;
        _options = options;
        _logger = logger;
    }

    public async Task<SuggestCategoryResponse> SuggestAsync(
        string description,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var normalized = description?.Trim() ?? string.Empty;
        if (normalized.Length == 0 || normalized.Length > 500)
        {
            throw new ValidationException("Description must be between 1 and 500 characters.");
        }

        var settings = _options.CurrentValue;
        var useGemini = settings.Enabled && !string.IsNullOrWhiteSpace(settings.ApiKey);

        if (!useGemini)
        {
            _logger.LogInformation(
                "Using Mock category suggestion provider (GeminiEnabled={Enabled}, HasApiKey={HasApiKey}).",
                settings.Enabled,
                !string.IsNullOrWhiteSpace(settings.ApiKey));

            return await InvokeProviderAsync(
                _mockProvider,
                CategorySuggestionSources.Mock,
                normalized,
                timeout: null,
                cancellationToken);
        }

        var timeoutSeconds = Math.Clamp(settings.TimeoutSeconds, 1, 60);
        return await InvokeProviderAsync(
            _geminiProvider,
            CategorySuggestionSources.Gemini,
            normalized,
            TimeSpan.FromSeconds(timeoutSeconds),
            cancellationToken);
    }

    private async Task<SuggestCategoryResponse> InvokeProviderAsync(
        ICategorySuggestionProvider provider,
        string sourceName,
        string normalizedDescription,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = timeout.HasValue
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : null;

        if (timeoutCts is not null && timeout.HasValue)
        {
            timeoutCts.CancelAfter(timeout.Value);
        }

        var effectiveToken = timeoutCts?.Token ?? cancellationToken;

        ProviderSuggestionResult result;
        try
        {
            result = await provider.SuggestCategoryAsync(normalizedDescription, effectiveToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Never swallow caller-initiated request cancellation.
            throw;
        }
        catch (OperationCanceledException) when (timeoutCts?.IsCancellationRequested == true)
        {
            _logger.LogWarning(
                "{ProviderSource} category suggestion timed out after {TimeoutSeconds}s. Returning fallback.",
                sourceName,
                timeout?.TotalSeconds);
            return CreateFallbackResponse();
        }
        catch (TimeoutException ex)
        {
            _logger.LogWarning(ex, "{ProviderSource} category suggestion timed out. Returning fallback.", sourceName);
            return CreateFallbackResponse();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unexpected exception invoking {ProviderSource} category suggestion provider. Returning fallback.", sourceName);
            return CreateFallbackResponse();
        }

        if (!result.Succeeded)
        {
            _logger.LogWarning(
                "{ProviderSource} category suggestion failed ({FailureReason}). Returning fallback.",
                sourceName,
                result.FailureReason ?? "Unknown provider error.");
            return CreateFallbackResponse();
        }

        if (!ExpenseCategories.TryNormalize(result.RawCategory, out var canonicalCategory))
        {
            _logger.LogWarning(
                "{ProviderSource} category provider returned unsupported category '{RawCategory}'. Returning fallback.",
                sourceName,
                result.RawCategory);
            return CreateFallbackResponse();
        }

        return new SuggestCategoryResponse(
            canonicalCategory,
            sourceName,
            IsFallback: false);
    }

    private static SuggestCategoryResponse CreateFallbackResponse() =>
        new(
            ExpenseCategories.Fallback,
            CategorySuggestionSources.Fallback,
            IsFallback: true,
            Message: FallbackMessage);
}
