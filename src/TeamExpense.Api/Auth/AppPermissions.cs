namespace TeamExpense.Api.Auth;

/// <summary>
/// Canonical application permission and role identifiers.
/// </summary>
public static class AppPermissions
{
    public const string Employee = "Employee";
    public const string Approver = "Approver";
    public const string CompanyAdmin = "CompanyAdmin";

    private static readonly Dictionary<string, string> InvitationAllowedMap = new(StringComparer.OrdinalIgnoreCase)
    {
        [Employee] = Employee,
        [Approver] = Approver
    };

    private static readonly Dictionary<string, string> AllKnownMap = new(StringComparer.OrdinalIgnoreCase)
    {
        [Employee] = Employee,
        [Approver] = Approver,
        [CompanyAdmin] = CompanyAdmin
    };

    public static bool TryNormalizeInvitationPermission(string? raw, out string canonical)
    {
        if (!string.IsNullOrWhiteSpace(raw) && InvitationAllowedMap.TryGetValue(raw.Trim(), out var normalized))
        {
            canonical = normalized;
            return true;
        }

        canonical = string.Empty;
        return false;
    }

    public static string[] Parse(string? serialized)
    {
        if (string.IsNullOrWhiteSpace(serialized))
        {
            return [];
        }

        return serialized
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => AllKnownMap.TryGetValue(p, out var canonical) ? canonical : p)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    public static string Serialize(IEnumerable<string> permissions) =>
        string.Join(',', permissions
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Select(p => AllKnownMap.TryGetValue(p, out var canonical) ? canonical : p)
            .Distinct(StringComparer.Ordinal));
}

