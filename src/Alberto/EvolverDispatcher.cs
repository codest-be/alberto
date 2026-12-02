using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;

namespace Alberto;

/// <summary>
/// Reflection-based dispatcher that routes events to IEvolve&lt;TState, TEvent&gt; handlers.
/// </summary>
internal sealed class EvolverDispatcher<TState> where TState : new()
{
    private readonly Dictionary<string, Handler> _handlers = new();
    private FrozenSet<string> _handledEventTypes = FrozenSet<string>.Empty;

    private EvolverDispatcher() { }

    public IReadOnlySet<string> HandledEventTypes => _handledEventTypes;

    // IEvolve<,>.Apply on the open generic: statically known, so the trimmer keeps it, and
    // resolved against each closed interface below by handle rather than by name.
    private static readonly RuntimeMethodHandle OpenApplyHandle =
        typeof(IEvolve<,>).GetMethod(nameof(IEvolve<TState, IEvent>.Apply))!.MethodHandle;

    public static EvolverDispatcher<TState> For(Evolver<TState> evolver)
    {
        var dispatcher = new EvolverDispatcher<TState>();

        // Evolver<> carries [DynamicallyAccessedMembers(Interfaces)], so the analyzer knows (and
        // the trimmer guarantees) that the runtime type keeps every IEvolve<,> it implements.
        var evolverType = evolver.GetType();

        // A partial evolver gets its table from the source generator: no GetInterfaces, no
        // Expression.Compile. Only for the exact type it was generated for; see GeneratedFor.
        if (evolver is IGeneratedEvolver<TState> generated && generated.GeneratedFor == evolverType)
        {
            foreach (var (eventType, apply) in generated.EvolveTable())
                dispatcher.Add(eventType, apply);
        }
        else
        {
            dispatcher.AddReflectedHandlers(evolver, evolverType);
        }

        dispatcher._handledEventTypes = dispatcher._handlers.Keys.ToFrozenSet(StringComparer.Ordinal);
        return dispatcher;
    }

    private void AddReflectedHandlers(
        Evolver<TState> evolver,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] Type evolverType)
    {
        var evolveInterfaces = evolverType.GetInterfaces()
            .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEvolve<,>))
            .Where(i => i.GetGenericArguments()[0] == typeof(TState));

        foreach (var iface in evolveInterfaces)
        {
            var eventType = iface.GetGenericArguments()[1];
            if (MethodBase.GetMethodFromHandle(OpenApplyHandle, iface.TypeHandle) is not MethodInfo applyMethod)
                continue;

            // Compile a strongly-typed delegate once at startup so that the per-event hot path
            // avoids MethodInfo.Invoke overhead, the object[2] argument allocation, and the
            // boxing of TState when it is a value type.
            //
            // Shape: Func<TState, object, TState>
            //   - TState stays typed throughout so value-type states are never boxed.
            //   - The event parameter is object because the concrete type is only known
            //     reflectively; Expression.Convert casts it before the call.
            var stateParam = Expression.Parameter(typeof(TState), "state");
            var eventParam = Expression.Parameter(typeof(object), "ev");
            var body = Expression.Call(
                Expression.Constant(evolver),
                applyMethod,
                stateParam,
                Expression.Convert(eventParam, eventType));
            var applyDelegate = Expression
                .Lambda<Func<TState, object, TState>>(body, stateParam, eventParam)
                .Compile();

            Add(eventType, applyDelegate);
        }
    }

    // A union handler type is registered once per case, wrapping the case back up on the way in.
    [UnconditionalSuppressMessage("Trimming", "IL2067",
        Justification = "Every type here is the TEvent of an IEvolve<,> the evolver implements, and that " +
                        "type parameter is annotated to keep its public constructors.")]
    private void Add(Type handlerType, Func<TState, object, TState> apply)
    {
        if (!EventUnion.IsUnion(handlerType))
        {
            AddHandler(handlerType, apply);
            return;
        }

        foreach (var caseType in EventUnion.CaseTypes(handlerType))
            AddHandler(caseType, (state, @event) => apply(state, EventUnion.TryConvert(handlerType, @event)!), handlerType);
    }

    private void AddHandler(Type eventType, Func<TState, object, TState> apply, Type? union = null)
    {
        var id = EventTypeAttribute.GetEventTypeId(eventType);

        // Which of the two ran would depend on interface order, so a union may not overlap anything.
        if (_handlers.TryGetValue(id, out var existing) && (union is not null || existing.FromUnion))
            throw new InvalidOperationException(
                $"Event type '{id}' is handled twice by this evolver: a union IEvolve<TState, TEvent> " +
                "covers all of its cases, so no case may have a handler of its own or belong to a second union.");

        _handlers[id] = new Handler(eventType, apply, union is not null);
    }

    public TState Evolve(TState state, IEventEnvelope envelope)
    {
        if (!_handlers.TryGetValue(envelope.EventType.Id, out var handler))
            return state; // Unhandled events leave state unchanged

        return handler.Evolve(state, envelope, deserialize: null);
    }

    /// <summary>
    /// Evolves state from an already-materialized event, skipping the envelope and the
    /// deserializer entirely. Used by <see cref="Evolver{TState}"/>'s typed overload.
    /// </summary>
    public TState Evolve(TState state, IEvent @event)
    {
        @event = EventUnion.Unwrap(@event);
        var eventTypeId = EventTypeAttribute.GetEventTypeId(@event.GetType());

        if (!_handlers.TryGetValue(eventTypeId, out var handler))
            return state; // Unhandled events leave state unchanged

        return handler.Apply(state, @event);
    }

    /// <summary>
    /// Evolves state using a caller-supplied deserializer so that events pass through
    /// <see cref="EventSerializer"/> (and its upcaster chain) before the handler sees them,
    /// instead of falling back to raw <see cref="System.Text.Json.JsonSerializer"/>.
    /// Called by <see cref="Evolver{TState}"/>'s internal overload, which is in turn called
    /// by <c>AlbertoStore</c>.
    /// </summary>
    internal TState Evolve(TState state, IEventEnvelope envelope, Func<IEventEnvelope, object> deserialize)
    {
        if (!_handlers.TryGetValue(envelope.EventType.Id, out var handler))
            return state;

        return handler.Evolve(state, envelope, deserialize);
    }

    private sealed class Handler(Type eventType, Func<TState, object, TState> applyDelegate, bool fromUnion)
    {
        public bool FromUnion => fromUnion;

        // The schema version the CLR event type declares — read once and cached.
        // Used to guard against silently deserialising a stale-version envelope through
        // raw JSON when the caller should have threaded a serializer/upcaster chain.
        private readonly int _declaredVersion =
            EventTypeAttribute.GetEventType(eventType)?.Version ?? 1;

        /// <param name="state">Current state.</param>
        /// <param name="envelope">The event envelope to apply.</param>
        /// <param name="deserialize">
        /// When non-null, used in place of raw <see cref="System.Text.Json.JsonSerializer"/> —
        /// the caller passes <see cref="EventSerializer.Deserialize"/> so the upcaster chain
        /// fires before the handler sees the event.
        /// When null, falls back to plain JSON deserialization (standalone / direct-Evolve usage).
        /// Throws <see cref="InvalidOperationException"/> when null and the envelope version is
        /// older than <see cref="_declaredVersion"/>, because raw deserialization in that case
        /// silently produces stale state instead of the correctly upcasted shape.
        /// </param>
        public TState Evolve(TState state, IEventEnvelope envelope, Func<IEventEnvelope, object>? deserialize)
        {
            object @event;

            if (deserialize is not null)
            {
                @event = deserialize(envelope);

                // Verify the upcaster chain terminated at the type this handler declared.
                // A mismatch means IEvolve<TState, TActual> disagrees with what the chain
                // produces — surface that clearly rather than letting Invoke throw an
                // obscure TargetException.
                if (!eventType.IsInstanceOfType(@event))
                    throw new InvalidOperationException(
                        $"Upcaster for '{envelope.EventType.Id}' produced '{@event.GetType().Name}' " +
                        $"but this evolver handler expects '{eventType.Name}'. " +
                        "Ensure the upcaster chain terminates at the type declared in IEvolve<TState, TEvent>.");
            }
            else
            {
                // Guard: if the stored event version is older than the version the handler's
                // CLR type declares, raw JSON deserialization would produce a stale shape —
                // silently returning wrong state instead of the upcasted type.  Fail loud.
                if (envelope.EventType.Version < _declaredVersion)
                    throw new InvalidOperationException(
                        $"Event '{envelope.EventType.Id}' is stored at schema version " +
                        $"{envelope.EventType.Version} but this evolver handler expects version " +
                        $"{_declaredVersion}. Raw JSON deserialization would produce stale state. " +
                        "Supply an EventSerializer so the upcaster chain runs before reconstitution: " +
                        "call evolver.Reconstitute(envelopes, initial, serializer.Deserialize), " +
                        "or use AlbertoStore.Handle(...).Load(boundary, evolver).Decide(...).Commit(...) " +
                        "with an AlbertoStore that has the serializer.");

                // No registry to read a contract from: see ReflectionJson.
                @event = JsonSerializer.Deserialize(
                             envelope.EventData, ReflectionJson.GetFallbackTypeInfo(eventType, envelope.EventType.Id))
                    ?? throw new InvalidOperationException(
                        $"Failed to deserialize event '{envelope.EventType.Id}' to type '{eventType.Name}'");
            }

            return applyDelegate(state, @event);
        }

        /// <summary>
        /// Applies an already-materialized event. No envelope, no deserialization, and so no
        /// upcasting: the caller handed us a live object, and the only thing that can be wrong
        /// is that it is a different version of the event than the handler declared.
        /// </summary>
        /// <remarks>
        /// The type check is not redundant with the <c>Expression.Convert</c> compiled into
        /// <c>applyDelegate</c>. That cast would throw <see cref="InvalidCastException"/> naming
        /// two CLR types and nothing about why they collided, which is the one thing the caller
        /// needs to know.
        /// </remarks>
        public TState Apply(TState state, object @event)
        {
            if (!eventType.IsInstanceOfType(@event))
                throw new InvalidOperationException(
                    $"Event '{@event.GetType().Name}' shares the event type id of " +
                    $"'{eventType.Name}', which this evolver handles, but is not assignable to it. " +
                    "Two CLR types are declaring the same [EventType] id — usually an older " +
                    "schema version. Upcasting only runs when folding envelopes, so pass the " +
                    "version the handler declares.");

            return applyDelegate(state, @event);
        }
    }
}
