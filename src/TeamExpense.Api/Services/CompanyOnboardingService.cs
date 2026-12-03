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

    private readonly IDbContextFactory<MasterDbContext> _masterDbFactory;
    private readonly ITenantProvisioningService _provisioningService;
    private readonly ITenantContext _tenantContext;
    private readonly IPasswordHasher<User> _passwordHasher;
    private readonly IJwtTokenService _jwtTokenService;
    private readonly ILogger<CompanyOnboardingService> _logger;

    public CompanyOnboardingService(
        IDbContextFactory<MasterDbContext> masterDbFactory,
        ITenantProvisioningService provisioningService,
        ITenantContext tenantContext,
        IPasswordHasher<User> passwordHasher,
        IJwtTokenService jwtTokenService,
        ILogger<CompanyOnboardingService> logger)
    {
        _masterDbFactory = masterDbFactory;
        _provisioningService = provisioningService;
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

        await using var masterDb = await _masterDbFactory.CreateDbContextAsync(cancellationToken);

        var emailExists = await masterDb.Users
            .AsNoTracking()
            .AnyAsync(u => u.Email == normalizedEmail, cancellationToken);

        if (emailExists)
        {
            throw new ConflictException("An account with this email already exists.");
        }

        var now = DateTime.UtcNow;
        var companyId = Guid.NewGuid();
        var adminUserId = Guid.NewGuid();
        var databaseName = TenantPathResolver.GenerateTrustedDatabaseName(companyId);
        var adminPermissions = new[] { AppPermissions.CompanyAdmin, AppPermissions.Approver };

        var company = new Company
        {
            Id = companyId,
            Slug = OnboardingValidationHelper.BuildUniqueSlug(companyName, companyId),
            Name = companyName,
            DatabaseName = databaseName,
            ProvisioningStatus = TenantProvisioningStatus.Provisioning,
            IsActive = false,
            CreatedAtUtc = now
        };

        var adminUser = new User
        {
            Id = adminUserId,
            CompanyId = companyId,
            Email = normalizedEmail,
            DisplayName = adminName,
            Role = AppPermissions.CompanyAdmin,
            Permissions = AppPermissions.Serialize(adminPermissions),
            IsActive = false,
            CreatedAtUtc = now
        };
        adminUser.PasswordHash = _passwordHasher.HashPassword(adminUser, request.Password);

        masterDb.Companies.Add(company);
        masterDb.Users.Add(adminUser);

        try
        {
            // Step 3-4: Reserve company catalog entry (Provisioning) and initial admin in MasterDbContext.
            await masterDb.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (OnboardingValidationHelper.IsUniqueConstraintViolation(ex))
        {
            throw new ConflictException("An account with this email already exists.", ex);
        }

        try
        {
            // Step 5-8: Create physical SQLite tenant database, apply tenant migrations, configure WAL, and verify schema.
            await _provisioningService.ProvisionAndVerifyTenantDatabaseAsync(
                companyId,
                databaseName,
                cancellationToken);

            // Step 9-10: Activate company and admin ONLY after tenant schema verification succeeded.
            company.ProvisioningStatus = TenantProvisioningStatus.Active;
            company.IsActive = true;
            adminUser.IsActive = true;
            await masterDb.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            await _provisioningService.CompensateFailedProvisioningAsync(
                companyId,
                databaseName,
                adminUserId,
                CancellationToken.None);
            throw;
        }

        var token = _jwtTokenService.CreateAccessToken(adminUser);

        _logger.LogInformation(
            "Provisioned tenant company {CompanyId} ('{CompanySlug}', DB='{DatabaseName}') with administrator {AdminUserId}.",
            company.Id,
            company.Slug,
            company.DatabaseName,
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

        await using var masterDb = await _masterDbFactory.CreateDbContextAsync(cancellationToken);

        var company = await masterDb.Companies
            .AsNoTracking()
            .Where(c => c.Id == companyId && c.IsActive && c.ProvisioningStatus == TenantProvisioningStatus.Active)
            .Select(c => new CompanyResponse(c.Id, c.Slug, c.Name, c.IsActive, c.CreatedAtUtc))
            .FirstOrDefaultAsync(cancellationToken);

        return company ?? throw new NotFoundException($"Active company '{companyId}' was not found.");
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

        await using var masterDb = await _masterDbFactory.CreateDbContextAsync(cancellationToken);

        var callerActive = await masterDb.Users
            .AsNoTracking()
            .AnyAsync(u =>
                u.Id == createdByUserId &&
                u.CompanyId == companyId &&
                u.IsActive &&
                u.Company != null &&
                u.Company.IsActive &&
                u.Company.ProvisioningStatus == TenantProvisioningStatus.Active,
                cancellationToken);

        if (!callerActive)
        {
            throw new UnauthorizedAccessException("Authenticated user or company tenant is invalid or inactive.");
        }

        var emailAlreadyRegistered = await masterDb.Users
            .AsNoTracking()
            .AnyAsync(u => u.Email == invitedEmail, cancellationToken);

        if (emailAlreadyRegistered)
        {
            throw new ConflictException("A user with this email already exists.");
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

        masterDb.CompanyInvitations.Add(invitation);
        await masterDb.SaveChangesAsync(cancellationToken);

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
