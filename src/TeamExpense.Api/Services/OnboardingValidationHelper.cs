using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TeamExpense.Api.Domain;
using TeamExpense.Api.Dtos;
using TeamExpense.Api.Exceptions;

namespace TeamExpense.Api.Services;

internal static class OnboardingValidationHelper
{
    public static string NormalizeEmail(string? rawEmail)
    {
        var normalized = rawEmail?.Trim().ToLowerInvariant() ?? string.Empty;
        if (normalized.Length == 0 || normalized.Length > 200 || normalized.Any(char.IsWhiteSpace))
        {
            throw new ValidationException("Email must be a valid non-empty address up to 200 characters.");
        }

        var atIndex = normalized.IndexOf('@');
        if (atIndex <= 0 || atIndex != normalized.LastIndexOf('@') || atIndex == normalized.Length - 1)
        {
            throw new ValidationException("Email format is invalid.");
        }

        var domain = normalized[(atIndex + 1)..];
        if (!domain.Contains('.') || domain.StartsWith('.') || domain.EndsWith('.'))
        {
            throw new ValidationException("Email domain is invalid.");
        }

        if (!MailAddress.TryCreate(normalized, out var parsed) ||
            !string.Equals(parsed.Address, normalized, StringComparison.Ordinal))
        {
            throw new ValidationException("Email format is invalid.");
        }

        return normalized;
    }

    public static string NormalizeRequiredText(string? value, string fieldName, int maxLength)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > maxLength)
        {
            throw new ValidationException($"{fieldName} must be between 1 and {maxLength} characters.");
        }

        return trimmed;
    }

    public static void ValidatePassword(string? password, bool enforceMinimumLength)
    {
        if (string.IsNullOrWhiteSpace(password))
        {
            throw new ValidationException("Password is required.");
        }

        if (password.Length > 128)
        {
            throw new ValidationException("Password cannot exceed 128 characters.");
        }

        if (enforceMinimumLength && password.Length < 8)
        {
            throw new ValidationException("Password must be at least 8 characters.");
        }
    }

    public static string BuildUniqueSlug(string companyName, Guid companyId)
    {
        var sb = new StringBuilder(48);
        var lastWasDash = false;

        foreach (var ch in companyName.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(ch);
                lastWasDash = false;
            }
            else if (!lastWasDash && sb.Length > 0)
            {
                sb.Append('-');
                lastWasDash = true;
            }

            if (sb.Length >= 48)
            {
                break;
            }
        }

        var prefix = sb.ToString().Trim('-');
        if (prefix.Length == 0)
        {
            prefix = "company";
        }

        return $"{prefix}-{companyId:N}"[..Math.Min(64, prefix.Length + 1 + 8)];
    }

    public static string GenerateInvitationCode()
    {
        var bytes = RandomNumberGenerator.GetBytes(24);
        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    public static string HashInvitationCode(string rawCode)
    {
        var bytes = Encoding.UTF8.GetBytes(rawCode.Trim());
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    public static bool IsUniqueConstraintViolation(DbUpdateException exception) =>
        exception.InnerException is SqliteException sqliteEx &&
        sqliteEx.SqliteErrorCode == 19 &&
        (sqliteEx.SqliteExtendedErrorCode == 2067 ||
         sqliteEx.Message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase));

    public static CompanyResponse MapCompany(Company company) =>
        new(company.Id, company.Slug, company.Name, company.IsActive, company.CreatedAtUtc);

    public static UserSummaryResponse MapUser(User user, string companyName, IReadOnlyList<string> permissions) =>
        new(
            user.Id,
            user.CompanyId,
            companyName,
            user.Email,
            user.DisplayName,
            user.Role,
            permissions,
            user.IsActive,
            user.CreatedAtUtc);
}

