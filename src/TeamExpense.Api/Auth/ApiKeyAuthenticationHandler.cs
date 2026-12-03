using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace TeamExpense.Api.Auth;

/// <summary>
/// Authenticates requests via the X-Api-Key header against server-configured demo credentials.
/// Never trusts client-supplied company, user, or role headers.
/// </summary>
public sealed class ApiKeyAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "ApiKey";
    public const string HeaderName = "X-Api-Key";
    public const string ApproverPermission = AppPermissions.Approver;

    private readonly IOptionsMonitor<DemoAuthOptions> _demoAuthOptions;

    public ApiKeyAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IOptionsMonitor<DemoAuthOptions> demoAuthOptions)
        : base(options, logger, encoder)
    {
        _demoAuthOptions = demoAuthOptions;
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(HeaderName, out var providedValues))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var apiKey = providedValues.ToString().Trim();
        if (string.IsNullOrEmpty(apiKey))
        {
            return Task.FromResult(AuthenticateResult.Fail("API key header is empty."));
        }

        var demoConfig = _demoAuthOptions.CurrentValue;
        if (!demoConfig.Enabled)
        {
            return Task.FromResult(AuthenticateResult.Fail("Demo API key authentication is disabled."));
        }

        if (!demoConfig.ApiKeys.TryGetValue(apiKey, out var credential) ||
            credential.UserId == Guid.Empty ||
            credential.CompanyId == Guid.Empty)
        {
            return Task.FromResult(AuthenticateResult.Fail("Invalid API key."));
        }

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, credential.UserId.ToString()),
            new(HttpTenantContext.UserIdClaimType, credential.UserId.ToString()),
            new(HttpTenantContext.CompanyIdClaimType, credential.CompanyId.ToString()),
            new(ClaimTypes.Name, credential.DisplayName)
        };

        foreach (var permission in credential.Permissions.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(permission))
            {
                claims.Add(new Claim(HttpTenantContext.PermissionClaimType, permission));
            }
        }

        var identity = new ClaimsIdentity(claims, SchemeName);
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, SchemeName);

        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}

