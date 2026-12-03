namespace TeamExpense.Api.Domain;

/// <summary>
/// Lifecycle status of a company's dedicated physical SQLite tenant database.
/// </summary>
public enum TenantProvisioningStatus
{
    Provisioning = 0,
    Active = 1,
    Failed = 2,
    Suspended = 3
}

