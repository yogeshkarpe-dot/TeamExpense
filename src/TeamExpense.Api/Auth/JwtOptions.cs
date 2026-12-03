using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace TeamExpense.Api.Auth;

public sealed class JwtOptions
{
    public const string SectionName = "Jwt";
    public const int MinimumSigningKeyBytes = 32;

    public string Issuer { get; set; } = "TeamExpense.Api";
    public string Audience { get; set; } = "TeamExpense.Client";
    public string SigningKey { get; set; } = string.Empty;
    public int ExpirationMinutes { get; set; } = 60;
}

/// <summary>
/// Resolves the HMAC-SHA256 signing key from configuration/secret manager, failing closed outside Development.
/// </summary>
public sealed class JwtSigningKeyProvider
{
    private readonly SymmetricSecurityKey _signingKey;

    public JwtSigningKeyProvider(
        IOptions<JwtOptions> options,
        IHostEnvironment environment,
        ILogger<JwtSigningKeyProvider> logger)
    {
        var configured = options.Value.SigningKey;

        if (string.IsNullOrWhiteSpace(configured))
        {
            if (!environment.IsDevelopment())
            {
                throw new InvalidOperationException(
                    "Jwt:SigningKey must be configured via environment variables or secret manager outside Development.");
            }

            // Allows zero-config local evaluation without hardcoding a secret in source control.
            var ephemeralBytes = RandomNumberGenerator.GetBytes(JwtOptions.MinimumSigningKeyBytes);
            _signingKey = new SymmetricSecurityKey(ephemeralBytes);
            logger.LogWarning(
                "Jwt:SigningKey is not configured in User Secrets or environment variables. " +
                "Generated an ephemeral Development signing key; issued JWT tokens will become invalid after restart.");
            return;
        }

        var keyBytes = Encoding.UTF8.GetBytes(configured);
        if (keyBytes.Length < JwtOptions.MinimumSigningKeyBytes)
        {
            throw new InvalidOperationException(
                $"Jwt:SigningKey must be at least {JwtOptions.MinimumSigningKeyBytes} bytes (256 bits) for HMAC-SHA256.");
        }

        _signingKey = new SymmetricSecurityKey(keyBytes);
    }

    public SymmetricSecurityKey SigningKey => _signingKey;
}

