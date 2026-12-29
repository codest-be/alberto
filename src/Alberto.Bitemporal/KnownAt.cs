namespace Alberto.Bitemporal;

/// <summary>
/// A cut on the transaction axis: which part of the log a read may see.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><see cref="Everything"/>: as we know it now.</item>
/// <item><see cref="Position"/>: as we knew it when the log ended at that position. Exact, and how a
/// past report or payslip is reproduced: store the position it read through, read through it again.</item>
/// <item><see cref="Time"/>: as we knew it at that moment, by when each event was recorded. For
/// business questions ("as we knew on June 1st"). Not exact at the edge: the PostgreSQL backend stamps
/// <see cref="IEventEnvelope.CreatedAt"/> when the appending transaction starts, so two events can be
/// recorded in one order and stamped in the other.</item>
/// <item><see cref="Decided"/>: what had been decided by then (<see cref="IDecisionTime"/>), however late
/// it was entered. An event without a decision time is decided when it was recorded.</item>
/// </list>
/// </remarks>
public readonly record struct KnownAt
{
    private KnownAt(long? throughPosition, DateTimeOffset? throughTime, DateTimeOffset? throughDecision = null)
    {
        ThroughPosition = throughPosition;
        ThroughTime = throughTime;
        ThroughDecision = throughDecision;
    }

    /// <summary>The last decision time the read may see, or null when the cut is not by decision.</summary>
    public DateTimeOffset? ThroughDecision { get; }

    /// <summary>The last position the read may see, or null when the cut is not by position.</summary>
    public long? ThroughPosition { get; }

    /// <summary>The last recording time the read may see, or null when the cut is not by time.</summary>
    public DateTimeOffset? ThroughTime { get; }

    /// <summary>Everything recorded so far.</summary>
    public static KnownAt Everything => default;

    /// <summary>Only events at or before <paramref name="position"/>.</summary>
    public static KnownAt Position(long position)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        return new KnownAt(position, null);
    }

    /// <summary>Only events recorded at or before <paramref name="recordedAt"/>.</summary>
    public static KnownAt Time(DateTimeOffset recordedAt) => new(null, recordedAt);

    /// <summary>Only facts decided at or before <paramref name="decidedAt"/>.</summary>
    public static KnownAt Decided(DateTimeOffset decidedAt) => new(null, null, decidedAt);

    internal bool Includes(IEventEnvelope envelope) =>
        (ThroughPosition is not { } position || envelope.GlobalPosition <= position) &&
        (ThroughTime is not { } time || envelope.CreatedAt <= time);

    /// <summary>The decision cut, applied once the payload is read: decision time lives on the event.</summary>
    internal bool IncludesDecision(DateTimeOffset decidedAt) =>
        ThroughDecision is not { } decision || decidedAt <= decision;

    /// <summary>
    /// Whether nothing after <paramref name="envelope"/> can be included either. True only for a
    /// position cut, since positions ascend in a read and recording times need not.
    /// </summary>
    internal bool EndsBefore(IEventEnvelope envelope) =>
        ThroughPosition is { } position && envelope.GlobalPosition > position;
}
