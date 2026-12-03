namespace TeamExpense.Api.Data;

public sealed class TenancyOptions
{
    public const string SectionName = "Tenancy";

    public string TenantDatabaseDirectory { get; set; } = "tenants";
}

