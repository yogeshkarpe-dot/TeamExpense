using System.ComponentModel.DataAnnotations;

namespace TeamExpense.Api.Dtos;

public sealed class RegisterWithInvitationRequest
{
    [Required(ErrorMessage = "Name is required.")]
    [StringLength(120, MinimumLength = 1)]
    public string Name { get; set; } = string.Empty;

    [Required(ErrorMessage = "Email is required.")]
    [EmailAddress(ErrorMessage = "Email format is invalid.")]
    [StringLength(200)]
    public string Email { get; set; } = string.Empty;

    [Required(ErrorMessage = "Password is required.")]
    [StringLength(128, MinimumLength = 8, ErrorMessage = "Password must be between 8 and 128 characters.")]
    public string Password { get; set; } = string.Empty;

    [Required(ErrorMessage = "InvitationCode is required.")]
    [StringLength(128, MinimumLength = 1)]
    public string InvitationCode { get; set; } = string.Empty;
}

public sealed class LoginRequest
{
    [Required(ErrorMessage = "Email is required.")]
    [EmailAddress(ErrorMessage = "Email format is invalid.")]
    [StringLength(200)]
    public string Email { get; set; } = string.Empty;

    [Required(ErrorMessage = "Password is required.")]
    [StringLength(128, MinimumLength = 1)]
    public string Password { get; set; } = string.Empty;
}

public sealed record AuthResponse(
    UserSummaryResponse User,
    string AccessToken,
    string TokenType,
    DateTime ExpiresAtUtc);

public sealed record CurrentUserResponse(
    Guid UserId,
    Guid CompanyId,
    string CompanyName,
    string Email,
    string DisplayName,
    string Role,
    IReadOnlyList<string> Permissions,
    bool IsActive,
    string AuthenticationType);

