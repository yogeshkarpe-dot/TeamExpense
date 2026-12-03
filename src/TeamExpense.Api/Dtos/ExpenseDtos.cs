using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using TeamExpense.Api.Domain;

namespace TeamExpense.Api.Dtos;

public sealed class CreateExpenseRequest
{
    public const decimal MinAmount = 0.01m;
    public const decimal MaxAmount = 1_000_000.00m;

    [Range(typeof(decimal), "0.01", "1000000.00", ParseLimitsInInvariantCulture = true, ErrorMessage = "Amount must be between 0.01 and 1,000,000.00.")]
    public decimal Amount { get; set; }

    [StringLength(3, MinimumLength = 3, ErrorMessage = "Currency must be a 3-letter ISO code.")]
    public string Currency { get; set; } = "USD";

    [Required(ErrorMessage = "ExpenseDate is required.")]
    public DateOnly? ExpenseDate { get; set; }

    [Required(ErrorMessage = "Description is required.")]
    [StringLength(500, MinimumLength = 1)]
    public string Description { get; set; } = string.Empty;

    [Required(ErrorMessage = "Category is required.")]
    [StringLength(100, MinimumLength = 1)]
    public string Category { get; set; } = string.Empty;
}

public sealed class RejectExpenseRequest
{
    [StringLength(500)]
    public string? Reason { get; set; }
}

public sealed record ExpenseResponse(
    Guid Id,
    Guid CompanyId,
    Guid SubmittedByUserId,
    long AmountMinorUnits,
    decimal Amount,
    string Currency,
    DateOnly ExpenseDate,
    string Description,
    string Category,
    ExpenseStatus Status,
    string? RejectionReason,
    Guid? ReviewedByUserId,
    DateTime? ReviewedAtUtc,
    DateTime? PaidAtUtc,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc);

public sealed record DuplicateWarningDto(
    Guid ExistingExpenseId,
    DateOnly ExpenseDate,
    string Description,
    ExpenseStatus Status,
    double SimilarityScore);

public sealed record CreateExpenseResponse(
    ExpenseResponse Expense,
    IReadOnlyList<DuplicateWarningDto> DuplicateWarnings);

public sealed record PagedResponse<T>(
    IReadOnlyList<T> Items,
    int Page,
    int PageSize,
    int TotalCount,
    int TotalPages);

public sealed record MonthlyTotalResponse(
    Guid CompanyId,
    int Year,
    int Month,
    long TotalMinorUnits,
    decimal TotalAmount,
    string Currency,
    DateTime ComputedAtUtc);

public sealed class SuggestCategoryRequest
{
    [Required(ErrorMessage = "Description is required.")]
    [StringLength(500, MinimumLength = 1)]
    public string Description { get; set; } = string.Empty;
}

public static class CategorySuggestionSources
{
    public const string Gemini = "Gemini";
    public const string Mock = "Mock";
    public const string Fallback = "Fallback";
}

public sealed record SuggestCategoryResponse(
    string SuggestedCategory,
    string Source,
    bool IsFallback,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Message = null);
