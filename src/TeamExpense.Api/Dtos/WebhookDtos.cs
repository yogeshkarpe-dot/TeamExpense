using System.ComponentModel.DataAnnotations;

namespace TeamExpense.Api.Dtos;

public sealed class PaymentWebhookRequest
{
    [Required(ErrorMessage = "EventId is required.")]
    [StringLength(128, MinimumLength = 1)]
    public string EventId { get; set; } = string.Empty;
}

public sealed record PaymentWebhookResponse(
    string EventId,
    bool Processed,
    DateTime ProcessedAtUtc);
