using Microsoft.EntityFrameworkCore;
using TeamExpense.Api.Data.Configurations;
using TeamExpense.Api.Domain;

namespace TeamExpense.Api.Data;

/// <summary>
/// Control-plane SQLite database context managing tenant catalog, identities, invitations,
/// and global payment webhook idempotency records.
/// </summary>
public sealed class MasterDbContext : DbContext
{
    public MasterDbContext(DbContextOptions<MasterDbContext> options)
        : base(options)
    {
    }

    public DbSet<Company> Companies => Set<Company>();
    public DbSet<User> Users => Set<User>();
    public DbSet<CompanyInvitation> CompanyInvitations => Set<CompanyInvitation>();
    public DbSet<PaymentWebhookEvent> PaymentWebhookEvents => Set<PaymentWebhookEvent>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplyConfiguration(new CompanyConfiguration());
        modelBuilder.ApplyConfiguration(new UserConfiguration());
        modelBuilder.ApplyConfiguration(new CompanyInvitationConfiguration());
        modelBuilder.ApplyConfiguration(new PaymentWebhookEventConfiguration());
    }
}

