namespace TeamExpense.Api.Domain;

public sealed class PaymentWebhookEvent : ITenantEntity
{
    public Guid Id { get; set; }
    public string EventId { get; set; } = string.Empty;
    public Guid CompanyId { get; set; }
    public Guid ExpenseId { get; set; }
    public DateTime ProcessedAtUtc { get; set; }

    public Company? Company { get; set; }
    public Expense? Expense { get; set; }
}

