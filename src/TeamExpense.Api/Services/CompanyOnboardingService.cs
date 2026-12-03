using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TeamExpense.Api.Auth;
using TeamExpense.Api.Data;
using TeamExpense.Api.Domain;
using TeamExpense.Api.Dtos;
using TeamExpense.Api.Exceptions;

namespace TeamExpense.Api.Services;

public interface ICompanyOnboardingService
{
    Task<RegisterCompanyResponse> RegisterCompanyAsync(
        RegisterCompanyRequest request,
        CancellationToken cancellationToken);

    Task<CompanyResponse> GetCurrentCompanyAsync(CancellationToken cancellationToken);

    Task<CreateInvitationResponse> CreateInvitationAsync(
        CreateInvitationRequest request,
        CancellationToken cancellationToken);
}

public sealed class CompanyOnboardingService : ICompanyOnboardingService
{
    public static readonly TimeSpan InvitationLifetime = TimeSpan.FromHours(24);

    private readonly AppDbContext _tenantDb;
    private readonly ISystemDbContextFactory _systemDbFactory;
    private readonly ITenantContext _tenantContext;
    private readonly IPasswordHasher<User> _passwordHasher;
    private readonly IJwtTokenService _jwtTokenService;
    private readonly ILogger<CompanyOnboardingService> _logger;

    public CompanyOnboardingService(
        AppDbContext tenantDb,
        ISystemDbContextFactory systemDbFactory,
        ITenantContext tenantContext,
        IPasswordHasher<User> passwordHasher,
        IJwtTokenService jwtTokenService,
        ILogger<CompanyOnboardingService> logger)
    {
        _tenantDb = tenantDb;
        _systemDbFactory = systemDbFactory;
        _tenantContext = tenantContext;
        _passwordHasher = passwordHasher;
        _jwtTokenService = jwtTokenService;
        _logger = logger;
    }

    public async Task<RegisterCompanyResponse> RegisterCompanyAsync(
        RegisterCompanyRequest request,
        CancellationToken cancellationToken)
    {
        var companyName = OnboardingValidationHelper.NormalizeRequiredText(request.CompanyName, nameof(request.CompanyName), 200);
        var adminName = OnboardingValidationHelper.NormalizeRequiredText(request.AdminName, nameof(request.AdminName), 120);
        var normalizedEmail = OnboardingValidationHelper.NormalizeEmail(request.Email);
        OnboardingValidationHelper.ValidatePassword(request.Password, enforceMinimumLength: true);

        await using var sysDb = _systemDbFactory.CreateDbContext();

        // Narrowly scoped uniqueness check across tenants for global email login.
        var emailExists = await sysDb.Users
            .IgnoreQueryFilters()
            .AsNoTracking()
            .AnyAsync(u => u.Email == normalizedEmail, cancellationToken);

        if (emailExists)
        {
            throw new ConflictException("An account with this email already exists.");
        }

        var now = DateTime.UtcNow;
        var companyId = Guid.NewGuid();
        var adminPermissions = new[] { AppPermissions.CompanyAdmin, AppPermissions.Approver };

        var company = new Company
        {
            Id = companyId,
            Slug = OnboardingValidationHelper.BuildUniqueSlug(companyName, companyId),
            Name = companyName,
            IsActive = true,
            CreatedAtUtc = now
        };

        var adminUser = new User
        {
            Id = Guid.NewGuid(),
            CompanyId = companyId,
            Email = normalizedEmail,
            DisplayName = adminName,
            Role = AppPermissions.CompanyAdmin,
            Permissions = AppPermissions.Serialize(adminPermissions),
            IsActive = true,
            CreatedAtUtc = now
        };
        adminUser.PasswordHash = _passwordHasher.HashPassword(adminUser, request.Password);

        sysDb.Companies.Add(company);
        sysDb.Users.Add(adminUser);

        try
        {
            // Single SaveChangesAsync commits Company and initial Admin atomically in SQLite.
            await sysDb.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (OnboardingValidationHelper.IsUniqueConstraintViolation(ex))
        {
            throw new ConflictException("An account with this email already exists.", ex);
        }

        var token = _jwtTokenService.CreateAccessToken(adminUser);

        _logger.LogInformation(
            "Registered new company {CompanyId} ('{CompanySlug}') with initial administrator {AdminUserId}.",
            company.Id,
            company.Slug,
            adminUser.Id);

        return new RegisterCompanyResponse(
            OnboardingValidationHelper.MapCompany(company),
            OnboardingValidationHelper.MapUser(adminUser, company.Name, adminPermissions),
            token.AccessToken,
            token.TokenType,
            token.ExpiresAtUtc);
    }

    public async Task<CompanyResponse> GetCurrentCompanyAsync(CancellationToken cancellationToken)
    {
        var companyId = _tenantContext.CompanyId;

        var company = await _tenantDb.Companies
            .AsNoTracking()
            .Where(c => c.Id == companyId)
            .Select(c => new CompanyResponse(c.Id, c.Slug, c.Name, c.IsActive, c.CreatedAtUtc))
            .FirstOrDefaultAsync(cancellationToken);

        return company ?? throw new NotFoundException($"Company '{companyId}' was not found.");
    }

    public async Task<CreateInvitationResponse> CreateInvitationAsync(
        CreateInvitationRequest request,
        CancellationToken cancellationToken)
    {
        var companyId = _tenantContext.CompanyId;
        var createdByUserId = _tenantContext.UserId;
        var invitedEmail = OnboardingValidationHelper.NormalizeEmail(request.Email);

        if (!AppPermissions.TryNormalizeInvitationPermission(request.Permission, out var canonicalPermission))
        {
            throw new ValidationException("Invitation permission must be 'Employee' or 'Approver'.");
        }

        await using (var sysDb = _systemDbFactory.CreateDbContext())
        {
            // Narrowly scoped check because login emails are globally unique across tenants.
            var emailAlreadyRegistered = await sysDb.Users
                .IgnoreQueryFilters()
                .AsNoTracking()
                .AnyAsync(u => u.Email == invitedEmail, cancellationToken);

            if (emailAlreadyRegistered)
            {
                throw new ConflictException("A user with this email already exists.");
            }
        }

        var rawCode = OnboardingValidationHelper.GenerateInvitationCode();
        var codeHash = OnboardingValidationHelper.HashInvitationCode(rawCode);
        var now = DateTime.UtcNow;
        var expiresAtUtc = now.Add(InvitationLifetime);

        var invitation = new CompanyInvitation
        {
            Id = Guid.NewGuid(),
            CompanyId = companyId,
            CreatedByUserId = createdByUserId,
            InvitedEmail = invitedEmail,
            Permission = canonicalPermission,
            CodeHash = codeHash,
            CreatedAtUtc = now,
            ExpiresAtUtc = expiresAtUtc
        };

        // Persisted through tenant-scoped AppDbContext so ValidateTenantOwnership enforces CompanyId == CurrentCompanyId.
        _tenantDb.CompanyInvitations.Add(invitation);
        await _tenantDb.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Created invitation {InvitationId} for company {CompanyId} with permission {Permission} by admin {AdminUserId}.",
            invitation.Id,
            companyId,
            canonicalPermission,
            createdByUserId);

        return new CreateInvitationResponse(
            invitation.Id,
            invitation.CompanyId,
            invitation.InvitedEmail,
            invitation.Permission,
            rawCode,
            invitation.CreatedAtUtc,
            invitation.ExpiresAtUtc);
    }
}

