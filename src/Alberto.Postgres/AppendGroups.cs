using System.Diagnostics;
using System.Transactions;
using Npgsql;

namespace Alberto.Postgres;

/// <summary>One caller's append.</summary>
internal sealed record AppendRequest(
    string? TenantId, List<IEventToPersist> Events, DcbQuery? Query, long? ExpectedPosition)
{
    /// <summary>
    /// The events as the append functions take them. Built with the request, so a payload that is
    /// not JSON throws at its own caller and never inside a group.
    /// </summary>
    public ReadOnlyMemory<byte> EventsJson { get; } = PostgresBackendHelpers.BuildEventsJson(Events);
}

/// <summary>
/// What a transaction of appends did: every request's envelopes, or the index of the request that
/// conflicted and why, in which case nothing was written.
/// </summary>
internal sealed record AppendOutcome(
    IReadOnlyList<IReadOnlyList<IEventEnvelope>> Appended, int ConflictIndex, DcbConflictException? Conflict);

/// <summary>
/// Sends appends that wait for the same append lock as one transaction.
/// </summary>
/// <remarks>
/// <para>
/// Appends under one lock commit one after another, so each used to pay for its own commit, and
/// that is what capped a store's throughput however many callers it had. Here a caller that finds
/// <see cref="MaxInFlight"/> transactions already running for its lock joins the next one instead
/// of queueing on the server. Nothing is delayed to fill a group: with no contention every append
/// is its own transaction, sent immediately, as before.
/// </para>
/// <para>
/// Each append in a group runs the same function with the same arguments under the same lock, so
/// its conflict check is the one it would have run alone. One thing has to be kept out: an append
/// whose boundary matches events of an earlier one in its group would conflict with events that
/// its own failure then rolls back. <see cref="TakeGroup"/> sets such an append apart and it is sent
/// alone, so a reported conflict is always with committed events, and callers competing for one
/// boundary queue on the server's lock as they would without groups. A conflict fails its own caller
/// and the rest of the group is sent again. Any other server error reruns the group's appends one
/// by one, so an error only ever reaches the append that caused it.
/// </para>
/// </remarks>
internal sealed class AppendGroups(NpgsqlDataSource dataSource, SchemaQualifier schema)
{
    // Two, so the next group is already waiting on the server's lock while one commits.
    private const int MaxInFlight = 2;

    // Bounds how long one group holds the lock against other replicas and inline projections.
    private const int MaxRequests = 32;
    private const int MaxEvents = 1000;

    // Bounds the connections one contended boundary holds while its appends queue on the server.
    private const int MaxAlone = 16;

    private readonly Dictionary<string, Lane> _lanes = [];

    private sealed class Lane
    {
        public int InFlight;
        public int Alone;
        public readonly List<Waiter> Waiting = [];
    }

    private sealed class Waiter(AppendRequest request, CancellationToken cancellationToken)
        : TaskCompletionSource<IReadOnlyCollection<IEventEnvelope>>(TaskCreationOptions.RunContinuationsAsynchronously)
    {
        public AppendRequest Request { get; } = request;
        public CancellationToken CancellationToken { get; } = cancellationToken;
        public Activity? Activity { get; } = Activity.Current;
    }

    public async Task<IReadOnlyCollection<IEventEnvelope>> AppendAsync(
        string lockKey, AppendRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Inside a caller's TransactionScope the append is part of that transaction, not of a group.
        if (Transaction.Current is not null)
            return await AppendAloneAsync(lockKey, request, inTransaction: null, cancellationToken);

        Lane? lane;
        Waiter? waiter = null;
        lock (_lanes)
        {
            if (!_lanes.TryGetValue(lockKey, out lane))
                _lanes[lockKey] = lane = new Lane();

            if (lane.InFlight < MaxInFlight)
                lane.InFlight++;
            else
                lane.Waiting.Add(waiter = new Waiter(request, cancellationToken));
        }

        if (waiter is null)
        {
            try
            {
                return await AppendAloneAsync(lockKey, request, inTransaction: null, cancellationToken);
            }
            finally
            {
                if (TakeNext(lockKey, lane) is { Count: > 0 } group)
                {
                    // The group is other callers' work: it must not run in this one's context.
                    using (ExecutionContext.SuppressFlow())
                        _ = Task.Run(() => RunGroupsAsync(lockKey, lane, group), CancellationToken.None);
                }
            }
        }

        // Cancelling withdraws an append that is still waiting. One already sent will commit whatever
        // its caller does, so from then on the caller gets the real outcome instead.
        await using var registration = cancellationToken.Register(() =>
        {
            lock (_lanes)
            {
                if (lane.Waiting.Remove(waiter))
                    waiter.TrySetCanceled(cancellationToken);
            }
        });
        return await waiter.Task;
    }

    /// <summary>
    /// One append in a transaction of its own. With <paramref name="inTransaction"/> the callback
    /// is part of it, which is why such an append never joins a group.
    /// </summary>
    public async Task<IReadOnlyCollection<IEventEnvelope>> AppendAloneAsync(
        string lockKey,
        AppendRequest request,
        Func<IReadOnlyList<IEventEnvelope>, AppendTransaction, CancellationToken, Task>? inTransaction,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var outcome = await PostgresBackendHelpers.AppendCoreAsync(
            connection, schema, lockKey, [request], cancellationToken, inTransaction);
        return outcome.Conflict is null ? outcome.Appended[0] : throw outcome.Conflict;
    }

    private async Task RunGroupsAsync(string lockKey, Lane lane, List<Waiter> group)
    {
        for (; group.Count > 0; group = TakeNext(lockKey, lane))
        {
            // One statement cannot belong to several traces; it goes to the oldest waiter's
            // rather than to whichever caller happened to finish and start this group.
            Activity.Current = group[0].Activity;
            await RunGroupAsync(lockKey, group);
        }
    }

    private List<Waiter> TakeNext(string lockKey, Lane lane)
    {
        List<Waiter> group, alone;
        lock (_lanes)
        {
            (group, alone) = TakeGroup(lane.Waiting, w => w.Request, MaxAlone - lane.Alone);
            lane.Alone += alone.Count;
            if (group.Count == 0 && --lane.InFlight == 0)
                _lanes.Remove(lockKey);
        }

        foreach (var waiter in alone)
        {
            // Other callers' work, as below: it must not run in this one's context.
            using (ExecutionContext.SuppressFlow())
            {
                _ = Task.Run(async () =>
                {
                    await SendAloneAsync(lockKey, waiter);
                    lock (_lanes)
                        lane.Alone--;
                }, CancellationToken.None);
            }
        }

        return group;
    }

    /// <summary>
    /// Removes the next group from <paramref name="waiting"/>, oldest first, and with it the
    /// waiters whose boundary matches an event of that group, which have to be sent alone. At most
    /// <paramref name="maxAlone"/> of those: the next one ends the group and waits.
    /// </summary>
    internal static (List<T> Group, List<T> Alone) TakeGroup<T>(
        List<T> waiting, Func<T, AppendRequest> request, int maxAlone)
    {
        var group = new List<T>();
        var alone = new List<T>();
        var events = new List<IEventToPersist>();
        foreach (var candidate in waiting)
        {
            var next = request(candidate);
            if (group.Count == MaxRequests || (group.Count > 0 && events.Count + next.Events.Count > MaxEvents))
                break;

            if (next is { Query: { } query, ExpectedPosition: not null } && events.Any(e => Matches(query, e)))
            {
                if (alone.Count == maxAlone)
                    break;

                alone.Add(candidate);
                continue;
            }

            group.Add(candidate);
            events.AddRange(next.Events);
        }

        // Everything up to the limit went to one list or the other.
        waiting.RemoveRange(0, group.Count + alone.Count);
        return (group, alone);
    }

    /// <summary>Whether <paramref name="event"/>, once stored, would be inside the boundary.</summary>
    internal static bool Matches(DcbQuery query, IEventToPersist @event)
    {
        var type = query.Types.Any(t => t.Id == @event.EventType.Id);
        if (query.Tags.Count == 0 || (query.IntersectsTypesAndTags && !type))
            return type;

        var tags = query.RequiresAllTags
            ? query.Tags.All(t => @event.Tags.Contains(t))
            : query.Tags.Any(t => @event.Tags.Contains(t));
        return query.IntersectsTypesAndTags ? tags : type || tags;
    }

    private async Task RunGroupAsync(string lockKey, List<Waiter> group)
    {
        try
        {
            while (group.Count > 1)
            {
                AppendOutcome outcome;
                await using (var connection = await dataSource.OpenConnectionAsync())
                {
                    outcome = await PostgresBackendHelpers.AppendCoreAsync(
                        connection, schema, lockKey, group.ConvertAll(w => w.Request), CancellationToken.None);
                }

                if (outcome.Conflict is null)
                {
                    for (var i = 0; i < group.Count; i++)
                        group[i].TrySetResult(outcome.Appended[i]);
                    return;
                }

                group[outcome.ConflictIndex].TrySetException(outcome.Conflict);
                group.RemoveAt(outcome.ConflictIndex);
            }
        }
        catch (PostgresException)
        {
            // The server reported the error, so it rolled the group back and each can run again.
        }
        catch (Exception ex)
        {
            // A lost connection or a timeout: the group may have committed, so nothing is retried.
            foreach (var waiter in group)
                waiter.TrySetException(ex);
            return;
        }

        foreach (var waiter in group)
            await SendAloneAsync(lockKey, waiter);
    }

    private async Task SendAloneAsync(string lockKey, Waiter waiter)
    {
        Activity.Current = waiter.Activity;
        try
        {
            waiter.TrySetResult(await AppendAloneAsync(
                lockKey, waiter.Request, inTransaction: null, waiter.CancellationToken));
        }
        catch (Exception ex)
        {
            waiter.TrySetException(ex);
        }
    }
}
