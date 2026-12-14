namespace NotificationPlatform.Domain.Common;

/// <summary>
/// A business rule was violated. <see cref="Code"/> is a stable, machine-readable identifier
/// (the API maps it to a ProblemDetails <c>type</c>); the message is for humans.
/// </summary>
/// <remarks>
/// Programming errors (null arguments, impossible states) use the standard
/// <see cref="ArgumentException"/> family instead, so they surface as 500s, not 400s.
/// </remarks>
public sealed class DomainException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
