using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using NotificationPlatform.Domain.Notifications;
using NotificationPlatform.Domain.Notifications.ValueObjects;

namespace NotificationPlatform.Infrastructure.Persistence.Configurations;

internal sealed class NotificationConfiguration : IEntityTypeConfiguration<Notification>
{
    /// <summary>Shadow property mapped to PostgreSQL's xmin system column (optimistic concurrency).</summary>
    public const string RowVersion = "Version";

    public void Configure(EntityTypeBuilder<Notification> builder)
    {
        builder.ToTable("notifications", t =>
        {
            t.HasCheckConstraint("ck_notifications_request_hash", "octet_length(request_hash) = 32");
            t.HasCheckConstraint("ck_notifications_channel", "channel IN ('Email')");
            t.HasCheckConstraint("ck_notifications_status", "status IN ('Pending','Retrying','Delivered','Failed')");
            t.HasCheckConstraint("ck_notifications_attempts", "attempt_count >= 0");
            t.HasCheckConstraint("ck_notifications_delivered_at", "(status = 'Delivered') = (delivered_at IS NOT NULL)");
            t.HasCheckConstraint("ck_notifications_failed_at", "(status = 'Failed') = (failed_at IS NOT NULL)");
        });

        builder.HasKey(n => n.Id).HasName("pk_notifications");
        builder.Property(n => n.Id).ValueGeneratedNever(); // UUIDv7 from the domain

        builder.Property(n => n.TenantId)
            .HasConversion(v => v.Value, v => TenantId.Create(v))
            .HasMaxLength(TenantId.MaxLength);

        builder.Property(n => n.IdempotencyKey)
            .HasConversion(v => v.Value, v => IdempotencyKey.Create(v))
            .HasMaxLength(IdempotencyKey.MaxLength);

        builder.Property(n => n.RequestFingerprint)
            .HasColumnName("request_hash")
            .HasConversion(v => v.ToArray(), v => FingerprintFromBytes(v));

        builder.Property(n => n.Channel).HasConversion<string>().HasMaxLength(20);
        builder.Property(n => n.Status).HasConversion<string>().HasMaxLength(20);

        builder.Property(n => n.Recipient)
            .HasConversion(v => v.Value, v => EmailAddress.Create(v))
            .HasMaxLength(EmailAddress.MaxLength);

        builder.ComplexProperty(n => n.Content, content =>
        {
            content.Property(c => c.Subject).HasColumnName("subject").HasMaxLength(EmailContent.MaxSubjectLength);
            content.Property(c => c.Body).HasColumnName("body"); // text
        });

        builder.Property(n => n.AttemptCount).HasDefaultValue(0);
        builder.Property(n => n.LastError).HasMaxLength(Notification.MaxLastErrorLength);

        // xmin is a system column: it exists on every row and is never created by the migration.
        builder.Property<uint>(RowVersion).HasColumnName("xmin").IsRowVersion();

        builder.HasIndex(n => new { n.TenantId, n.IdempotencyKey })
            .IsUnique()
            .HasDatabaseName("uq_notifications_tenant_idempotency_key");

        builder.HasMany(n => n.Attempts)
            .WithOne()
            .HasForeignKey(a => a.NotificationId)
            .HasConstraintName("fk_delivery_attempts_notifications")
            .OnDelete(DeleteBehavior.Cascade);

        builder.Navigation(n => n.Attempts)
            .HasField("_attempts")
            .UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.Ignore(n => n.IsTerminal);
        builder.Ignore(n => n.CanReopen);
    }

    // Expression trees can't contain ReadOnlySpan conversions, hence the helper.
    private static RequestFingerprint FingerprintFromBytes(byte[] bytes) => RequestFingerprint.FromBytes(bytes);
}
