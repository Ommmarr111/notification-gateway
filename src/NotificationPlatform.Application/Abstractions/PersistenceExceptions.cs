namespace NotificationPlatform.Application.Abstractions;

/// <summary>
/// Persistence-agnostic signal that a unique constraint was violated. Infrastructure translates
/// provider exceptions into this so use cases can handle races without referencing EF or Npgsql.
/// </summary>
public sealed class UniqueConstraintViolationException(string? constraintName, Exception innerException)
    : Exception($"Unique constraint '{constraintName}' was violated.", innerException)
{
    public string? ConstraintName { get; } = constraintName;
}

/// <summary>Someone else modified the aggregate between our read and our write.</summary>
public sealed class ConcurrencyConflictException(Exception innerException)
    : Exception("The entity was modified concurrently.", innerException);
