using System.Diagnostics.CodeAnalysis;
using System.Collections.Frozen;

namespace Alberto.Projections;

/// <summary>
/// Internal handler contract for a single event type within a projection.
/// Wraps typed user functions behind an untyped interface for dictionary dispatch.
/// </summary>
internal interface IProjectionEventHandler<TState>
{
    /// <summary>Derives the document ID from an already-parsed event (for testing).</summary>
    string? GetDocumentId(object parsedEvent);

    /// <summary>Applies an already-parsed event to the current state (for testing).</summary>
    ProjectionResult<TState> Apply(TState state, object parsedEvent, ProjectionContext ctx);

    /// <summary>
    /// Parses (deserializes) the event payload from the envelope exactly once.
    /// Callers that need both <see cref="GetDocumentId(object)"/> and
    /// <see cref="Apply(TState,object,ProjectionContext)"/> should call this first
    /// and pass the result to the object-overloads to avoid double deserialization.
    /// </summary>
    /// <param name="envelope">The event envelope to deserialize.</param>
    /// <param name="serializer">
    /// When non-null, routes through <see cref="EventSerializer.Deserialize"/> so the upcaster
    /// chain fires before the handler sees the event. When null, falls back to raw JSON
    /// deserialization (standalone / test usage without DI).
    /// </param>
    object ParseEvent(IEventEnvelope envelope, EventSerializer? serializer);
}

/// <summary>
/// Typed handler that deserializes the event from the envelope and delegates
/// to user-provided <c>id</c> and <c>apply</c> functions.
/// </summary>
internal sealed class ProjectionEventHandler<TState, [DynamicallyAccessedMembers(EventUnion.Members)] TEvent>(
    Func<TEvent, string?> getId,
    Func<TState, TEvent, ProjectionContext, ProjectionResult<TState>> apply)
    : IProjectionEventHandler<TState>
    where TEvent : IEvent
{
    public object ParseEvent(IEventEnvelope envelope, EventSerializer? serializer)
        => EventEnvelopeExtensions.DeserializeEvent<TEvent>(envelope, serializer);

    public string? GetDocumentId(object parsedEvent) => getId(EventUnion.As<TEvent>(parsedEvent));

    public ProjectionResult<TState> Apply(TState state, object parsedEvent, ProjectionContext ctx)
        => apply(state, EventUnion.As<TEvent>(parsedEvent), ctx);
}

/// <summary>
/// Compiled projection definition produced by <see cref="ProjectionDeclarationBuilder{TState}"/>.
/// All dispatch logic is stored as typed handlers — no reflection, no string-matching at runtime.
/// </summary>
/// <typeparam name="TState">The projection state type.</typeparam>
public sealed class ProjectionDeclaration<TState> where TState : new()
{
    internal ProjectionDeclaration(
        string processorId,
        string collectionName,
        IReadOnlySet<string> handledEventTypes,
        Func<TState> initialState,
        IReadOnlyDictionary<string, IProjectionEventHandler<TState>> handlers)
    {
        ProcessorId = processorId;
        CollectionName = collectionName;
        HandledEventTypes = handledEventTypes;
        InitialState = initialState;
        Handlers = handlers;
    }

    /// <summary>Processor ID used for checkpointing.</summary>
    public string ProcessorId { get; }

    /// <summary>Storage collection / table name.</summary>
    public string CollectionName { get; }

    /// <summary>The set of event type IDs this projection handles.</summary>
    public IReadOnlySet<string> HandledEventTypes { get; }

    /// <summary>Factory that produces the initial (empty) state for a new document.</summary>
    public Func<TState> InitialState { get; }

    /// <summary>Typed handlers keyed by event type ID.</summary>
    internal IReadOnlyDictionary<string, IProjectionEventHandler<TState>> Handlers { get; }

    /// <summary>
    /// Returns the document ID for the given event envelope, or <see langword="null"/> to skip.
    /// For standalone / test use. Pass a <paramref name="serializer"/> to enable upcasting;
    /// without one a stale-version envelope (stored version &lt; handler's declared version)
    /// throws <see cref="InvalidOperationException"/> instead of silently returning wrong state.
    /// </summary>
    /// <remarks>
    /// The runtime processing path goes through
    /// <see cref="DeclaredAsyncProjection{TState}"/>, which calls
    /// <c>ParseEvent(envelope, serializer)</c> and the object-based overloads directly —
    /// this envelope overload is not reached during normal background processing.
    /// </remarks>
    public string? GetDocumentId(IEventEnvelope envelope, EventSerializer? serializer = null)
    {
        var handler = GetHandler(envelope.EventType.Id);
        var parsed = handler.ParseEvent(envelope, serializer);
        return handler.GetDocumentId(parsed);
    }

    /// <summary>
    /// Applies an event envelope to the given state and returns the result.
    /// For standalone / test use. Pass a <paramref name="serializer"/> to enable upcasting;
    /// without one a stale-version envelope (stored version &lt; handler's declared version)
    /// throws <see cref="InvalidOperationException"/> instead of silently returning wrong state.
    /// </summary>
    /// <remarks>
    /// The runtime processing path goes through
    /// <see cref="DeclaredAsyncProjection{TState}"/>, which calls
    /// <c>ParseEvent(envelope, serializer)</c> and the object-based overloads directly —
    /// this envelope overload is not reached during normal background processing.
    /// </remarks>
    public ProjectionResult<TState> Apply(TState state, IEventEnvelope envelope, ProjectionContext context,
        EventSerializer? serializer = null)
    {
        var handler = GetHandler(envelope.EventType.Id);
        var parsed = handler.ParseEvent(envelope, serializer);
        return handler.Apply(state, parsed, context);
    }

    /// <summary>
    /// Returns the document ID for a typed event. No envelope construction needed — for testing.
    /// </summary>
    /// <remarks>
    /// Dispatches on the event's runtime type, not on <typeparamref name="TEvent"/>, so a caller
    /// holding a list of <see cref="IEvent"/> — a test arranging history — reaches the same
    /// handler the runtime would.
    /// </remarks>
    public string? GetDocumentId<TEvent>(TEvent @event) where TEvent : IEvent
    {
        ArgumentNullException.ThrowIfNull(@event);
        var unwrapped = EventUnion.Unwrap(@event);
        return GetHandler(EventTypeAttribute.GetEventTypeId(unwrapped.GetType())).GetDocumentId(unwrapped);
    }

    /// <summary>
    /// Applies a typed event to the given state. No envelope construction needed — for testing.
    /// </summary>
    /// <remarks>
    /// Dispatches on the event's runtime type, not on <typeparamref name="TEvent"/>, so a caller
    /// holding a list of <see cref="IEvent"/> — a test arranging history — reaches the same
    /// handler the runtime would.
    /// </remarks>
    public ProjectionResult<TState> Apply<TEvent>(TState state, TEvent @event, ProjectionContext context)
        where TEvent : IEvent
    {
        ArgumentNullException.ThrowIfNull(@event);
        var unwrapped = EventUnion.Unwrap(@event);
        return GetHandler(EventTypeAttribute.GetEventTypeId(unwrapped.GetType())).Apply(state, unwrapped, context);
    }

    /// <summary>
    /// Whether this projection declares a handler for the event's type — the same check the
    /// runtime makes before parsing, and the reason an event a projection does not care about
    /// passes through it without effect rather than failing.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> for an event with no <c>[EventType]</c> attribute, which could
    /// never have been appended and so could never have reached a projection.
    /// </returns>
    public bool Handles(IEvent @event)
    {
        ArgumentNullException.ThrowIfNull(@event);
        var id = EventTypeAttribute.GetEventType(EventUnion.Unwrap(@event).GetType())?.Id;
        return id is not null && HandledEventTypes.Contains(id);
    }

    private IProjectionEventHandler<TState> GetHandler(string eventTypeId)
        => Handlers.TryGetValue(eventTypeId, out var handler)
            ? handler
            : throw new InvalidOperationException(
                $"Projection '{ProcessorId}': no handler registered for event type '{eventTypeId}'.");
}

/// <summary>
/// Factory entry point for the declaration-based projection API.
/// </summary>
/// <example>
/// <code>
/// var projection = DeclareProjection.For&lt;OrderSummary&gt;("order-summary")
///     .On&lt;OrderCreated&gt;(
///         id: e =&gt; e.OrderId.ToString(),
///         apply: (state, e, ctx) =&gt; new OrderSummary { OrderId = e.OrderId })
///     .On&lt;OrderConfirmed&gt;(
///         id: e =&gt; e.OrderId.ToString(),
///         apply: (state, e, ctx) =&gt; state with { Confirmed = true })
///     .Build();
/// </code>
/// </example>
public static class DeclareProjection
{
    /// <summary>
    /// Starts building a projection declaration for the given state type.
    /// </summary>
    /// <typeparam name="TState">The projection state type. Must have a parameterless constructor.</typeparam>
    /// <param name="processorId">
    /// Unique processor identifier used for checkpointing and dead-letter tracking.
    /// </param>
    public static ProjectionDeclarationBuilder<TState> For<TState>(string processorId)
        where TState : new()
        => new(processorId);
}

/// <summary>
/// Fluent builder for <see cref="ProjectionDeclaration{TState}"/>.
/// Each event type is registered with <see cref="On{TEvent}"/> which binds the document ID
/// extraction and state evolution together — no disconnected switch expressions.
/// </summary>
/// <typeparam name="TState">The projection state type.</typeparam>
public sealed class ProjectionDeclarationBuilder<TState> where TState : new()
{
    private readonly string _processorId;
    private string _collectionName;
    private readonly HashSet<string> _eventTypes = new();
    private Func<TState> _initialState = static () => new TState();
    private readonly Dictionary<string, IProjectionEventHandler<TState>> _handlers = new();

    internal ProjectionDeclarationBuilder(string processorId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(processorId);
        _processorId = processorId;
        _collectionName = processorId;
    }

    /// <summary>
    /// Overrides the storage collection name (defaults to the processor ID).
    /// </summary>
    public ProjectionDeclarationBuilder<TState> Collection(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _collectionName = name;
        return this;
    }

    /// <summary>
    /// Overrides the factory used to produce the initial state for a new document.
    /// The default factory calls <c>new TState()</c>.
    /// </summary>
    public ProjectionDeclarationBuilder<TState> InitialState(Func<TState> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _initialState = factory;
        return this;
    }

    /// <summary>
    /// Registers a typed handler for <typeparamref name="TEvent"/>.
    /// The event is deserialized once and passed as a strongly-typed object to both
    /// <paramref name="id"/> and <paramref name="apply"/> — no string matching, no manual parsing.
    /// </summary>
    /// <typeparam name="TEvent">The event type, must have an <c>[EventType]</c> attribute.</typeparam>
    /// <param name="id">
    /// Extracts the document ID from the parsed event.
    /// Return <see langword="null"/> to skip the event without processing it.
    /// </param>
    /// <param name="apply">
    /// Applies the event to the current state and returns a <see cref="ProjectionResult{TState}"/>.
    /// Return the state directly (implicit Set), <see cref="ProjectionResults.Delete{TState}"/>,
    /// or <see cref="ProjectionResults.Unchanged{TState}"/>.
    /// </param>
    /// <exception cref="InvalidOperationException">
    /// Thrown if the same event type is registered more than once.
    /// </exception>
    public ProjectionDeclarationBuilder<TState> On<[DynamicallyAccessedMembers(EventUnion.Members)] TEvent>(
        Func<TEvent, string?> id,
        Func<TState, TEvent, ProjectionContext, ProjectionResult<TState>> apply)
        where TEvent : IEvent
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(apply);

        var handler = new ProjectionEventHandler<TState, TEvent>(id, apply);

        foreach (var eventTypeId in EventUnion.TypeIds(typeof(TEvent)))
        {
            if (!_eventTypes.Add(eventTypeId))
                throw new InvalidOperationException(
                    $"Projection '{_processorId}': event type '{eventTypeId}' ({typeof(TEvent).Name}) " +
                    $"is already registered. Each event type can only have one handler.");

            _handlers[eventTypeId] = handler;
        }

        return this;
    }

    /// <summary>
    /// Builds the <see cref="ProjectionDeclaration{TState}"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Thrown if no event handlers were registered via <see cref="On{TEvent}"/>.
    /// </exception>
    public ProjectionDeclaration<TState> Build()
    {
        if (_handlers.Count == 0)
            throw new InvalidOperationException(
                $"Projection '{_processorId}': no event handlers registered. " +
                $"Call .On<TEvent>(...) at least once before .Build().");

        return new ProjectionDeclaration<TState>(
            processorId: _processorId,
            collectionName: _collectionName,
            handledEventTypes: _eventTypes.ToFrozenSet(StringComparer.Ordinal),
            initialState: _initialState,
            handlers: _handlers.ToFrozenDictionary(StringComparer.Ordinal));
    }
}
