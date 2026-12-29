namespace Alberto.Bitemporal;

/// <summary>
/// One span of a <see cref="Timeline{TState}"/>: the state that holds from <see cref="ValidFrom"/>
/// until <see cref="ValidTo"/>, or onwards when <see cref="ValidTo"/> is null.
/// </summary>
public sealed record Phase<TState>(DateTimeOffset ValidFrom, DateTimeOffset? ValidTo, TState State);

/// <summary>
/// State over valid time: what was true when, as far as the log that built it knows.
/// </summary>
/// <remarks>
/// <para>
/// Every phase keeps the state the fold reached at its valid time, so <typeparamref name="TState"/>
/// must be treated as immutable: the evolver returns a new state (a record with <c>with</c>) and
/// never changes the one it was given. An evolver that mutates its input leaves every phase holding
/// the same object, and every past phase reads as the latest state.
/// </para>
/// <para>
/// There is deliberately no "current" property. Which instant is now is an input, never an
/// implicit clock read: pass <c>timeProvider.GetUtcNow()</c> to <see cref="At"/>, so every derived
/// result can say which instant it was computed for.
/// </para>
/// </remarks>
public sealed class Timeline<TState>
{
    internal Timeline(TState initial, IReadOnlyList<Phase<TState>> phases)
    {
        Initial = initial;
        Phases = phases;
    }

    /// <summary>The state before the first phase begins.</summary>
    public TState Initial { get; }

    /// <summary>The phases, ordered by valid time and non-overlapping.</summary>
    public IReadOnlyList<Phase<TState>> Phases { get; }

    /// <summary>
    /// The state of the last phase, including any that only start in the future. This is what a
    /// decider usually wants: everything that is known, wherever it lands in valid time.
    /// </summary>
    public TState Final => Phases.Count == 0 ? Initial : Phases[^1].State;

    /// <summary>The state that holds at <paramref name="validAt"/>.</summary>
    public TState At(DateTimeOffset validAt)
    {
        // ponytail: linear scan; phases per boundary are few. Binary search if that stops being true.
        var state = Initial;
        foreach (var phase in Phases)
        {
            if (phase.ValidFrom > validAt)
                break;
            state = phase.State;
        }

        return state;
    }
}

/// <summary>Builds a <see cref="Timeline{TState}"/> from events in hand, without a store.</summary>
public static class Timeline
{
    /// <summary>
    /// Folds <paramref name="events"/>, listed in the order they were recorded, exactly as
    /// <see cref="Timelines"/> would. For unit tests of a decider that takes a timeline:
    /// <code>
    /// Spec.Stateless()
    ///     .When(() =&gt; RaiseSalary.Decide(Timeline.Of(new SalaryEvolver(), Jan1, hired, raised), command))
    ///     .ThenEvents(events =&gt; ...);
    /// </code>
    /// </summary>
    /// <param name="evolver">The module's evolver.</param>
    /// <param name="recordedAt">When every event was recorded: the valid and decision time of an event without its own.</param>
    /// <param name="events">The events, in recorded order.</param>
    public static Timeline<TState> Of<TState>(Evolver<TState> evolver, DateTimeOffset recordedAt, params IEvent[] events)
        where TState : new() => Of(evolver, recordedAt, options: null, events);

    /// <inheritdoc cref="Of{TState}(Evolver{TState}, DateTimeOffset, IEvent[])"/>
    /// <param name="evolver">The module's evolver.</param>
    /// <param name="recordedAt">When every event was recorded: the valid and decision time of an event without its own.</param>
    /// <param name="options">The module's settings, for its tie-break.</param>
    /// <param name="events">The events, in recorded order.</param>
    public static Timeline<TState> Of<TState>(
        Evolver<TState> evolver,
        DateTimeOffset recordedAt,
        BitemporalOptions? options,
        params IEvent[] events)
        where TState : new()
    {
        ArgumentNullException.ThrowIfNull(evolver);
        ArgumentNullException.ThrowIfNull(events);

        // A union value stands for its case, so its case's times count, as when read from the store.
        var facts = events
            .Select(@event => EventUnion.Unwrap(@event))
            .Select((@event, i) => new Timelines.Fact(
                @event is IValidTime valid ? valid.ValidFrom : recordedAt,
                BitemporalOptions.DecidedAt(@event, recordedAt),
                i + 1,
                @event))
            .ToList();
        return Timelines.Fold(facts, evolver, options?.TieBreaksByDecisionTime ?? false);
    }
}
