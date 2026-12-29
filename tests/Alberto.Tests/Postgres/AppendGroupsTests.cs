using Alberto.Postgres;
using Alberto.Tests.Infrastructure;
using Npgsql;
using Xunit;

namespace Alberto.Tests.Postgres;

/// <summary>
/// Which waiting appends may share a transaction. The rule that matters is the one about
/// boundaries: an append must never be grouped behind events it would conflict with.
/// </summary>
public class AppendGroupSelectionTests
{
    private static readonly EventTag Order = new("order", "1");
    private static readonly EventTag Region = new("region", "eu");

    private static EventToPersist Event(string type, params EventTag[] tags) =>
        new() { EventType = new EventType(type), Tags = tags, EventData = "{}" };

    private static AppendRequest Request(DcbQuery? query = null, params EventToPersist[] events) =>
        new(null, [.. events.Length > 0 ? events : [Event("other")]], query, query is null ? null : 0);

    private static (List<AppendRequest> Group, List<AppendRequest> Alone) Take(
        List<AppendRequest> waiting, int maxAlone = 16) =>
        AppendGroups.TakeGroup(waiting, r => r, maxAlone);

    [Fact]
    public void An_append_whose_boundary_matches_an_earlier_one_is_sent_alone()
    {
        var writes = Request(events: Event("placed", Order));
        var dependent = Request(DcbQuery.ByTags(Order));
        var independent = Request(DcbQuery.ByTags(Region));
        List<AppendRequest> waiting = [writes, dependent, independent];

        var (group, alone) = Take(waiting);

        Assert.Equal([writes, independent], group);
        Assert.Equal([dependent], alone);
        Assert.Empty(waiting);
    }

    [Fact]
    public void Appends_over_the_limit_for_sending_alone_keep_waiting()
    {
        var writes = Request(events: Event("placed", Order));
        var first = Request(DcbQuery.ByTags(Order));
        var second = Request(DcbQuery.ByTags(Order));
        List<AppendRequest> waiting = [writes, first, second];

        var (group, alone) = Take(waiting, maxAlone: 1);

        Assert.Equal([writes], group);
        Assert.Equal([first], alone);
        Assert.Equal([second], waiting);
        Assert.Equal([second], Take(waiting, maxAlone: 0).Group);
    }

    [Fact]
    public void A_group_stops_at_the_event_limit_but_always_takes_the_first()
    {
        var huge = Request(events: [.. Enumerable.Range(0, 1500).Select(_ => Event("bulk"))]);
        var small = Request();
        List<AppendRequest> waiting = [huge, small];

        Assert.Equal([huge], Take(waiting).Group);
        Assert.Equal([small], waiting);
        Assert.Equal([small], Take(waiting).Group);
    }

    public static TheoryData<DcbQuery, bool> Boundaries => new()
    {
        { DcbQuery.ByTypes("placed"), true },
        { DcbQuery.ByTypes("shipped"), false },
        { DcbQuery.ByTags(Order), true },
        { DcbQuery.ByTags(new EventTag("order", "2")), false },
        { DcbQuery.ByTags(new EventTag("order", "2"), Order), true },
        { DcbQuery.ByAllTags(Order, Region), true },
        { DcbQuery.ByAllTags(Order, new EventTag("order", "2")), false },
        { DcbQuery.ByTags(Order).WithTypes("placed"), true },
        { DcbQuery.ByTags(Order).WithTypes("shipped"), false },
        { DcbQuery.ByTags(new EventTag("order", "2")).WithTypes("placed"), false },
        { DcbQuery.ByAllTags(Order, Region).WithTypes("placed"), true },
        { DcbQuery.ByTags(Order).WithTypes("shipped").AsUnion(), true },
        { DcbQuery.ByTags(new EventTag("order", "2")).WithTypes("placed").AsUnion(), true },
        { DcbQuery.ByTags(new EventTag("order", "2")).WithTypes("shipped").AsUnion(), false },
    };

    [Theory]
    [MemberData(nameof(Boundaries))]
    public void Matches_agrees_with_the_boundary(DcbQuery query, bool expected) =>
        Assert.Equal(expected, AppendGroups.Matches(query, Event("placed", Order, Region)));
}

/// <summary>
/// Groups against Postgres. Each test holds the store's append lock from another connection, so the
/// first two appends block on the server and everything started after them is one waiting group.
/// </summary>
[Trait("Category", "Integration")]
public sealed class AppendGroupsTests(SingleTenantPostgresFixture fixture)
    : IClassFixture<SingleTenantPostgresFixture>
{
    private readonly PostgresEventStoreBackend _backend = new(fixture.DataSource);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EventTag Fresh() => new("group", Guid.NewGuid().ToString());

    private static EventToPersist Event(EventTag tag, Guid? id = null) => new()
    {
        Id = id ?? Guid.CreateVersion7(),
        EventType = new EventType("grouped"),
        Tags = [tag],
        EventData = "{}",
    };

    private Task<IReadOnlyCollection<IEventEnvelope>> Append(
        EventToPersist @event, DcbQuery? query = null, long? expected = null, CancellationToken ct = default) =>
        _backend.AppendAsync([@event], query, expected, ct);

    /// <summary>Starts the appends while the lock is held, then lets them all go.</summary>
    private async Task<Task<IReadOnlyCollection<IEventEnvelope>>[]> RunGrouped(
        Func<Task<IReadOnlyCollection<IEventEnvelope>>[]> start, Action? whileWaiting = null, Func<Task>? inFront = null)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await PostgresBackendHelpers.AcquireAppendLockAsync(connection, transaction, "alberto-append:", Ct);

        inFront ??= () => Append(Event(Fresh()));
        Task[] ahead = [inFront(), inFront()];
        var grouped = start();
        whileWaiting?.Invoke();
        await transaction.RollbackAsync(Ct);

        await Task.WhenAll(ahead);
        await Task.WhenAll(grouped).ContinueWith(_ => { }, Ct);
        return grouped;
    }

    private async Task<string> TransactionOf(Guid eventId)
    {
        await using var cmd = fixture.DataSource.CreateCommand("SELECT xmin::text FROM alberto_events WHERE event_id = @id");
        cmd.Parameters.AddWithValue("id", eventId);
        return (string)(await cmd.ExecuteScalarAsync(Ct))!;
    }

    [Fact]
    public async Task Waiting_appends_commit_in_one_transaction_and_each_gets_its_own_events()
    {
        var events = Enumerable.Range(0, 10).Select(_ => Event(Fresh())).ToArray();

        var results = await RunGrouped(() => [.. events.Select(e => Append(e))]);

        for (var i = 0; i < events.Length; i++)
            Assert.Equal(events[i].Id, Assert.Single(await results[i]).Id);
        Assert.Single((await Task.WhenAll(events.Select(e => TransactionOf(e.Id)))).Distinct());
    }

    [Fact]
    public async Task A_conflict_fails_only_its_own_append_and_names_a_committed_event()
    {
        var (busy, free) = (Fresh(), Fresh());
        var committed = (await Append(Event(busy))).Single().GlobalPosition;
        var (stale, first, second) = (Event(busy), Event(free), Event(free));

        var results = await RunGrouped(() =>
        [
            Append(first, DcbQuery.ByTags(free), 0),
            Append(stale, DcbQuery.ByTags(busy), 0),
            // Its boundary matches `first`, so it goes out in the other transaction. Either may win.
            Append(second, DcbQuery.ByTags(free), 0),
        ]);

        Assert.Equal(committed, (await Assert.ThrowsAsync<DcbConflictException>(() => results[1])).ConflictingPosition);
        var stored = Assert.Single(await _backend.ReadAsync(DcbQuery.ByTags(free), 0, 10, Ct));
        var (winner, loser) = stored.Id == first.Id ? (results[0], results[2]) : (results[2], results[0]);
        Assert.Equal(stored.Id, Assert.Single(await winner).Id);
        Assert.Equal(stored.GlobalPosition,
            (await Assert.ThrowsAsync<DcbConflictException>(() => loser)).ConflictingPosition);
    }

    [Fact]
    public async Task An_error_in_one_append_does_not_reach_the_others()
    {
        var tag = Fresh();
        var duplicate = Event(tag);
        await Append(duplicate);

        var results = await RunGrouped(() => [Append(Event(tag)), Append(Event(tag, duplicate.Id)), Append(Event(tag))]);

        Assert.Single(await results[0]);
        Assert.Equal(PostgresErrorCodes.UniqueViolation,
            (await Assert.ThrowsAsync<PostgresException>(() => results[1])).SqlState);
        Assert.Single(await results[2]);
        Assert.Equal(3, (await _backend.ReadAsync(DcbQuery.ByTags(tag), 0, 10, Ct)).Count);
    }

    [Fact]
    public async Task A_payload_that_is_not_json_fails_its_own_append_only()
    {
        var tag = Fresh();
        var broken = new EventToPersist { EventType = new EventType("grouped"), Tags = [tag], EventData = "{" };

        var results = await RunGrouped(() => [Append(Event(tag)), Append(broken), Append(Event(tag))]);

        await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(() => results[1]);
        Assert.Equal(2, (await _backend.ReadAsync(DcbQuery.ByTags(tag), 0, 10, Ct)).Count);
    }

    [Fact]
    public async Task An_append_cancelled_while_waiting_is_never_sent()
    {
        var tag = Fresh();
        using var cancel = new CancellationTokenSource();

        var results = await RunGrouped(() => [Append(Event(tag), ct: cancel.Token), Append(Event(tag))], cancel.Cancel);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => results[0]);
        Assert.Single(await _backend.ReadAsync(DcbQuery.ByTags(tag), 0, 10, Ct));
    }

    [Fact]
    public async Task Cancelling_an_append_that_was_already_sent_reports_what_became_of_it()
    {
        var tag = Fresh();
        using var cancelAhead = new CancellationTokenSource();
        using var cancel = new CancellationTokenSource();
        await using var connection = await fixture.DataSource.OpenConnectionAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await PostgresBackendHelpers.AcquireAppendLockAsync(connection, transaction, "alberto-append:", Ct);

        var ahead = Append(Event(Fresh()), ct: cancelAhead.Token);
        var alsoAhead = Append(Event(Fresh()));
        var cancelled = Append(Event(tag), ct: cancel.Token);
        var other = Append(Event(tag));

        // Giving up its place sends the two that wait as a group, which then blocks on the lock.
        await cancelAhead.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ahead);
        await cancel.CancelAsync();
        await transaction.RollbackAsync(Ct);

        Assert.Single(await cancelled);
        await Task.WhenAll(alsoAhead, other);
        Assert.Equal(2, (await _backend.ReadAsync(DcbQuery.ByTags(tag), 0, 10, Ct)).Count);
    }

    [Fact]
    public async Task Appends_never_end_up_in_another_callers_transaction_scope()
    {
        var tag = Fresh();

        var results = await RunGrouped(
            () => [Append(Event(tag)), Append(Event(tag)), Append(Event(tag)), Append(Event(tag))],
            inFront: async () =>
            {
                // Never completed, so everything enlisted in it is rolled back.
                using var scope = new System.Transactions.TransactionScope(
                    System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
                await Append(Event(tag));
                // Still open while the waiting appends are sent, which is when they could join it.
                await Task.Delay(500, Ct);
            });

        await Task.WhenAll(results);
        Assert.Equal(4, (await _backend.ReadAsync(DcbQuery.ByTags(tag), 0, 10, Ct)).Count);
    }

    /// <summary>
    /// The guarantee itself, under contention: an accepted append has no event of its boundary
    /// between the position it decided on and its own.
    /// </summary>
    [Fact]
    public async Task Concurrent_writers_never_get_past_a_boundary_that_moved()
    {
        var tags = Enumerable.Range(0, 4).Select(_ => Fresh()).ToArray();
        var accepted = new System.Collections.Concurrent.ConcurrentBag<(EventTag Tag, long Expected, long Position)>();

        await Task.WhenAll(Enumerable.Range(0, 24).Select(writer => Task.Run(async () =>
        {
            for (var i = 0; i < 20; i++)
            {
                var tag = tags[(writer + i) % tags.Length];
                var boundary = DcbQuery.ByTags(tag);
                var read = await _backend.ReadAsync(boundary, 0, 1000, Ct);
                var expected = read.Count == 0 ? 0 : read.Max(e => e.GlobalPosition);
                try
                {
                    var written = await Append(Event(tag), boundary, expected);
                    accepted.Add((tag, expected, written.Single().GlobalPosition));
                }
                catch (DcbConflictException)
                {
                }
            }
        }, Ct)));

        foreach (var tag in tags)
        {
            var stored = (await _backend.ReadAsync(DcbQuery.ByTags(tag), 0, 1000, Ct)).Select(e => e.GlobalPosition).ToList();
            var mine = accepted.Where(a => a.Tag == tag).OrderBy(a => a.Position).ToList();
            Assert.Equal(stored, mine.Select(a => a.Position));
            // Each accepted append decided on exactly the event before it.
            Assert.Equal([0, .. stored.SkipLast(1)], mine.Select(a => a.Expected));
        }
    }
}
