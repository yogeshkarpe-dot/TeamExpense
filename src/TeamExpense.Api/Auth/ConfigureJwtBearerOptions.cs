using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using TeamExpense.Api.Data;
using TeamExpense.Api.Domain;

namespace TeamExpense.Api.Auth;

/// <summary>
/// Configures JWT Bearer validation (issuer, audience, lifetime, HMAC-SHA256 signature)
/// and verifies against MasterDbContext that the authenticated user and tenant remain active.
/// </summary>
public sealed class ConfigureJwtBearerOptions : IConfigureNamedOptions<JwtBearerOptions>
{
    private readonly JwtSigningKeyProvider _signingKeyProvider;
    private readonly IOptions<JwtOptions> _jwtOptions;

    public ConfigureJwtBearerOptions(
        JwtSigningKeyProvider signingKeyProvider,
        IOptions<JwtOptions> jwtOptions)
    {
        _signingKeyProvider = signingKeyProvider;
        _jwtOptions = jwtOptions;
    }

    public void Configure(string? name, JwtBearerOptions options)
    {
        if (!string.Equals(name, JwtBearerDefaults.AuthenticationScheme, StringComparison.Ordinal))
        {
            return;
        }

        var jwt = _jwtOptions.Value;

        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwt.Issuer,
            ValidateAudience = true,
            ValidAudience = jwt.Audience,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(5),
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = _signingKeyProvider.SigningKey,
            RequireSignedTokens = true,
            RequireExpirationTime = true,
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            NameClaimType = JwtRegisteredClaimNames.Name,
            RoleClaimType = "role"
        };

        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = async context =>
            {
                var principal = context.Principal;
                if (principal is null ||
                    !Guid.TryParse(principal.FindFirstValue(HttpTenantContext.UserIdClaimType), out var userId) ||
                    userId == Guid.Empty ||
                    !Guid.TryParse(principal.FindFirstValue(HttpTenantContext.CompanyIdClaimType), out var companyId) ||
                    companyId == Guid.Empty)
                {
                    context.Fail("Token is missing required tenant identity claims.");
                    return;
                }

                var masterDbFactory = context.HttpContext.RequestServices
                    .GetRequiredService<IDbContextFactory<MasterDbContext>>();
                await using var db = await masterDbFactory.CreateDbContextAsync(context.HttpContext.RequestAborted);

                var isActive = await db.Users
                    .AsNoTracking()
                    .AnyAsync(u =>
                        u.Id == userId &&
                        u.CompanyId == companyId &&
                        u.IsActive &&
                        u.Company != null &&
                        u.Company.IsActive &&
                        u.Company.ProvisioningStatus == TenantProvisioningStatus.Active,
                        context.HttpContext.RequestAborted);

                if (!isActive)
                {
                    context.Fail("User account or company tenant is inactive or unavailable.");
                }
            }
        };
    }

    public void Configure(JwtBearerOptions options) =>
        Configure(JwtBearerDefaults.AuthenticationScheme, options);
}
