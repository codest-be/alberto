namespace Alberto.Bitemporal;

/// <summary>
/// A cut on the transaction axis: which part of the log a read may see. <see cref="Everything"/>
/// answers "as we know it now"; <see cref="Position"/> answers "as we knew it when the log ended at
/// this position", which is how a past report or payslip is reproduced exactly.
/// </summary>
public readonly record struct KnownAt
{
    private KnownAt(long? throughPosition) => ThroughPosition = throughPosition;

    /// <summary>The last position the read may see, or null for the whole log.</summary>
    public long? ThroughPosition { get; }

    /// <summary>Everything recorded so far.</summary>
    public static KnownAt Everything => default;

    /// <summary>Only events at or before <paramref name="position"/>.</summary>
    public static KnownAt Position(long position)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        return new KnownAt(position);
    }

    internal bool Includes(IEventEnvelope envelope) =>
        ThroughPosition is not { } through || envelope.GlobalPosition <= through;
}
