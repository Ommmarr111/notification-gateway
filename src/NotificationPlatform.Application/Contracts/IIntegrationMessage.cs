namespace NotificationPlatform.Application.Contracts;

/// <summary>
/// Marker for messages that cross a process boundary. Implementations are WIRE CONTRACTS:
/// never rename or remove members; breaking changes get a new type with a new version suffix.
/// </summary>
public interface IIntegrationMessage;
