using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using NotificationPlatform.Domain.Notifications;
using NotificationPlatform.Domain.Notifications.ValueObjects;

namespace NotificationPlatform.Application.Notifications.Submit;

/// <summary>
/// SHA-256 over the CANONICAL request: the already-validated, normalized value objects,
/// not the raw JSON. Formatting differences (whitespace around the subject, property order,
/// extra JSON whitespace) therefore don't turn a genuine retry into a 422.
/// </summary>
public static class RequestFingerprinter
{
    // Bump when the canonical form changes, so old and new fingerprints can never collide.
    private const string Version = "v1";

    public static RequestFingerprint Compute(Channel channel, EmailAddress recipient, EmailContent content)
    {
        ArgumentNullException.ThrowIfNull(recipient);
        ArgumentNullException.ThrowIfNull(content);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(hash, Version);
        Append(hash, channel.ToString());
        Append(hash, recipient.Value);
        Append(hash, content.Subject);
        Append(hash, content.Body);

        return RequestFingerprint.FromBytes(hash.GetHashAndReset());
    }

    /// <summary>
    /// Length-prefixed fields: ("ab","c") and ("a","bc") must hash differently,
    /// which naive concatenation (even with a separator the user can type) does not guarantee.
    /// </summary>
    private static void Append(IncrementalHash hash, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> length = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
        hash.AppendData(length);
        hash.AppendData(bytes);
    }
}
