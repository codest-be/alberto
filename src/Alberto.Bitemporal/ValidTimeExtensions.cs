namespace Alberto.Bitemporal;

/// <summary>Compares a fact's valid time with when it was recorded.</summary>
/// <remarks>
/// Reactors run when a fact is learned, not when it takes effect: a correction dated last year
/// triggers them today, and a change dated next month triggers them now. These say which case a
/// reactor is looking at, so it can compensate for the first and leave the second to whatever
/// schedules work on the effective date.
/// </remarks>
/// <example>
/// <code>
/// .ReactTo&lt;SalaryRaised&gt;(sp =&gt; async (e, ctx, ct) =&gt;
/// {
///     if (e.IsRetroactive(ctx.Timestamp))
///         await payroll.RecalculateFrom(e.EmployeeId, e.ValidFrom, ct);
/// }, processorId: "retro-pay")
/// </code>
/// </example>
public static class ValidTimeExtensions
{
    /// <summary>Whether the fact took effect before it was recorded: a correction to the past.</summary>
    public static bool IsRetroactive(this IValidTime fact, DateTimeOffset recordedAt)
    {
        ArgumentNullException.ThrowIfNull(fact);
        return fact.ValidFrom < recordedAt;
    }

    /// <summary>Whether the fact takes effect after it was recorded: a change known in advance.</summary>
    public static bool IsFutureDated(this IValidTime fact, DateTimeOffset recordedAt)
    {
        ArgumentNullException.ThrowIfNull(fact);
        return fact.ValidFrom > recordedAt;
    }
}
