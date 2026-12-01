using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TeamExpense.Api.Domain;

namespace TeamExpense.Api.Data.Configurations;

public sealed class OutboxMessageConfiguration : IEntityTypeConfiguration<OutboxMessage>
{
    public void Configure(EntityTypeBuilder<OutboxMessage> builder)
    {
        builder.ToTable("OutboxMessages");
        builder.HasKey(m => m.Id);

        builder.Property(m => m.CompanyId)
            .IsRequired();

        builder.Property(m => m.ExpenseId)
            .IsRequired();

        builder.Property(m => m.EventType)
            .IsRequired()
            .HasMaxLength(100);

        builder.Property(m => m.PayloadJson)
            .IsRequired();

        builder.Property(m => m.CreatedAtUtc)
            .IsRequired();

        builder.Property(m => m.LastError)
            .HasMaxLength(1000);

        builder.HasOne(m => m.Company)
            .WithMany()
            .HasForeignKey(m => m.CompanyId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(m => m.Expense)
            .WithMany()
            .HasForeignKey(m => m.ExpenseId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(m => new { m.ProcessedAtUtc, m.NextAttemptAtUtc, m.CreatedAtUtc });
    }
}

