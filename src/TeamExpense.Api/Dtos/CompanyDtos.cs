using System.ComponentModel.DataAnnotations;

namespace TeamExpense.Api.Dtos;

public sealed class RegisterCompanyRequest
{
    [Required(ErrorMessage = "CompanyName is required.")]
    [StringLength(200, MinimumLength = 1)]
    public string CompanyName { get; set; } = string.Empty;

    [Required(ErrorMessage = "AdminName is required.")]
    [StringLength(120, MinimumLength = 1)]
    public string AdminName { get; set; } = string.Empty;

    [Required(ErrorMessage = "Email is required.")]
    [EmailAddress(ErrorMessage = "Email format is invalid.")]
    [StringLength(200)]
    public string Email { get; set; } = string.Empty;

    [Required(ErrorMessage = "Password is required.")]
    [StringLength(128, MinimumLength = 8, ErrorMessage = "Password must be between 8 and 128 characters.")]
    public string Password { get; set; } = string.Empty;
}

public sealed record CompanyResponse(
    Guid Id,
    string Slug,
    string Name,
    bool IsActive,
    DateTime CreatedAtUtc);

public sealed record UserSummaryResponse(
    Guid Id,
    Guid CompanyId,
    string CompanyName,
    string Email,
    string DisplayName,
    string Role,
    IReadOnlyList<string> Permissions,
    bool IsActive,
    DateTime CreatedAtUtc);

public sealed record RegisterCompanyResponse(
    CompanyResponse Company,
    UserSummaryResponse Admin,
    string AccessToken,
    string TokenType,
    DateTime ExpiresAtUtc);

public sealed class CreateInvitationRequest
{
    [Required(ErrorMessage = "Email is required.")]
    [EmailAddress(ErrorMessage = "Email format is invalid.")]
    [StringLength(200)]
    public string Email { get; set; } = string.Empty;

    [Required(ErrorMessage = "Permission is required.")]
    [StringLength(50, MinimumLength = 1)]
    public string Permission { get; set; } = string.Empty;
}

public sealed record CreateInvitationResponse(
    Guid InvitationId,
    Guid CompanyId,
    string Email,
    string Permission,
    string InvitationCode,
    DateTime CreatedAtUtc,
    DateTime ExpiresAtUtc);

