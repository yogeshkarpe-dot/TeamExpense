using System.Security.Claims;

namespace TeamExpense.Api.Auth;

/// <summary>
/// Resolves tenant and user identity exclusively from the authenticated ClaimsPrincipal.
/// Throws UnauthorizedAccessException if accessed without an authenticated tenant context.
/// </summary>
public sealed class HttpTenantContext : ITenantContext
{
    public const string CompanyIdClaimType = "company_id";
    public const string UserIdClaimType = "user_id";
    public const string PermissionClaimType = "permission";

    private readonly IHttpContextAccessor _httpContextAccessor;

    public HttpTenantContext(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    private ClaimsPrincipal? Principal => _httpContextAccessor.HttpContext?.User;

    public bool IsAuthenticated =>
        Principal?.Identity?.IsAuthenticated == true &&
        TryGetGuidClaim(CompanyIdClaimType, out _) &&
        TryGetGuidClaim(UserIdClaimType, out _);

    public Guid CompanyId
    {
        get
        {
            if (Principal?.Identity?.IsAuthenticated != true ||
                !TryGetGuidClaim(CompanyIdClaimType, out var companyId))
            {
                throw new UnauthorizedAccessException("Authenticated tenant context is required.");
            }

            return companyId;
        }
    }

    public Guid UserId
    {
        get
        {
            if (Principal?.Identity?.IsAuthenticated != true ||
                !TryGetGuidClaim(UserIdClaimType, out var userId))
            {
                throw new UnauthorizedAccessException("Authenticated user context is required.");
            }

            return userId;
        }
    }

    public IReadOnlyCollection<string> Permissions =>
        Principal?.FindAll(PermissionClaimType).Select(c => c.Value).ToArray()
        ?? [];

    public bool HasPermission(string permission) =>
        Principal?.HasClaim(PermissionClaimType, permission) == true;

    private bool TryGetGuidClaim(string claimType, out Guid value)
    {
        value = Guid.Empty;
        var raw = Principal?.FindFirstValue(claimType);
        return !string.IsNullOrWhiteSpace(raw) && Guid.TryParse(raw, out value) && value != Guid.Empty;
    }
}

