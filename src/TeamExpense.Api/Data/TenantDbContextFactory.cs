using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace TeamExpense.Api.Data;

public interface ITenantDbContextFactory
{
    Task<TenantDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default);
}

public interface ISystemTenantDbContextFactory
{
    TenantDbContext CreateExistingDbContext(Guid companyId, string databaseName);
    TenantDbContext CreateProvisioningDbContext(Guid companyId, string databaseName);
}

/// <summary>
/// Request-scoped factory creating TenantDbContext instances strictly for the authenticated user's
/// verified tenant database.
/// </summary>
public sealed class TenantDbContextFactory : ITenantDbContextFactory
{
    private readonly ITenantConnectionResolver _connectionResolver;
    private readonly IEnumerable<IInterceptor> _interceptors;

    public TenantDbContextFactory(
        ITenantConnectionResolver connectionResolver,
        IEnumerable<IInterceptor> interceptors)
    {
        _connectionResolver = connectionResolver;
        _interceptors = interceptors;
    }

    public async Task<TenantDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
    {
        var resolved = await _connectionResolver.ResolveForCurrentTenantAsync(cancellationToken);
        return CreateContextFromResolved(resolved, _interceptors);
    }

    internal static TenantDbContext CreateContextFromResolved(
        ResolvedTenantDatabase resolved,
        IEnumerable<IInterceptor> interceptors)
    {
        var optionsBuilder = new DbContextOptionsBuilder<TenantDbContext>();
        optionsBuilder.UseSqlite(resolved.ConnectionString);
        optionsBuilder.AddInterceptors(interceptors);

        return new TenantDbContext(optionsBuilder.Options, resolved.CompanyId);
    }
}

/// <summary>
/// Trusted background/system factory creating TenantDbContext instances without requiring
/// HttpContext or an authenticated HTTP user.
/// </summary>
public sealed class SystemTenantDbContextFactory : ISystemTenantDbContextFactory
{
    private readonly TenantPathResolver _pathResolver;
    private readonly IEnumerable<IInterceptor> _interceptors;

    public SystemTenantDbContextFactory(
        TenantPathResolver pathResolver,
        IEnumerable<IInterceptor> interceptors)
    {
        _pathResolver = pathResolver;
        _interceptors = interceptors;
    }

    public TenantDbContext CreateExistingDbContext(Guid companyId, string databaseName)
    {
        var resolved = _pathResolver.ResolveExistingDatabase(companyId, databaseName);
        return TenantDbContextFactory.CreateContextFromResolved(resolved, _interceptors);
    }

    public TenantDbContext CreateProvisioningDbContext(Guid companyId, string databaseName)
    {
        var resolved = _pathResolver.ResolveProvisioningDatabase(companyId, databaseName);
        return TenantDbContextFactory.CreateContextFromResolved(resolved, _interceptors);
    }
}

