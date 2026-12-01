namespace TeamExpense.Api.Domain;

/// <summary>
/// Marks entities owned by a single tenant (company) for global query filtering and write validation.
/// </summary>
public interface ITenantEntity
{
    Guid CompanyId { get; }
}

