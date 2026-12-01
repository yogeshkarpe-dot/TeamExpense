namespace TeamExpense.Api.Auth;

/// <summary>
/// Scoped request identity and tenant context. Fails closed when no authenticated tenant is present.
/// </summary>
public interface ITenantContext
{
    bool IsAuthenticated { get; }
    Guid CompanyId { get; }
    Guid UserId { get; }
    IReadOnlyCollection<string> Permissions { get; }
    bool HasPermission(string permission);
}

