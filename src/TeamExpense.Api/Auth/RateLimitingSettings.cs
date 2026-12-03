namespace TeamExpense.Api.Auth;

public static class RateLimitingPolicies
{
    public const string Registration = "RegistrationRateLimit";
    public const string Login = "LoginRateLimit";
}

public sealed class RateLimitingSettings
{
    public const string SectionName = "RateLimiting";

    public int RegistrationPermitLimit { get; set; } = 10;
    public int RegistrationWindowSeconds { get; set; } = 60;
    public int LoginPermitLimit { get; set; } = 15;
    public int LoginWindowSeconds { get; set; } = 60;
}

