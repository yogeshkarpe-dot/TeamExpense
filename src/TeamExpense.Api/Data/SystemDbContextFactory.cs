using Microsoft.EntityFrameworkCore;

namespace TeamExpense.Api.Data;

/// <summary>
/// Provides privileged, non-tenant-filtered AppDbContext instances strictly for system startup,
/// background outbox processing, and verified webhook handling.
/// </summary>
public interface ISystemDbContextFactory
{
    AppDbContext CreateDbContext();
}

public sealed class SystemDbContextFactory : ISystemDbContextFactory
{
    private readonly DbContextOptions<AppDbContext> _options;

    public SystemDbContextFactory(DbContextOptions<AppDbContext> options)
    {
        _options = options;
    }

    public AppDbContext CreateDbContext() => AppDbContext.CreateSystemContext(_options);
}

