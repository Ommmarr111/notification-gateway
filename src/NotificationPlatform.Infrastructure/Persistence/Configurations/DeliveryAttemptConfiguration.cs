using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using NotificationPlatform.Domain.Notifications;
using NotificationPlatform.Domain.Notifications.ValueObjects;

namespace NotificationPlatform.Infrastructure.Persistence.Configurations;

internal sealed class DeliveryAttemptConfiguration : IEntityTypeConfiguration<DeliveryAttempt>
{
    public void Configure(EntityTypeBuilder<DeliveryAttempt> builder)
    {
        builder.ToTable("delivery_attempts", t =>
        {
            t.HasCheckConstraint(
                "ck_delivery_attempts_outcome", "outcome IN ('Succeeded','TransientFailure','PermanentFailure')");
            t.HasCheckConstraint("ck_delivery_attempts_number", "attempt_number >= 1");
            t.HasCheckConstraint("ck_delivery_attempts_timing", "completed_at >= started_at");
            t.HasCheckConstraint("ck_delivery_attempts_error", "(outcome = 'Succeeded') = (error_code IS NULL)");
        });

        builder.HasKey(a => a.Id).HasName("pk_delivery_attempts");

        // CRITICAL: without this, EF treats a new attempt discovered through the navigation
        // (Guid key already set) as an EXISTING row and issues an UPDATE instead of an INSERT.
        builder.Property(a => a.Id).ValueGeneratedNever();

        builder.Property(a => a.Provider).HasMaxLength(AttemptExecution.MaxProviderLength);
        builder.Property(a => a.Outcome).HasConversion<string>().HasMaxLength(20);
        builder.Property(a => a.ErrorCode).HasMaxLength(DeliveryError.MaxCodeLength);
        builder.Property(a => a.ErrorMessage).HasMaxLength(DeliveryError.MaxMessageLength);

        // Also serves as the FK index (notification_id is the leading column).
        builder.HasIndex(a => new { a.NotificationId, a.AttemptNumber })
            .IsUnique()
            .HasDatabaseName("uq_delivery_attempts_notification_attempt");
    }
}
