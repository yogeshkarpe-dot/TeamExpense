using Microsoft.EntityFrameworkCore;
using TeamExpense.Api.Data.Configurations;
using TeamExpense.Api.Domain;
using TeamExpense.Api.Exceptions;

namespace TeamExpense.Api.Data;

/// <summary>
/// Per-tenant SQLite database context holding isolated Expenses and OutboxMessages.
/// Maintains defense-in-depth CompanyId global query filters and write ownership verification.
/// </summary>
public sealed class TenantDbContext : DbContext
{
    public TenantDbContext(DbContextOptions<TenantDbContext> options, Guid tenantCompanyId)
        : base(options)
    {
        TenantCompanyId = tenantCompanyId;
    }

    public Guid TenantCompanyId { get; }

    public DbSet<Expense> Expenses => Set<Expense>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplyConfiguration(new ExpenseConfiguration());
        modelBuilder.ApplyConfiguration(new OutboxMessageConfiguration());

        modelBuilder.Entity<Expense>().HasQueryFilter(e => e.CompanyId == TenantCompanyId);
        modelBuilder.Entity<OutboxMessage>().HasQueryFilter(m => m.CompanyId == TenantCompanyId);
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
        if (TenantCompanyId == Guid.Empty)
        {
            throw new UnauthorizedAccessException("A valid tenant company identity is required for database writes.");
        }

        foreach (var entry in ChangeTracker.Entries<ITenantEntity>())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
            {
                continue;
            }

            if (entry.Entity.CompanyId != TenantCompanyId)
            {
                throw new ForbiddenException("Cross-tenant database write rejected.");
            }

            if (entry.State == EntityState.Modified)
            {
                var originalCompanyId = entry.OriginalValues.GetValue<Guid>(nameof(ITenantEntity.CompanyId));
                if (originalCompanyId != TenantCompanyId)
                {
                    throw new ForbiddenException("Modifying tenant ownership of an existing record is forbidden.");
                }
            }
        }
    }
}

