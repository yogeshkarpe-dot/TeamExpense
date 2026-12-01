namespace TeamExpense.Api.Domain;

/// <summary>
/// Persisted idempotency record for processed external payment webhook events.
/// </summary>
public sealed class PaymentWebhookEvent
{
    public Guid Id { get; set; }
    public string EventId { get; set; } = string.Empty;
    public DateTime ProcessedAtUtc { get; set; }
}
