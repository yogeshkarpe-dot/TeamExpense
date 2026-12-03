using Microsoft.EntityFrameworkCore;
using TeamExpense.Api.Auth;
using TeamExpense.Api.Domain;
using TeamExpense.Api.Exceptions;

namespace TeamExpense.Api.Data;

/// <summary>
/// Application DbContext enforcing multi-tenant isolation via global query filters and write-time ownership checks.
/// System/background callers must obtain an instance through ISystemDbContextFactory instead of request DI.
/// </summary>
public sealed class AppDbContext : DbContext
{
    private readonly ITenantContext? _tenantContext;
    private readonly bool _isSystemContext;

    public AppDbContext(DbContextOptions<AppDbContext> options, ITenantContext tenantContext)
        : base(options)
    {
        _tenantContext = tenantContext ?? throw new ArgumentNullException(nameof(tenantContext));
        _isSystemContext = false;
    }

    private AppDbContext(DbContextOptions<AppDbContext> options)
        : base(options)
    {
        _isSystemContext = true;
    }

    internal static AppDbContext CreateSystemContext(DbContextOptions<AppDbContext> options) =>
        new(options);

    // Fails closed if evaluated during a normal request without an authenticated tenant.
    // Privileged system queries must explicitly call IgnoreQueryFilters() with justification.
    private Guid CurrentCompanyId => _isSystemContext
        ? throw new InvalidOperationException("Privileged system queries must explicitly call IgnoreQueryFilters().")
        : _tenantContext!.CompanyId;

    public DbSet<Company> Companies => Set<Company>();
    public DbSet<User> Users => Set<User>();
    public DbSet<CompanyInvitation> CompanyInvitations => Set<CompanyInvitation>();
    public DbSet<Expense> Expenses => Set<Expense>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
    public DbSet<PaymentWebhookEvent> PaymentWebhookEvents => Set<PaymentWebhookEvent>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);

        modelBuilder.Entity<Company>().HasQueryFilter(c => c.Id == CurrentCompanyId);
        modelBuilder.Entity<User>().HasQueryFilter(u => u.CompanyId == CurrentCompanyId);
        modelBuilder.Entity<CompanyInvitation>().HasQueryFilter(i => i.CompanyId == CurrentCompanyId);
        modelBuilder.Entity<Expense>().HasQueryFilter(e => e.CompanyId == CurrentCompanyId);
        modelBuilder.Entity<OutboxMessage>().HasQueryFilter(m => m.CompanyId == CurrentCompanyId);
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        ValidateTenantOwnership();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(
        bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default)
    {
        ValidateTenantOwnership();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void ValidateTenantOwnership()
    {
        if (_isSystemContext)
        {
            return;
        }

        if (_tenantContext is null || !_tenantContext.IsAuthenticated)
        {
            throw new UnauthorizedAccessException("Authenticated tenant context is required for database writes.");
        }

        var tenantCompanyId = _tenantContext.CompanyId;

        var hasCompanyMutation = ChangeTracker.Entries<Company>()
            .Any(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted);

        if (hasCompanyMutation)
        {
            throw new ForbiddenException("Tenants cannot create, modify, or delete company records.");
        }

        foreach (var entry in ChangeTracker.Entries<ITenantEntity>())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
            {
                continue;
            }

            if (entry.Entity.CompanyId != tenantCompanyId)
            {
                throw new ForbiddenException("Cross-tenant database write rejected.");
            }

            if (entry.State == EntityState.Modified)
            {
                var originalCompanyId = entry.OriginalValues.GetValue<Guid>(nameof(ITenantEntity.CompanyId));
                if (originalCompanyId != tenantCompanyId)
                {
                    throw new ForbiddenException("Modifying tenant ownership of an existing record is forbidden.");
                }
            }
        }
    }
}

