using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using NotificationPlatform.Infrastructure.Outbox;

namespace NotificationPlatform.Infrastructure.Persistence.Configurations;

internal sealed class OutboxMessageConfiguration : IEntityTypeConfiguration<OutboxMessage>
{
    public void Configure(EntityTypeBuilder<OutboxMessage> builder)
    {
        builder.ToTable("outbox_messages", t =>
            t.HasCheckConstraint("ck_outbox_publish_attempts", "publish_attempts >= 0"));

        builder.HasKey(m => m.Id).HasName("pk_outbox_messages");
        builder.Property(m => m.Id).ValueGeneratedNever();

        builder.Property(m => m.MessageType).HasMaxLength(200);
        builder.Property(m => m.Exchange).HasMaxLength(255);
        builder.Property(m => m.RoutingKey).HasMaxLength(255);
        builder.Property(m => m.Payload).HasColumnType("jsonb");
        builder.Property(m => m.Headers).HasColumnType("jsonb");
        builder.Property(m => m.PublishAttempts).HasDefaultValue(0);
        builder.Property(m => m.LastError).HasMaxLength(OutboxMessage.MaxLastErrorLength);

        // Partial index: only unpublished rows are indexed, so it stays tiny no matter how
        // large the table grows, and it exactly matches the dispatcher's ORDER BY.
        builder.HasIndex(m => new { m.AvailableAt, m.Id })
            .HasDatabaseName("ix_outbox_messages_pending")
            .HasFilter("processed_at IS NULL");
    }
}
