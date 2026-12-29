namespace Alberto.InMemory;

/// <summary>
/// In-memory implementation of <see cref="IEventStoreBackend"/>.
/// Mimics the PostgreSQL structure with inverted indexes for efficient querying.
/// Thread-safe for concurrent access.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Single-tenant mode</strong> (default, via <c>.WithInMemory()</c> without <c>.WithTenancy()</c>):
/// <see cref="IEventStore.AppendAsync"/> records every event with <c>TenantId = null</c>,
/// matching the Postgres schema that has no <c>tenant_id</c> column.
/// </para>
/// <para>
/// <strong>Multi-tenant mode</strong> (via <c>.WithInMemory()</c> plus <c>.WithTenancy()</c>):
/// <see cref="InMemoryTenantEventStoreDecorator"/> wraps this backend and calls
/// <see cref="AppendForTenant(string, IEnumerable{IEventToPersist}, DcbQuery?, long?, CancellationToken)"/> / <see cref="StreamForTenant"/> instead, stamping and
/// filtering by the tenant ID supplied from <c>ITenantAccessor</c> — the same way
/// <c>TenantEventStoreDecorator</c> wraps the Postgres tenant backend.
/// </para>
/// </remarks>
internal sealed class InMemoryEventStoreBackend(TimeProvider timeProvider)
    : IEventStoreBackend, IEventStoreHeadBackend, IHeadSnapshotBackend
{
    private readonly object _lock = new();

    // Serialises appends the way the per-tenant advisory lock does on Postgres, but across an await:
    // a transactional append holds it while its projections run, and the sync _lock cannot be held
    // that long. Reads and the head never take it.
    private readonly SemaphoreSlim _appendGate = new(1, 1);

    // Main event storage (like 'events' table)
    private readonly List<EventEnvelope> _events = [];

    // Inverted index: eventType → positions (like 'event_type_positions' table)
    private readonly Dictionary<string, SortedSet<long>> _typeIndex = new();

    // Inverted index: tag → positions (like 'event_tag_positions' table)
    private readonly Dictionary<string, SortedSet<long>> _tagIndex = new();

    private long _nextPosition = 1;

    public InMemoryEventStoreBackend() : this(TimeProvider.System)
    {
    }

    public Task<IReadOnlyCollection<IEventEnvelope>> ReadAsync(
        DcbQuery query,
        long afterPosition,
        int limit,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
            return Task.FromResult(ReadCore(query, tenantId: null, afterPosition, limit));
    }

    public IAsyncEnumerable<IEventEnvelope> StreamAsync(
        DcbQuery query,
        long afterPosition = 0,
        CancellationToken cancellationToken = default)
        => StreamCore(query, tenantId: null, afterPosition, cancellationToken).ToAsyncEnumerable();

    /// <summary>
    /// Reads a batch for a specific tenant. Used by <see cref="InMemoryTenantEventStoreDecorator"/>
    /// in multi-tenant mode; mirrors <c>PostgresTenantEventStoreBackend.ReadForTenant</c>.
    /// </summary>
    internal Task<IReadOnlyCollection<IEventEnvelope>> ReadForTenant(
        string tenantId,
        DcbQuery query,
        long afterPosition,
        int limit,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
            return Task.FromResult(ReadCore(query, tenantId, afterPosition, limit));
    }

    /// <summary>Streams one tenant's events; the lazy counterpart of <see cref="ReadForTenant"/>.</summary>
    internal IAsyncEnumerable<IEventEnvelope> StreamForTenant(
        string tenantId,
        DcbQuery query,
        long afterPosition,
        CancellationToken cancellationToken = default)
        => StreamCore(query, tenantId, afterPosition, cancellationToken).ToAsyncEnumerable();

    /// <summary>
    /// Reads a batch across all tenants. Used by <see cref="InMemoryTenantEventStoreDecorator"/>
    /// for the ControlLoop consumer path; mirrors <c>PostgresTenantEventStoreBackend.ReadAllTenants</c>.
    /// </summary>
    internal Task<IReadOnlyCollection<IEventEnvelope>> ReadAllTenants(
        long afterPosition,
        int limit,
        CancellationToken cancellationToken = default)
        => ReadAllAsync(afterPosition, limit, cancellationToken);

    /// <summary>
    /// Shared implementation for <see cref="ReadAsync"/> and <see cref="ReadForTenant"/>.
    /// Must be called under <see cref="_lock"/>.
    /// When <paramref name="tenantId"/> is non-null the result is filtered to that tenant only.
    /// </summary>
    private IReadOnlyCollection<IEventEnvelope> ReadCore(DcbQuery query, string? tenantId, long afterPosition, int limit)
    {
        IEnumerable<EventEnvelope> result = query.IsEmpty
            ? EventsAfter(afterPosition)
            : MatchingPositions(query, afterPosition).Order().Select(EventAt);

        // In multi-tenant mode the caller supplies a tenant filter; in single-tenant mode
        // (tenantId == null) all events are returned regardless of their stored TenantId.
        if (tenantId is not null)
            result = result.Where(e => e.TenantId == tenantId);

        return result.Take(limit).ToList<IEventEnvelope>();
    }

    /// <summary>
    /// Lazy read: the lock is held only while one event is fetched, never across a yield, so a
    /// slow consumer cannot block appends. Positions are dense and appends only add at the end,
    /// so a cursor over them stays valid while the log grows; for a non-empty query the matching
    /// positions (longs, not events) are snapshotted on the first read.
    /// </summary>
    private IEnumerable<IEventEnvelope> StreamCore(
        DcbQuery query, string? tenantId, long afterPosition, CancellationToken cancellationToken)
    {
        long[]? matches = null;
        if (!query.IsEmpty)
            lock (_lock)
                matches = MatchingPositions(query, afterPosition).Order().ToArray();

        for (var i = 0; ; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EventEnvelope next;
            lock (_lock)
            {
                var position = matches is null ? Math.Max(afterPosition, 0) + 1 + i : i < matches.Length ? matches[i] : 0;
                if (position < 1 || position > _events.Count)
                    yield break;
                next = EventAt(position);
            }

            if (tenantId is null || next.TenantId == tenantId)
                yield return next;
        }
    }

    private HashSet<long> MatchingPositions(DcbQuery query, long afterPosition)
    {
        var typeMatches = query.Types.Count > 0
            ? CollectTypeMatches(query, afterPosition)
            : null;

        var tagMatches = query.Tags.Count > 0
            ? CollectTagMatches(query, afterPosition)
            : null;

        if (typeMatches is not null && tagMatches is not null)
        {
            return query.IntersectsTypesAndTags
                ? new HashSet<long>(typeMatches.Where(tagMatches.Contains))
                : Union(typeMatches, tagMatches);
        }

        return typeMatches ?? tagMatches!;
    }

    // Positions are dense and start at 1 (appends are all-or-nothing and nothing is ever
    // removed short of Clear), so the event at position p is _events[p - 1]. Every read below
    // leans on that instead of scanning or sorting the whole log.
    private EventEnvelope EventAt(long position) => _events[(int)(position - 1)];

    private IEnumerable<EventEnvelope> EventsAfter(long afterPosition)
    {
        for (var i = (int)Math.Clamp(afterPosition, 0, _events.Count); i < _events.Count; i++)
            yield return _events[i];
    }

    private static IEnumerable<long> After(SortedSet<long> positions, long afterPosition)
        => afterPosition == long.MaxValue ? [] : positions.GetViewBetween(afterPosition + 1, long.MaxValue);

    private HashSet<long> CollectTypeMatches(DcbQuery query, long afterPosition)
    {
        var matches = new HashSet<long>();
        foreach (var type in query.Types)
        {
            if (_typeIndex.TryGetValue(type.Id, out var positions))
            {
                foreach (var pos in After(positions, afterPosition))
                    matches.Add(pos);
            }
        }
        return matches;
    }

    private HashSet<long> CollectTagMatches(DcbQuery query, long afterPosition)
    {
        var matches = new HashSet<long>();

        if (query.RequiresAllTags)
        {
            IEnumerable<long>? intersected = null;
            foreach (var tag in query.Tags)
            {
                if (!_tagIndex.TryGetValue(tag.Value, out var positions))
                {
                    intersected = [];
                    break;
                }

                var filtered = After(positions, afterPosition);
                intersected = intersected is null
                    ? filtered.ToArray()
                    : intersected.Intersect(filtered).ToArray();
            }

            if (intersected is not null)
            {
                foreach (var pos in intersected)
                    matches.Add(pos);
            }

            return matches;
        }

        foreach (var tag in query.Tags)
        {
            if (_tagIndex.TryGetValue(tag.Value, out var positions))
            {
                foreach (var pos in After(positions, afterPosition))
                    matches.Add(pos);
            }
        }

        return matches;
    }

    private static HashSet<long> Union(HashSet<long> a, HashSet<long> b)
    {
        var result = new HashSet<long>(a);
        result.UnionWith(b);
        return result;
    }

    public Task<IReadOnlyCollection<IEventEnvelope>> ReadAllAsync(
        long afterPosition,
        int limit,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
            return Task.FromResult<IReadOnlyCollection<IEventEnvelope>>(
                EventsAfter(afterPosition).Take(limit).ToList<IEventEnvelope>());
    }

    public IAsyncEnumerable<IEventEnvelope> StreamAllAsync(
        long afterPosition = 0,
        CancellationToken cancellationToken = default)
        => StreamAsync(DcbQuery.All, afterPosition, cancellationToken);

    public Task<IReadOnlyCollection<IEventEnvelope>> ReadAllOfTypesAsync(
        IReadOnlySet<string> eventTypes,
        long afterPosition,
        int limit,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
            return Task.FromResult<IReadOnlyCollection<IEventEnvelope>>(
                EventsAfter(afterPosition).Where(e => eventTypes.Contains(e.EventType.Id)).Take(limit).ToList<IEventEnvelope>());
    }

    public Task<IReadOnlyCollection<IEventEnvelope>> AppendAsync(
        IEnumerable<IEventToPersist> events,
        DcbQuery? dcbQuery = null,
        long? expectedPosition = null,
        CancellationToken cancellationToken = default)
        => AppendCoreAsync(tenantId: null, events, dcbQuery, expectedPosition, inTransaction: null, cancellationToken);

    public Task<IReadOnlyCollection<IEventEnvelope>> AppendAsync(
        IEnumerable<IEventToPersist> events,
        DcbQuery? dcbQuery,
        long? expectedPosition,
        Func<IReadOnlyList<IEventEnvelope>, AppendTransaction, CancellationToken, Task> inTransaction,
        CancellationToken cancellationToken = default)
        => AppendCoreAsync(tenantId: null, events, dcbQuery, expectedPosition, inTransaction, cancellationToken);

    /// <summary>
    /// Appends events tagged with the given tenant. Used by <see cref="InMemoryTenantEventStoreDecorator"/>
    /// in multi-tenant mode; mirrors <c>PostgresTenantEventStoreBackend.AppendForTenant</c>.
    /// </summary>
    internal Task<IReadOnlyCollection<IEventEnvelope>> AppendForTenant(
        string tenantId,
        IEnumerable<IEventToPersist> events,
        DcbQuery? dcbQuery = null,
        long? expectedPosition = null,
        CancellationToken cancellationToken = default)
        => AppendCoreAsync(tenantId, events, dcbQuery, expectedPosition, inTransaction: null, cancellationToken);

    /// <summary>
    /// As <see cref="AppendForTenant(string, IEnumerable{IEventToPersist}, DcbQuery?, long?, CancellationToken)"/>,
    /// running <paramref name="inTransaction"/> before the events become visible.
    /// </summary>
    internal Task<IReadOnlyCollection<IEventEnvelope>> AppendForTenant(
        string tenantId,
        IEnumerable<IEventToPersist> events,
        DcbQuery? dcbQuery,
        long? expectedPosition,
        Func<IReadOnlyList<IEventEnvelope>, AppendTransaction, CancellationToken, Task> inTransaction,
        CancellationToken cancellationToken = default)
        => AppendCoreAsync(tenantId, events, dcbQuery, expectedPosition, inTransaction, cancellationToken);

    /// <summary>
    /// One append at a time (the gate). The batch is checked and built first, then
    /// <paramref name="inTransaction"/> runs while the events are still invisible and no position is
    /// taken, and only then is the batch published. A throw from the step discards the batch, so there is
    /// nothing to roll back and the control loop never sees a position that later disappears. The log has
    /// one position sequence for every tenant, so the gate is per backend, not per tenant.
    /// </summary>
    private async Task<IReadOnlyCollection<IEventEnvelope>> AppendCoreAsync(
        string? tenantId,
        IEnumerable<IEventToPersist> events,
        DcbQuery? dcbQuery,
        long? expectedPosition,
        Func<IReadOnlyList<IEventEnvelope>, AppendTransaction, CancellationToken, Task>? inTransaction,
        CancellationToken cancellationToken)
    {
        await _appendGate.WaitAsync(cancellationToken);
        try
        {
            List<EventEnvelope> prepared;
            lock (_lock)
                prepared = Prepare(tenantId, events, dcbQuery, expectedPosition);

            if (inTransaction is not null)
                await inTransaction(prepared, AppendTransaction.None, cancellationToken);

            lock (_lock)
                Publish(prepared);

            return prepared;
        }
        finally
        {
            _appendGate.Release();
        }
    }

    /// <summary>
    /// Checks the DCB condition and builds every envelope, positions included, without storing anything.
    /// Must be called under <see cref="_lock"/> by the holder of the gate.
    /// When <paramref name="tenantId"/> is non-null, that ID is stamped on every appended event
    /// and conflict detection is scoped to that tenant only — matching the Postgres behaviour where
    /// DCB boundaries are per-tenant.
    /// </summary>
    private List<EventEnvelope> Prepare(
        string? tenantId,
        IEnumerable<IEventToPersist> events,
        DcbQuery? dcbQuery,
        long? expectedPosition)
    {
        // DCB conflict check — scoped to the tenant when one is provided, so events from
        // other tenants never cause a false conflict (mirroring the Postgres tenant_id WHERE clause).
        if (dcbQuery is not null && expectedPosition.HasValue)
        {
            var conflictPosition = FindConflictPosition(dcbQuery, expectedPosition.Value, tenantId);
            if (conflictPosition.HasValue)
            {
                throw new DcbConflictException(conflictPosition.Value, expectedPosition.Value, dcbQuery);
            }
        }

        // Build every envelope before storing any. Validation (NUL rejection, JSON
        // normalisation) can throw part-way through the batch, and an append is all-or-nothing:
        // Postgres rolls the whole batch back, so nothing may be stored or indexed here either.
        var appended = new List<EventEnvelope>();
        var now = timeProvider.GetUtcNow();

        foreach (var evt in events)
        {
            var position = _nextPosition + appended.Count;

            // Derive the schema version from the stored _version:N tag rather than trusting
            // EventType.Version on the input object.  This mirrors what the Postgres
            // backend does when it reconstructs an EventType on read: storage is the
            // source of truth, so the envelope handed to the upcaster chain is driven
            // by the tag, not by whatever the caller's in-memory object said at write
            // time.  Absent tag → v1 (pre-versioning rows).
            var schemaVersion = EventVersionTag.ParseFromTags(evt.Tags);

            // Metadata is a jsonb column on the Postgres side too, so it is held to the same
            // NUL rule as the payload. Keys as well as values: both end up in the document.
            foreach (var (key, value) in evt.Metadata)
            {
                EventDataJson.RejectNul(key, "A metadata key", evt.EventType.Id);
                EventDataJson.RejectNul(value, $"Metadata value '{key}'", evt.EventType.Id);
            }

            var envelope = new EventEnvelope
            {
                Id = evt.Id,
                TenantId = tenantId,   // null in single-tenant mode; caller-supplied in multi-tenant
                GlobalPosition = position,
                EventType = new EventType(evt.EventType.Id, schemaVersion),
                // Copied, not aliased. Postgres rebuilds both from the row it read, so a caller
                // that mutates the collection it appended cannot change what is stored there —
                // and must not be able to change it here either.
                Tags = evt.Tags.ToArray(),
                EventData = EventDataJson.Normalize(evt.EventData, evt.EventType.Id),
                Metadata = new Dictionary<string, string>(evt.Metadata),
                CreatedAt = now
            };

            appended.Add(envelope);
        }

        return appended;
    }

    private void Publish(List<EventEnvelope> appended)
    {
        foreach (var envelope in appended)
        {
            var position = envelope.GlobalPosition;
            _events.Add(envelope);

            // Update type index
            var typeKey = envelope.EventType.Id;
            if (!_typeIndex.TryGetValue(typeKey, out var typePositions))
            {
                typePositions = [];
                _typeIndex[typeKey] = typePositions;
            }
            typePositions.Add(position);

            // Update tag index
            foreach (var tag in envelope.Tags)
            {
                var tagKey = tag.Value;
                if (!_tagIndex.TryGetValue(tagKey, out var tagPositions))
                {
                    tagPositions = [];
                    _tagIndex[tagKey] = tagPositions;
                }
                tagPositions.Add(position);
            }
        }

        _nextPosition += appended.Count;
    }

    public Task<long> GetLastPositionAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult(_nextPosition - 1);
        }
    }

    /// <summary>
    /// One tenant's last position, or 0 when it has no events; mirrors
    /// <c>PostgresTenantEventStoreBackend.GetLastPositionForTenant</c>.
    /// </summary>
    internal Task<long> GetLastPositionForTenant(string tenantId)
    {
        lock (_lock)
        {
            return Task.FromResult(_events.FindLast(e => e.TenantId == tenantId)?.GlobalPosition ?? 0);
        }
    }

    public Task<IReadOnlyList<long>> GetPositionsAsync(
        long afterPosition, int windowSize, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            var result = EventsAfter(afterPosition)
                .Take(windowSize)
                .Select(e => e.GlobalPosition)
                .ToList();
            return Task.FromResult<IReadOnlyList<long>>(result);
        }
    }

    // An append in flight has published nothing, so no barrier and no horizon: the window alone.
    public Task<HeadSnapshot> GetHeadSnapshotAsync(long afterPosition, int windowSize, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            var window = EventsAfter(afterPosition).Take(windowSize).ToList();
            var lastOfType = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var e in window)
                lastOfType[e.EventType.Id] = e.GlobalPosition;
            return Task.FromResult(new HeadSnapshot(
                new HeadWindow(window.Select(e => e.GlobalPosition).ToList(), null), long.MaxValue, lastOfType));
        }
    }

    /// <summary>
    /// Finds the first position after <paramref name="expectedPosition"/> that matches the
    /// DCB query and therefore constitutes a conflict. Returns <c>null</c> only when no
    /// matching event exists after the expected position — i.e., no real conflict.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Empty-query guard:</strong> <see cref="EventStore.AppendAsync"/> rejects an
    /// <see cref="DcbQuery.IsEmpty"/> query before it reaches this method, so the
    /// <c>IsEmpty</c> branch below is a defensive fallback for callers that invoke the
    /// backend directly (e.g. tests, or future backends). It must NOT be read as "no events
    /// match" — an empty query would match every event on a read, so returning null here
    /// would silently disable the conflict check and allow every concurrent write to succeed.
    /// Any caller combining an empty query with a non-null expectedPosition has a bug;
    /// <see cref="EventStore"/> is the authoritative enforcement point.
    /// </para>
    /// <para>
    /// When <paramref name="tenantId"/> is non-null, only positions belonging to that tenant
    /// are considered — matching the per-tenant WHERE clause in the Postgres append path.
    /// </para>
    /// </remarks>
    private long? FindConflictPosition(DcbQuery query, long expectedPosition, string? tenantId)
    {
        if (query.IsEmpty)
            return null;

        IEnumerable<long> matches = MatchingPositions(query, expectedPosition);

        // Scope conflicts to the given tenant so that appends from different tenants
        // never interfere with each other — the same isolation the Postgres schema
        // achieves by partitioning the events table on tenant_id.
        if (tenantId is not null)
            matches = matches.Where(p => EventAt(p).TenantId == tenantId);

        return matches.Select(p => (long?)p).Min();
    }

    /// <summary>
    /// Clears all events from the store. Useful for testing.
    /// </summary>
    public void Clear()
    {
        lock (_lock)
        {
            _events.Clear();
            _typeIndex.Clear();
            _tagIndex.Clear();
            _nextPosition = 1;
        }
    }
}
