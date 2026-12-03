using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TeamExpense.Api.Domain;

namespace TeamExpense.Api.Data.Configurations;

public sealed class CompanyInvitationConfiguration : IEntityTypeConfiguration<CompanyInvitation>
{
    public void Configure(EntityTypeBuilder<CompanyInvitation> builder)
    {
        builder.ToTable("CompanyInvitations");
        builder.HasKey(i => i.Id);

        builder.Property(i => i.CompanyId)
            .IsRequired();

        builder.Property(i => i.CreatedByUserId)
            .IsRequired();

        builder.Property(i => i.InvitedEmail)
            .IsRequired()
            .HasMaxLength(200);

        builder.Property(i => i.Permission)
            .IsRequired()
            .HasMaxLength(50);

        builder.Property(i => i.CodeHash)
            .IsRequired()
            .HasMaxLength(64);

        builder.Property(i => i.CreatedAtUtc)
            .IsRequired();

        builder.Property(i => i.ExpiresAtUtc)
            .IsRequired();

        builder.HasOne(i => i.Company)
            .WithMany(c => c.Invitations)
            .HasForeignKey(i => i.CompanyId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(i => i.CreatedByUser)
            .WithMany()
            .HasForeignKey(i => i.CreatedByUserId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(i => i.ConsumedByUser)
            .WithMany()
            .HasForeignKey(i => i.ConsumedByUserId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(i => i.CodeHash)
            .IsUnique();

        builder.HasIndex(i => new { i.CompanyId, i.InvitedEmail, i.ExpiresAtUtc });
    }
}

