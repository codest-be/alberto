using System.Diagnostics.CodeAnalysis;
namespace Alberto.Messaging;

/// <summary>
/// Delegate that maps a persisted event envelope to an outgoing external message.
/// Receives an event-scoped <see cref="IServiceProvider"/> for optional dependency resolution.
/// Return <c>null</c> to suppress publishing for this event.
/// </summary>
public delegate ValueTask<ExternalMessage?> EventToMessageMapper(
    IEventEnvelope envelope, IServiceProvider serviceProvider, CancellationToken cancellationToken);

/// <summary>
/// Registry that maps event types to their corresponding external message shapes.
/// </summary>
public interface IMessageMappingRegistry
{
    /// <summary>Registers a mapper for the given event type string identifier.</summary>
    void Map(string eventType, EventToMessageMapper mapper);

    /// <summary>Registers a mapper using the event type derived from <typeparamref name="TEvent"/>'s <see cref="EventTypeAttribute"/>.</summary>
    void Map<[DynamicallyAccessedMembers(EventUnion.Members)] TEvent>(EventToMessageMapper mapper) where TEvent : IEvent;

    /// <summary>Attempts to map an event envelope to an external message. Returns <c>null</c> if no mapping is registered.</summary>
    ValueTask<ExternalMessage?> TryMapAsync(IEventEnvelope envelope, IServiceProvider serviceProvider, CancellationToken cancellationToken);

    /// <summary>The set of event type identifiers that have registered mappers.</summary>
    IReadOnlySet<string> MappedEventTypes { get; }

    /// <summary>
    /// The DI service key of the Alberto module this registry belongs to.
    /// Supplied at construction time by <c>WithOutbox</c> during module registration.
    /// Used by the convenience <c>Map</c> extension methods to resolve the module's
    /// keyed <see cref="EventSerializer"/> so that the upcaster chain runs before
    /// event deserialization.
    /// </summary>
    string? ModuleKey { get; }
}
