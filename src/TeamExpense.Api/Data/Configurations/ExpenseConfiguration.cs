using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TeamExpense.Api.Domain;

namespace TeamExpense.Api.Data.Configurations;

public sealed class ExpenseConfiguration : IEntityTypeConfiguration<Expense>
{
    public void Configure(EntityTypeBuilder<Expense> builder)
    {
        builder.ToTable("Expenses");
        builder.HasKey(e => e.Id);

        builder.Property(e => e.CompanyId)
            .IsRequired();

        builder.Property(e => e.SubmittedByUserId)
            .IsRequired();

        builder.Property(e => e.AmountMinorUnits)
            .IsRequired();

        builder.Property(e => e.Currency)
            .IsRequired()
            .HasMaxLength(3);

        builder.Property(e => e.ExpenseDate)
            .IsRequired();

        builder.Property(e => e.Description)
            .IsRequired()
            .HasMaxLength(500);

        builder.Property(e => e.Category)
            .IsRequired()
            .HasMaxLength(100);

        builder.Property(e => e.Status)
            .IsRequired()
            .HasConversion<string>()
            .HasMaxLength(32)
            .IsConcurrencyToken();

        builder.Property(e => e.RejectionReason)
            .HasMaxLength(500);

        builder.Property(e => e.CreatedAtUtc)
            .IsRequired();

        builder.Property(e => e.UpdatedAtUtc)
            .IsRequired();

        builder.Property(e => e.ConcurrencyToken)
            .IsRequired()
            .IsConcurrencyToken();

        builder.HasOne(e => e.Company)
            .WithMany(c => c.Expenses)
            .HasForeignKey(e => e.CompanyId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.SubmittedByUser)
            .WithMany()
            .HasForeignKey(e => e.SubmittedByUserId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.ReviewedByUser)
            .WithMany()
            .HasForeignKey(e => e.ReviewedByUserId)
            .OnDelete(DeleteBehavior.Restrict);

        // Composite indexes for fast tenant-scoped filtering, sorting, and duplicate detection at 100k+ rows.
        builder.HasIndex(e => new { e.CompanyId, e.ExpenseDate, e.Id })
            .IsDescending(false, true, true);

        builder.HasIndex(e => new { e.CompanyId, e.Status, e.ExpenseDate, e.Id })
            .IsDescending(false, false, true, true);

        builder.HasIndex(e => new { e.CompanyId, e.SubmittedByUserId, e.AmountMinorUnits, e.ExpenseDate });
    }
}

