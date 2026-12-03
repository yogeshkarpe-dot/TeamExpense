using Microsoft.EntityFrameworkCore;
using TeamExpense.Api.Auth;
using TeamExpense.Api.Domain;
using TeamExpense.Api.Exceptions;

namespace TeamExpense.Api.Data;

public interface ITenantConnectionResolver
{
    Task<ResolvedTenantDatabase> ResolveForCurrentTenantAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Scoped resolver that verifies the authenticated user's company membership and Active tenant
/// status in MasterDbContext, then resolves a validated SQLite connection string without ever
/// creating missing tenant databases during request handling.
/// </summary>
public sealed class TenantConnectionResolver : ITenantConnectionResolver
{
    private readonly ITenantContext _tenantContext;
    private readonly IDbContextFactory<MasterDbContext> _masterDbFactory;
    private readonly TenantPathResolver _pathResolver;

    private ResolvedTenantDatabase? _cachedForRequest;

    public TenantConnectionResolver(
        ITenantContext tenantContext,
        IDbContextFactory<MasterDbContext> masterDbFactory,
        TenantPathResolver pathResolver)
    {
        _tenantContext = tenantContext;
        _masterDbFactory = masterDbFactory;
        _pathResolver = pathResolver;
    }

    public async Task<ResolvedTenantDatabase> ResolveForCurrentTenantAsync(CancellationToken cancellationToken = default)
    {
        var companyId = _tenantContext.CompanyId;
        var userId = _tenantContext.UserId;

        if (_cachedForRequest is not null && _cachedForRequest.CompanyId == companyId)
        {
            if (!File.Exists(_cachedForRequest.FullPath))
            {
                throw new ServiceUnavailableException("Tenant database is missing or unavailable.");
            }

            return _cachedForRequest;
        }

        await using var masterDb = await _masterDbFactory.CreateDbContextAsync(cancellationToken);

        var membership = await masterDb.Users
            .AsNoTracking()
            .Where(u => u.Id == userId && u.CompanyId == companyId)
            .Select(u => new
            {
                UserActive = u.IsActive,
                CompanyActive = u.Company != null && u.Company.IsActive,
                ProvisioningStatus = u.Company != null
                    ? u.Company.ProvisioningStatus
                    : TenantProvisioningStatus.Failed,
                DatabaseName = u.Company != null
                    ? u.Company.DatabaseName
                    : string.Empty
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (membership is null || !membership.UserActive || !membership.CompanyActive)
        {
            throw new UnauthorizedAccessException("Authenticated user or tenant is invalid or inactive.");
        }

        if (membership.ProvisioningStatus != TenantProvisioningStatus.Active)
        {
            throw new ForbiddenException(
                $"Tenant '{companyId}' is not active (status: '{membership.ProvisioningStatus}').");
        }

        var resolved = _pathResolver.ResolveExistingDatabase(companyId, membership.DatabaseName);
        _cachedForRequest = resolved;
        return resolved;
    }
}

