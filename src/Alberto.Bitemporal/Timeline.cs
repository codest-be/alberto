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
/// There is deliberately no "current" property. Which instant is now is an input, never an
/// implicit clock read: pass <c>timeProvider.GetUtcNow()</c> to <see cref="At"/>, so every derived
/// result can say which instant it was computed for.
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
