using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TeamExpense.Api.Domain;

namespace TeamExpense.Api.Data.Configurations;

public sealed class PaymentWebhookEventConfiguration : IEntityTypeConfiguration<PaymentWebhookEvent>
{
    public void Configure(EntityTypeBuilder<PaymentWebhookEvent> builder)
    {
        builder.ToTable("PaymentWebhookEvents");
        builder.HasKey(w => w.Id);

        builder.Property(w => w.EventId)
            .IsRequired()
            .HasMaxLength(128);

        builder.Property(w => w.ProcessedAtUtc)
            .IsRequired();

        builder.HasIndex(w => w.EventId)
            .IsUnique();
    }
}
