namespace TeamExpense.Api.Domain;

/// <summary>
/// Single-use, expiring company onboarding invitation. Stores only the SHA-256 hash of the invitation code.
/// </summary>
public sealed class CompanyInvitation : ITenantEntity
{
    public Guid Id { get; set; }
    public Guid CompanyId { get; set; }
    public Guid CreatedByUserId { get; set; }
    public string InvitedEmail { get; set; } = string.Empty;
    public string Permission { get; set; } = string.Empty;
    public string CodeHash { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
    public DateTime ExpiresAtUtc { get; set; }
    public DateTime? ConsumedAtUtc { get; set; }
    public Guid? ConsumedByUserId { get; set; }

    public Company? Company { get; set; }
    public User? CreatedByUser { get; set; }
    public User? ConsumedByUser { get; set; }
}

