using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using TeamExpense.Api.Exceptions;

namespace TeamExpense.Api.Data;

public sealed record ResolvedTenantDatabase(
    Guid CompanyId,
    string DatabaseName,
    string FullPath,
    string ConnectionString);

/// <summary>
/// Validates canonical tenant database paths strictly under the configured application-owned
/// root directory and constructs SQLite connection strings safely via SqliteConnectionStringBuilder.
/// </summary>
public sealed partial class TenantPathResolver
{
    [GeneratedRegex(@"^[a-zA-Z0-9._-]+\.db$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeDatabaseFilenameRegex();

    private readonly IOptions<TenancyOptions> _options;
    private readonly IHostEnvironment _environment;

    public TenantPathResolver(
        IOptions<TenancyOptions> options,
        IHostEnvironment environment)
    {
        _options = options;
        _environment = environment;
    }

    public string GetCanonicalRootDirectory()
    {
        var configured = _options.Value.TenantDatabaseDirectory;
        if (string.IsNullOrWhiteSpace(configured))
        {
            configured = "tenants";
        }

        var combined = Path.IsPathRooted(configured)
            ? configured
            : Path.Combine(_environment.ContentRootPath, configured);

        return Path.GetFullPath(combined)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    public static string GenerateTrustedDatabaseName(Guid companyId)
    {
        if (companyId == Guid.Empty)
        {
            throw new ArgumentException("CompanyId must be non-empty.", nameof(companyId));
        }

        return $"tenant_{companyId:N}.db";
    }

    public string ValidateAndResolvePath(string? databaseName)
    {
        if (string.IsNullOrWhiteSpace(databaseName))
        {
            throw new ForbiddenException("Tenant database name is missing or invalid.");
        }

        var trimmed = databaseName.Trim();
        if (!string.Equals(trimmed, databaseName, StringComparison.Ordinal) ||
            trimmed.Contains('\0') ||
            trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.Contains('/') ||
            trimmed.Contains('\\') ||
            Path.IsPathRooted(trimmed) ||
            !string.Equals(Path.GetFileName(trimmed), trimmed, StringComparison.Ordinal) ||
            !SafeDatabaseFilenameRegex().IsMatch(trimmed))
        {
            throw new ForbiddenException("Invalid tenant database path.");
        }

        var rootDir = GetCanonicalRootDirectory();
        var rootWithSeparator = rootDir + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(Path.Combine(rootDir, trimmed));

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!fullPath.StartsWith(rootWithSeparator, comparison))
        {
            throw new ForbiddenException("Tenant database path escapes configured root directory.");
        }

        return fullPath;
    }

    public ResolvedTenantDatabase ResolveExistingDatabase(Guid companyId, string? databaseName)
    {
        var fullPath = ValidateAndResolvePath(databaseName);
        if (!File.Exists(fullPath))
        {
            throw new ServiceUnavailableException("Tenant database is missing or unavailable.");
        }

        return new ResolvedTenantDatabase(
            companyId,
            databaseName!.Trim(),
            fullPath,
            BuildConnectionString(fullPath, allowCreate: false));
    }

    public ResolvedTenantDatabase ResolveProvisioningDatabase(Guid companyId, string? databaseName)
    {
        var rootDir = GetCanonicalRootDirectory();
        Directory.CreateDirectory(rootDir);

        var fullPath = ValidateAndResolvePath(databaseName);
        return new ResolvedTenantDatabase(
            companyId,
            databaseName!.Trim(),
            fullPath,
            BuildConnectionString(fullPath, allowCreate: true));
    }

    public static string BuildConnectionString(string fullPath, bool allowCreate)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = allowCreate ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite,
            ForeignKeys = true
        };

        return builder.ConnectionString;
    }
}

