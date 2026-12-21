using System.ComponentModel.DataAnnotations;
using MailKit.Security;

namespace NotificationPlatform.Infrastructure.Email;

public sealed class SmtpOptions
{
    public const string SectionName = "Smtp";

    [Required]
    public string Host { get; set; } = "localhost";

    [Range(1, 65535)]
    public int Port { get; set; } = 1025;

    /// <summary>None for Mailpit; StartTls / SslOnConnect for real providers.</summary>
    public SecureSocketOptions SecureSocketOptions { get; set; } = SecureSocketOptions.None;

    public string? Username { get; set; }

    public string? Password { get; set; }

    [Required]
    public string FromAddress { get; set; } = "no-reply@notification-platform.local";

    public string FromName { get; set; } = "Notification Platform";

    /// <summary>Right-hand side of the generated Message-ID (<c>&lt;id@domain&gt;</c>).</summary>
    [Required]
    public string MessageIdDomain { get; set; } = "notification-platform.local";

    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);
}
