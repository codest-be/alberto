namespace Alberto.Bitemporal;

/// <summary>
/// Reads a boundary of one module as a <see cref="Timeline{TState}"/>. Registered under the module
/// key by <see cref="BitemporalModuleBuilderExtensions.WithBitemporal"/>; resolve it with
/// <c>GetRequiredKeyedService&lt;Timelines&gt;(moduleKey)</c>.
/// </summary>
/// <remarks>
/// Events are applied in valid-time order, not log order, by the module's own
/// <see cref="Evolver{TState}"/>, unchanged. Events valid from the same instant are applied in log
/// order, so among them the later-recorded one wins: a correction overrides what it corrects
/// without any domain code.
/// </remarks>
public sealed class Timelines
{
    private readonly IEventStore _eventStore;
    private readonly EventSerializer _serializer;

    /// <summary>Creates a reader over one module's store, deserializing through its serializer.</summary>
    public Timelines(IEventStore eventStore, EventSerializer serializer)
    {
        ArgumentNullException.ThrowIfNull(eventStore);
        ArgumentNullException.ThrowIfNull(serializer);
        _eventStore = eventStore;
        _serializer = serializer;
    }

    /// <summary>
    /// Folds <paramref name="boundary"/> into a timeline, seeing only what <paramref name="knownAt"/>
    /// allows (by default, everything). For reports and audit; a command loads through <c>LoadAsOf</c>, which always sees
    /// everything.
    /// </summary>
    public async Task<Timeline<TState>> ReadAsync<TState>(
        DcbQuery boundary,
        Evolver<TState> evolver,
        KnownAt knownAt = default,
        CancellationToken cancellationToken = default)
        where TState : new()
    {
        var (timeline, _) = await ReadWithPositionAsync(boundary, evolver, knownAt, cancellationToken);
        return timeline;
    }


    internal async Task<(Timeline<TState> Timeline, long LastPosition)> ReadWithPositionAsync<TState>(
        DcbQuery boundary,
        Evolver<TState> evolver,
        KnownAt knownAt,
        CancellationToken cancellationToken)
        where TState : new()
    {
        ArgumentNullException.ThrowIfNull(boundary);
        ArgumentNullException.ThrowIfNull(evolver);

        var facts = new List<(DateTimeOffset ValidFrom, long Position, IEvent Event)>();
        var lastPosition = 0L;

        await foreach (var envelope in _eventStore.StreamAsync(boundary, cancellationToken: cancellationToken))
        {
            if (knownAt.EndsBefore(envelope))
                break; // positions ascend, so nothing after this is known either
            if (!knownAt.Includes(envelope))
                continue;

            lastPosition = envelope.GlobalPosition;

            // Through the serializer, so upcasters run before the event's valid time is read.
            var @event = _serializer.Deserialize(envelope);
            var validFrom = @event is IValidTime valid ? valid.ValidFrom : envelope.CreatedAt;
            facts.Add((validFrom, envelope.GlobalPosition, @event));
        }

        return (Fold(facts, evolver), lastPosition);
    }

    internal static Timeline<TState> Fold<TState>(
        List<(DateTimeOffset ValidFrom, long Position, IEvent Event)> facts,
        Evolver<TState> evolver)
        where TState : new()
    {
        facts.Sort((a, b) =>
        {
            var byValidTime = a.ValidFrom.CompareTo(b.ValidFrom);
            return byValidTime != 0 ? byValidTime : a.Position.CompareTo(b.Position);
        });

        var initial = new TState();
        var state = initial;
        var starts = new List<(DateTimeOffset ValidFrom, TState State)>();

        for (var i = 0; i < facts.Count; i++)
        {
            state = evolver.Evolve(state, facts[i].Event);

            // One phase per distinct valid time, closed once its last fact is applied.
            if (i == facts.Count - 1 || facts[i + 1].ValidFrom != facts[i].ValidFrom)
                starts.Add((facts[i].ValidFrom, state));
        }

        var phases = new Phase<TState>[starts.Count];
        for (var i = 0; i < starts.Count; i++)
        {
            DateTimeOffset? validTo = i + 1 < starts.Count ? starts[i + 1].ValidFrom : null;
            phases[i] = new Phase<TState>(starts[i].ValidFrom, validTo, starts[i].State);
        }

        return new Timeline<TState>(initial, phases);
    }
}
