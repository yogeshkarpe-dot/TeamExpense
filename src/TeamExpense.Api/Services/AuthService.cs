using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TeamExpense.Api.Auth;
using TeamExpense.Api.Data;
using TeamExpense.Api.Domain;
using TeamExpense.Api.Dtos;
using TeamExpense.Api.Exceptions;

namespace TeamExpense.Api.Services;

public interface IAuthService
{
    Task<AuthResponse> RegisterWithInvitationAsync(
        RegisterWithInvitationRequest request,
        CancellationToken cancellationToken);

    Task<AuthResponse> LoginAsync(
        LoginRequest request,
        CancellationToken cancellationToken);

    Task<CurrentUserResponse> GetCurrentUserAsync(
        ClaimsPrincipal principal,
        CancellationToken cancellationToken);
}

public sealed class AuthService : IAuthService
{
    private static readonly User DummyUser = new() { Id = Guid.Empty, Email = "dummy@example.invalid" };
    private static readonly string DummyPasswordHash = new PasswordHasher<User>().HashPassword(DummyUser, "DummyPassword!123");

    private readonly AppDbContext _tenantDb;
    private readonly ISystemDbContextFactory _systemDbFactory;
    private readonly ITenantContext _tenantContext;
    private readonly IPasswordHasher<User> _passwordHasher;
    private readonly IJwtTokenService _jwtTokenService;
    private readonly ILogger<AuthService> _logger;

    public AuthService(
        AppDbContext tenantDb,
        ISystemDbContextFactory systemDbFactory,
        ITenantContext tenantContext,
        IPasswordHasher<User> passwordHasher,
        IJwtTokenService jwtTokenService,
        ILogger<AuthService> logger)
    {
        _tenantDb = tenantDb;
        _systemDbFactory = systemDbFactory;
        _tenantContext = tenantContext;
        _passwordHasher = passwordHasher;
        _jwtTokenService = jwtTokenService;
        _logger = logger;
    }

    public async Task<AuthResponse> RegisterWithInvitationAsync(
        RegisterWithInvitationRequest request,
        CancellationToken cancellationToken)
    {
        var displayName = OnboardingValidationHelper.NormalizeRequiredText(request.Name, nameof(request.Name), 120);
        var normalizedEmail = OnboardingValidationHelper.NormalizeEmail(request.Email);
        OnboardingValidationHelper.ValidatePassword(request.Password, enforceMinimumLength: true);
        var rawCode = OnboardingValidationHelper.NormalizeRequiredText(request.InvitationCode, nameof(request.InvitationCode), 128);

        var codeHash = OnboardingValidationHelper.HashInvitationCode(rawCode);
        var now = DateTime.UtcNow;

        await using var sysDb = _systemDbFactory.CreateDbContext();

        // Step 1 (outside explicit tx): narrowly scoped lookup by invitation code hash to avoid SQLite DEFERRED read-to-write lock upgrade issues.
        var invitation = await sysDb.CompanyInvitations
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Include(i => i.Company)
            .FirstOrDefaultAsync(i => i.CodeHash == codeHash, cancellationToken);

        if (invitation is null)
        {
            throw new ValidationException("Invalid invitation code.");
        }

        if (invitation.ConsumedAtUtc.HasValue)
        {
            throw new ConflictException("This invitation has already been used.");
        }

        if (invitation.ExpiresAtUtc <= now)
        {
            throw new ValidationException("This invitation has expired.");
        }

        if (!string.Equals(invitation.InvitedEmail, normalizedEmail, StringComparison.Ordinal))
        {
            throw new ValidationException("Email does not match the invitation.");
        }

        if (invitation.Company is null || !invitation.Company.IsActive)
        {
            throw new ConflictException("The company for this invitation is inactive.");
        }

        if (!AppPermissions.TryNormalizeInvitationPermission(invitation.Permission, out var canonicalPermission))
        {
            throw new ForbiddenException("Invitation contains a disallowed permission.");
        }

        var emailExists = await sysDb.Users
            .IgnoreQueryFilters()
            .AsNoTracking()
            .AnyAsync(u => u.Email == normalizedEmail, cancellationToken);

        if (emailExists)
        {
            throw new ConflictException("An account with this email already exists.");
        }

        var newUserId = Guid.NewGuid();
        var permissions = new[] { canonicalPermission };
        var user = new User
        {
            Id = newUserId,
            CompanyId = invitation.CompanyId,
            Email = normalizedEmail,
            DisplayName = displayName,
            Role = canonicalPermission,
            Permissions = AppPermissions.Serialize(permissions),
            IsActive = true,
            CreatedAtUtc = now
        };
        user.PasswordHash = _passwordHasher.HashPassword(user, request.Password);

        await using var transaction = await sysDb.Database.BeginTransactionAsync(cancellationToken);

        // Step 2 (first SQL statement in tx is UPDATE without ConsumedByUserId yet so FK constraint
        // is satisfied once User is inserted): SQLite acquires write lock cleanly via busy_timeout
        // and guarantees single-use consumption even under concurrent requests.
        var consumedRows = await sysDb.CompanyInvitations
            .IgnoreQueryFilters()
            .Where(i => i.Id == invitation.Id
                     && i.ConsumedAtUtc == null
                     && i.ExpiresAtUtc > now
                     && i.InvitedEmail == normalizedEmail)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(i => i.ConsumedAtUtc, now),
                cancellationToken);

        if (consumedRows != 1)
        {
            await transaction.RollbackAsync(cancellationToken);
            throw new ConflictException("This invitation has already been used or has expired.");
        }

        sysDb.Users.Add(user);

        try
        {
            await sysDb.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (OnboardingValidationHelper.IsUniqueConstraintViolation(ex))
        {
            await transaction.RollbackAsync(cancellationToken);
            throw new ConflictException("An account with this email already exists.", ex);
        }

        await sysDb.CompanyInvitations
            .IgnoreQueryFilters()
            .Where(i => i.Id == invitation.Id)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(i => i.ConsumedByUserId, newUserId),
                cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        var token = _jwtTokenService.CreateAccessToken(user);

        _logger.LogInformation(
            "User {UserId} registered for company {CompanyId} with permission {Permission} via invitation {InvitationId}.",
            user.Id,
            user.CompanyId,
            canonicalPermission,
            invitation.Id);

        return new AuthResponse(
            OnboardingValidationHelper.MapUser(user, invitation.Company.Name, permissions),
            token.AccessToken,
            token.TokenType,
            token.ExpiresAtUtc);
    }

    public async Task<AuthResponse> LoginAsync(
        LoginRequest request,
        CancellationToken cancellationToken)
    {
        var normalizedEmail = OnboardingValidationHelper.NormalizeEmail(request.Email);
        OnboardingValidationHelper.ValidatePassword(request.Password, enforceMinimumLength: false);

        await using var sysDb = _systemDbFactory.CreateDbContext();

        // Narrowly scoped login lookup across tenants by normalized unique email.
        var user = await sysDb.Users
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Include(u => u.Company)
            .FirstOrDefaultAsync(u => u.Email == normalizedEmail, cancellationToken);

        if (user is null || string.IsNullOrEmpty(user.PasswordHash))
        {
            _ = _passwordHasher.VerifyHashedPassword(DummyUser, DummyPasswordHash, request.Password);
            throw new UnauthorizedAccessException("Invalid email or password.");
        }

        var verificationResult = _passwordHasher.VerifyHashedPassword(user, user.PasswordHash, request.Password);
        if (verificationResult == PasswordVerificationResult.Failed)
        {
            throw new UnauthorizedAccessException("Invalid email or password.");
        }

        if (!user.IsActive || user.Company is null || !user.Company.IsActive)
        {
            throw new UnauthorizedAccessException("Account or company is inactive.");
        }

        var permissions = AppPermissions.Parse(user.Permissions);
        var token = _jwtTokenService.CreateAccessToken(user);

        _logger.LogInformation(
            "User {UserId} authenticated for company {CompanyId}.",
            user.Id,
            user.CompanyId);

        return new AuthResponse(
            OnboardingValidationHelper.MapUser(user, user.Company.Name, permissions),
            token.AccessToken,
            token.TokenType,
            token.ExpiresAtUtc);
    }

    public async Task<CurrentUserResponse> GetCurrentUserAsync(
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        var userId = _tenantContext.UserId;
        var companyId = _tenantContext.CompanyId;

        var userRow = await _tenantDb.Users
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new
            {
                u.Id,
                u.CompanyId,
                CompanyName = u.Company!.Name,
                u.Email,
                u.DisplayName,
                u.Role,
                u.IsActive
            })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException($"User '{userId}' was not found in company '{companyId}'.");

        var authType = principal.Identity?.AuthenticationType ?? "Unknown";

        return new CurrentUserResponse(
            userRow.Id,
            userRow.CompanyId,
            userRow.CompanyName,
            userRow.Email,
            userRow.DisplayName,
            userRow.Role,
            _tenantContext.Permissions.ToArray(),
            userRow.IsActive,
            authType);
    }
}
