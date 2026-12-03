namespace TeamExpense.Api.Auth;

/// <summary>
/// Server-controlled demo API key configuration.
/// Demo credentials are for local development and testing only; production must disable DemoAuth and use a real IdP.
/// </summary>
public sealed class DemoAuthOptions
{
    public const string SectionName = "DemoAuth";

    public bool Enabled { get; set; }
    public string SeededUserPassword { get; set; } = string.Empty;
    public Dictionary<string, DemoCredentialEntry> ApiKeys { get; set; } = new(StringComparer.Ordinal);
}

public sealed class DemoCredentialEntry
{
    public Guid UserId { get; set; }
    public Guid CompanyId { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public List<string> Permissions { get; set; } = [];
}

