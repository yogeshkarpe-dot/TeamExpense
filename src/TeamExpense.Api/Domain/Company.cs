namespace TeamExpense.Api.Domain;

public sealed class Company
{
    public Guid Id { get; set; }
    public string Slug { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string DatabaseName { get; set; } = string.Empty;
    public TenantProvisioningStatus ProvisioningStatus { get; set; } = TenantProvisioningStatus.Provisioning;
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAtUtc { get; set; }

    public ICollection<User> Users { get; set; } = [];
    public ICollection<CompanyInvitation> Invitations { get; set; } = [];
}
