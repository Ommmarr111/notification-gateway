using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace NotificationPlatform.Infrastructure.Persistence.Configurations;

internal sealed class ProcessedMessageConfiguration : IEntityTypeConfiguration<ProcessedMessage>
{
    public void Configure(EntityTypeBuilder<ProcessedMessage> builder)
    {
        builder.ToTable("processed_messages");
        builder.HasKey(m => new { m.MessageId, m.Consumer }).HasName("pk_processed_messages");
        builder.Property(m => m.Consumer).HasMaxLength(ProcessedMessage.MaxConsumerLength);
    }
}
