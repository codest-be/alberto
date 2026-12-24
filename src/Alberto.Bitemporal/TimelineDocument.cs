using Alberto.Projections;

namespace Alberto.Bitemporal;

/// <summary>
/// One event as a timeline projection keeps it: enough to fold it again, in the right place, when
/// a later-recorded fact lands before it in valid time.
/// </summary>
/// <param name="Position">The event's global position; also what makes redelivery a no-op.</param>
/// <param name="ValidFrom">When the fact took effect as first stored: its <see cref="IValidTime"/>, or when it was recorded. A re-fold reads the valid time from the payload again, so an upcaster added later still applies.</param>
/// <param name="RecordedAt">When the event was recorded.</param>
/// <param name="EventType">The event type id.</param>
/// <param name="Version">The schema version <see cref="Data"/> is written at, so upcasters still apply.</param>
/// <param name="Data">The event payload, as the module's serializer writes it.</param>
public sealed record TimelineFact(
    long Position,
    DateTimeOffset ValidFrom,
    DateTimeOffset RecordedAt,
    string EventType,
    int Version,
    string Data);

/// <summary>
/// The stored document of a timeline projection: the facts of one key, and the phases they fold to.
/// </summary>
/// <remarks>
/// <para>
/// The phases are what readers use (<see cref="ToTimeline"/>); the facts are what the projection
/// needs to re-fold when a correction arrives out of order. Keeping the facts in the document is
/// what lets a timeline projection be an ordinary projection: one key's document is a pure function
/// of the events delivered for it, in any order, so tenancy, rebuilds and dead letters work exactly
/// as they do for any other projection.
/// </para>
/// <para>
/// A plain data type so any JSON state store can hold it. Under Native AOT, add
/// <c>[JsonSerializable(typeof(TimelineDocument&lt;YourState&gt;))]</c> to your
/// <c>JsonSerializerContext</c> and give the state store that contract.
/// </para>
/// </remarks>
public sealed class TimelineDocument<TState> where TState : new()
{
    /// <summary>The key's facts, in the order they were recorded.</summary>
    public List<TimelineFact> Facts { get; set; } = [];

    /// <summary>The phases the facts fold to, ordered by valid time.</summary>
    public List<Phase<TState>> Phases { get; set; } = [];

    /// <summary>The document as a <see cref="Timeline{TState}"/>, to ask <c>At(date)</c> of.</summary>
    public Timeline<TState> ToTimeline() => new(new TState(), Phases);
}

/// <summary>Reads timeline projection documents.</summary>
public static class TimelineDocumentStoreExtensions
{
    /// <summary>
    /// Loads one key's timeline. A key with no document yet reads as a timeline with no phases,
    /// whose every date is the initial state.
    /// </summary>
    public static async Task<Timeline<TState>> LoadTimelineAsync<TState>(
        this IStateStore<TimelineDocument<TState>> store,
        string key,
        CancellationToken cancellationToken = default)
        where TState : new()
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        var documents = await store.LoadManyAsync([key], cancellationToken);
        return documents.TryGetValue(key, out var document)
            ? document.ToTimeline()
            : new Timeline<TState>(new TState(), []);
    }
}
