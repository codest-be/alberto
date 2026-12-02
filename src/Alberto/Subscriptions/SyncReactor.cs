using System.Diagnostics.CodeAnalysis;
namespace Alberto.Subscriptions;

/// <summary>
/// A reactor that runs synchronously during event append.
/// Delegates event handling to a function, similar to <see cref="FunctionalReactor{TEvent}"/>
/// but implements <see cref="IPostAppendHandler"/> instead of <see cref="IEventProcessor"/>.
/// </summary>
internal sealed class SyncReactor<[DynamicallyAccessedMembers(EventUnion.Members)] TEvent>(
    Func<TEvent, ReactorContext, CancellationToken, Task> handler,
    EventSerializer? serializer = null) : IPostAppendHandler
    where TEvent : IEvent
{
    public IReadOnlySet<string> HandledEventTypes { get; } = new HashSet<string>(EventUnion.TypeIds(typeof(TEvent)), StringComparer.Ordinal);

    public async Task ProcessAsync(IReadOnlyList<IEventEnvelope> events, CancellationToken cancellationToken)
    {
        foreach (var @event in events)
        {
            if (!HandledEventTypes.Contains(@event.EventType.Id))
                continue;

            var payload = EventEnvelopeExtensions.DeserializeEvent<TEvent>(@event, serializer);
            await handler(payload, ReactorContext.FromEnvelope(@event), cancellationToken);
        }
    }
}
