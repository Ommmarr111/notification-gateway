namespace NotificationPlatform.Domain.Notifications.ValueObjects;

/// <summary>
/// SHA-256 of the canonical ingestion request. Lets us distinguish an idempotent replay
/// (same key, same request) from key misuse (same key, different request → 422).
/// The hash is computed in the Application layer; the Domain only guarantees its shape.
/// </summary>
/// <remarks>
/// A class rather than a record on purpose: a record over <c>byte[]</c> would compare by
/// array reference, which is exactly the bug we must not have here.
/// </remarks>
public sealed class RequestFingerprint : IEquatable<RequestFingerprint>
{
    public const int Length = 32;

    private readonly byte[] _bytes;

    private RequestFingerprint(byte[] bytes) => _bytes = bytes;

    public static RequestFingerprint FromBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != Length)
        {
            // Programming error, not user input: the Application layer always produces SHA-256.
            throw new ArgumentException($"Fingerprint must be exactly {Length} bytes.", nameof(bytes));
        }

        return new RequestFingerprint(bytes.ToArray()); // defensive copy
    }

    /// <summary>Returns a copy; the internal buffer never escapes.</summary>
    public byte[] ToArray() => (byte[])_bytes.Clone();

    public bool Equals(RequestFingerprint? other) =>
        other is not null && _bytes.AsSpan().SequenceEqual(other._bytes);

    public override bool Equals(object? obj) => Equals(obj as RequestFingerprint);

    public override int GetHashCode() => BitConverter.ToInt32(_bytes, 0);

    public override string ToString() => Convert.ToHexStringLower(_bytes);
}
