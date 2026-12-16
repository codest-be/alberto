namespace Alberto.Bitemporal;

/// <summary>
/// The third time axis: when the business decided a fact, as opposed to when it takes effect
/// (<see cref="IValidTime"/>) and when it was recorded (the log position).
/// </summary>
/// <remarks>
/// Implement it only where decisions are entered after the fact, so the order they were recorded in
/// is not the order they were made in: a board decision typed in a week later, a court ruling, a
/// backdated contract signed on paper. An event without it is decided when it was recorded.
/// </remarks>
public interface IDecisionTime
{
    /// <summary>When the business decided this.</summary>
    DateTimeOffset DecidedAt { get; }
}

/// <summary>A module's bi-temporal settings, configured in <c>WithBitemporal</c>.</summary>
public sealed class BitemporalOptions
{
    /// <summary>Whether facts valid from the same instant are ordered by decision time.</summary>
    public bool TieBreaksByDecisionTime { get; private set; }

    /// <summary>
    /// Among facts valid from the same instant, the later-decided one wins, rather than the
    /// later-recorded one. Applies to <see cref="Timelines"/>, <c>LoadAsOf</c> and timeline projections
    /// alike. Switching it on a module whose timeline projections already hold documents needs a
    /// rebuild: a key that gets no new events keeps the phases it was folded to.
    /// </summary>
    public BitemporalOptions TieBreakByDecisionTime()
    {
        TieBreaksByDecisionTime = true;
        return this;
    }

    internal static DateTimeOffset DecidedAt(IEvent @event, DateTimeOffset recordedAt) =>
        @event is IDecisionTime decided ? decided.DecidedAt : recordedAt;
}
