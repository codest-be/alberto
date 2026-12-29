namespace Alberto.DeadLetters;

/// <summary>
/// Represents an event that failed processing and was moved to dead letter storage.
/// </summary>
public sealed record DeadLetterEntry
{
    /// <summary>Unique identifier for this dead letter entry.</summary>
    public required Guid Id { get; init; }

    /// <summary>The processor that failed to handle the event.</summary>
    public required string ProcessorId { get; init; }

    /// <summary>The original event's identifier.</summary>
    public required Guid EventId { get; init; }

    /// <summary>The type of the failed event.</summary>
    public required string EventType { get; init; }

    /// <summary>The serialized event data.</summary>
    public required string EventData { get; init; }

    /// <summary>The error message from the last failure.</summary>
    public required string ErrorMessage { get; init; }

    /// <summary>The stack trace from the last failure.</summary>
    public required string? StackTrace { get; init; }

    /// <summary>Total number of processing attempts.</summary>
    public required int AttemptCount { get; init; }

    /// <summary>When the event was moved to dead letter.</summary>
    public required DateTimeOffset FailedAt { get; init; }

    /// <summary>Position of the original event in the global log (0 if unknown).</summary>
    public long GlobalPosition { get; init; } = 0;

    /// <summary>Whether this entry is marked for retry by an operator.</summary>
    public bool RetryRequested { get; init; } = false;

    /// <summary>
    /// The tenant ID captured from the original event. Null in single-tenant mode.
    /// </summary>
    public string? TenantId { get; init; } = null;

    /// <summary>
    /// Event tags captured from the original event, or hydrated from the event log for legacy rows.
    /// </summary>
    public IReadOnlyCollection<string>? Tags { get; init; } = null;

    /// <summary>
    /// Metadata captured from the original event, or hydrated from the event log for legacy rows.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; } = null;

    /// <summary>
    /// Original event creation timestamp. Defaults to FailedAt for legacy rows that did not
    /// capture it.
    /// </summary>
    public DateTime? CreatedAt { get; init; } = null;

    /// <summary>
    /// When the dead letter is next redelivered automatically, or null when it is parked and
    /// waits for a manual retry. Set when the entry is dead-lettered and moved on after every
    /// failed redelivery; null once the last redelivery is used up, for a permanent error, and
    /// when redelivery is off for the processor.
    /// </summary>
    public DateTimeOffset? NextRetryAt { get; init; } = null;

    /// <summary>
    /// How many automatic redeliveries of this event have already failed. Separate from
    /// <see cref="AttemptCount"/>, which counts the in-process attempts of the latest failure.
    /// </summary>
    public int RedeliveryCount { get; init; } = 0;

    /// <summary>
    /// When an operator dismissed this entry, or null when it is not dismissed. A dismissed entry
    /// stays in the store but is never claimed for retry until it is marked for retry on its own
    /// with <see cref="IDeadLetterStore.MarkLetterForRetryAsync"/>.
    /// </summary>
    public DateTimeOffset? DismissedAt { get; init; } = null;

    /// <summary>
    /// When a retry loop most recently claimed this entry for dispatch,
    /// or null if never claimed / already released.
    /// </summary>
    public DateTimeOffset? ClaimedAt { get; init; } = null;

    /// <summary>
    /// When the active claim lease expires; if in the past the entry is eligible for re-claim
    /// by another worker.
    /// </summary>
    public DateTimeOffset? ClaimExpiresAt { get; init; } = null;

    /// <summary>
    /// Identifier of the worker that holds the active claim (e.g. replica id), for diagnostics.
    /// Null when not claimed.
    /// </summary>
    public string? ClaimedBy { get; init; } = null;

    /// <summary>Opaque fencing token for the active retry claim. Null when not claimed.</summary>
    public Guid? ClaimId { get; init; } = null;

    // Bumped by every mark for retry. A claim carries the value it was made on, so abandoning it
    // clears the retry flag only when no mark arrived while the claim was held.
    internal long RetryRequestVersion { get; init; }
}

/// <summary>
/// A time-bounded, token-fenced claim on a dead-letter entry.
/// The claim must be presented unchanged when completing or abandoning the retry so a worker
/// whose lease expired cannot mutate a newer worker's claim.
/// </summary>
public sealed record DeadLetterClaim(
    DeadLetterEntry Entry,
    Guid Token,
    DateTimeOffset ExpiresAt);
