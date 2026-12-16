namespace Alberto.Bitemporal;

/// <summary>
/// Marks an event whose fact takes effect at a time other than when it was recorded: a correction
/// to the past, or a change known before it applies.
/// </summary>
/// <remarks>
/// <para>
/// The valid time is domain data, so it lives in the payload, in the domain's own words. An event
/// that does not implement this interface is valid from the moment it was recorded
/// (<see cref="IEventEnvelope.CreatedAt"/>), which is why a module with existing history can opt in
/// to bi-temporal reads without a migration.
/// </para>
/// <para>
/// Granularity is the domain's business. An event that speaks in dates converts at its own
/// boundary, for example <c>EffectiveOn.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)</c>.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [EventType("salary-raised")]
/// public sealed record SalaryRaised([property: Tag("employee")] Guid EmployeeId, decimal Amount, DateTimeOffset ValidFrom)
///     : IEvent, IValidTime;
/// </code>
/// </example>
public interface IValidTime
{
    /// <summary>The instant from which this fact holds in the world.</summary>
    DateTimeOffset ValidFrom { get; }
}
