using System.Security.Claims;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using TeamExpense.Api.Domain;

namespace TeamExpense.Api.Auth;

public sealed record AuthTokenResult(
    string AccessToken,
    string TokenType,
    DateTime ExpiresAtUtc);

public interface IJwtTokenService
{
    AuthTokenResult CreateAccessToken(User user);
}

/// <summary>
/// Issues signed HMAC-SHA256 JWT access tokens containing server-derived user, tenant, and permission claims.
/// </summary>
public sealed class JwtTokenService : IJwtTokenService
{
    private readonly JwtSigningKeyProvider _signingKeyProvider;
    private readonly IOptionsMonitor<JwtOptions> _jwtOptions;
    private readonly JsonWebTokenHandler _tokenHandler = new();

    public JwtTokenService(
        JwtSigningKeyProvider signingKeyProvider,
        IOptionsMonitor<JwtOptions> jwtOptions)
    {
        _signingKeyProvider = signingKeyProvider;
        _jwtOptions = jwtOptions;
    }

    public AuthTokenResult CreateAccessToken(User user)
    {
        var options = _jwtOptions.CurrentValue;
        var now = DateTime.UtcNow;
        var expirationMinutes = options.ExpirationMinutes <= 0 ? 60 : options.ExpirationMinutes;
        var expiresAtUtc = now.AddMinutes(expirationMinutes);

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
            new(JwtRegisteredClaimNames.Email, user.Email),
            new(JwtRegisteredClaimNames.Name, user.DisplayName),
            new(HttpTenantContext.UserIdClaimType, user.Id.ToString()),
            new(HttpTenantContext.CompanyIdClaimType, user.CompanyId.ToString()),
            new("role", user.Role)
        };

        foreach (var permission in AppPermissions.Parse(user.Permissions))
        {
            claims.Add(new Claim(HttpTenantContext.PermissionClaimType, permission));
        }

        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = options.Issuer,
            Audience = options.Audience,
            Subject = new ClaimsIdentity(claims),
            NotBefore = now,
            IssuedAt = now,
            Expires = expiresAtUtc,
            SigningCredentials = new SigningCredentials(_signingKeyProvider.SigningKey, SecurityAlgorithms.HmacSha256)
        };

        var token = _tokenHandler.CreateToken(descriptor);
        return new AuthTokenResult(token, "Bearer", expiresAtUtc);
    }
}

