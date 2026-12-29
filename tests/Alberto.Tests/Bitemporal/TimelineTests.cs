using System.Text.Json;
using Alberto.Bitemporal;
using Alberto.Commands;
using Alberto.InMemory;
using Alberto.Results;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Alberto.Tests.Bitemporal;

public sealed class TimelineTests
{
    [EventType("bitemporal-fund-created")]
    private sealed record FundCreated([property: Tag("fund")] Guid FundId, string Name) : IEvent;

    [EventType("bitemporal-fund-renamed")]
    private sealed record FundRenamed([property: Tag("fund")] Guid FundId, string Name, DateTimeOffset ValidFrom)
        : IEvent, IValidTime;

    private sealed record RenameFund(Guid FundId, string Name, DateTimeOffset ValidFrom);

    private sealed record FundState
    {
        public string? Name { get; init; }
    }

    private sealed class FundEvolver : Evolver<FundState>,
        IEvolve<FundState, FundCreated>,
        IEvolve<FundState, FundRenamed>
    {
        public FundState Apply(FundState state, FundCreated e) => state with { Name = e.Name };
        public FundState Apply(FundState state, FundRenamed e) => state with { Name = e.Name };
    }

    private static readonly DateTimeOffset Jan1 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Jan15 = new(2026, 1, 15, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Feb1 = new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Mar1 = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Pierrain's corner case: a correction discovered later, valid from before a rename that is
    // already known, fills the gap before that rename and does not override it.
    [Fact]
    public async Task A_late_correction_fills_the_gap_before_a_later_fact_without_overriding_it()
    {
        var f = new Fixture();
        var fund = Guid.NewGuid();
        await f.Append(new FundRenamed(fund, "First", Jan1));
        await f.Append(new FundRenamed(fund, "Official", Feb1));
        await f.Append(new FundRenamed(fund, "Patched", Jan15)); // recorded last

        var timeline = await f.Timelines.ReadAsync(Boundary(fund), new FundEvolver(), cancellationToken: Ct);

        Assert.Equal("First", timeline.At(Jan1).Name);
        Assert.Equal("Patched", timeline.At(Jan15).Name);
        Assert.Equal("Official", timeline.At(Mar1).Name);
        Assert.Equal("Official", timeline.Final.Name);
        Assert.Equal([Jan1, Jan15, Feb1], timeline.Phases.Select(p => p.ValidFrom));
        Assert.Equal([Jan15, Feb1, null], timeline.Phases.Select(p => p.ValidTo));
    }

    [Fact]
    public async Task Among_facts_valid_from_the_same_instant_the_later_recorded_one_wins()
    {
        var f = new Fixture();
        var fund = Guid.NewGuid();
        await f.Append(new FundRenamed(fund, "Typo", Jan1));
        await f.Append(new FundRenamed(fund, "Fixed", Jan1));

        var timeline = await f.Timelines.ReadAsync(Boundary(fund), new FundEvolver(), cancellationToken: Ct);

        Assert.Single(timeline.Phases);
        Assert.Equal("Fixed", timeline.At(Jan1).Name);
    }

    [Fact]
    public async Task Before_the_first_phase_the_timeline_holds_the_initial_state()
    {
        var f = new Fixture();
        var fund = Guid.NewGuid();
        await f.Append(new FundRenamed(fund, "First", Feb1));

        var timeline = await f.Timelines.ReadAsync(Boundary(fund), new FundEvolver(), cancellationToken: Ct);

        Assert.Null(timeline.At(Jan1).Name);
    }

    [Fact]
    public async Task A_known_at_cut_reproduces_what_was_known_then()
    {
        var f = new Fixture();
        var fund = Guid.NewGuid();
        var first = await f.Append(new FundRenamed(fund, "First", Jan1));
        await f.Append(new FundRenamed(fund, "Patched", Jan15));

        var then = await f.Timelines.ReadAsync(
            Boundary(fund), new FundEvolver(), KnownAt.Position(first), Ct);
        var now = await f.Timelines.ReadAsync(Boundary(fund), new FundEvolver(), cancellationToken: Ct);

        Assert.Equal("First", then.At(Mar1).Name);   // as we knew it
        Assert.Equal("Patched", now.At(Mar1).Name);  // as we should have known it
    }

    [Fact]
    public async Task A_known_at_time_cut_sees_only_what_was_recorded_by_then()
    {
        var f = new Fixture();
        var fund = Guid.NewGuid();
        await f.Append(new FundRenamed(fund, "First", Jan1));
        await Task.Delay(20, Ct);
        var between = DateTimeOffset.UtcNow;
        await Task.Delay(20, Ct);
        await f.Append(new FundRenamed(fund, "Patched", Jan15));

        var then = await f.Timelines.ReadAsync(Boundary(fund), new FundEvolver(), KnownAt.Time(between), Ct);

        Assert.Equal("First", then.At(Mar1).Name);
        Assert.Single(then.Phases);
    }

    [Fact]
    public void A_fact_says_whether_it_corrects_the_past_or_is_known_in_advance()
    {
        var fund = Guid.NewGuid();

        Assert.True(new FundRenamed(fund, "x", Jan1).IsRetroactive(recordedAt: Feb1));
        Assert.False(new FundRenamed(fund, "x", Jan1).IsFutureDated(recordedAt: Feb1));
        Assert.True(new FundRenamed(fund, "x", Mar1).IsFutureDated(recordedAt: Feb1));
        Assert.False(new FundRenamed(fund, "x", Feb1).IsRetroactive(recordedAt: Feb1));
    }

    [Fact]
    public async Task An_event_without_a_valid_time_is_valid_from_when_it_was_recorded()
    {
        var f = new Fixture();
        var fund = Guid.NewGuid();
        var before = DateTimeOffset.UtcNow.AddSeconds(-1);
        await f.Append(new FundCreated(fund, "Recorded"));

        var timeline = await f.Timelines.ReadAsync(Boundary(fund), new FundEvolver(), cancellationToken: Ct);

        Assert.Null(timeline.At(before.AddDays(-1)).Name);
        Assert.Equal("Recorded", timeline.At(DateTimeOffset.UtcNow.AddSeconds(1)).Name);
    }

    [Fact]
    public async Task A_future_dated_fact_is_in_the_final_state_but_not_yet_in_force()
    {
        var f = new Fixture();
        var fund = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await f.Append(new FundRenamed(fund, "Today", now.AddDays(-1)));
        await f.Append(new FundRenamed(fund, "Next month", now.AddDays(30)));

        var timeline = await f.Timelines.ReadAsync(Boundary(fund), new FundEvolver(), cancellationToken: Ct);

        Assert.Equal("Today", timeline.At(now).Name);
        Assert.Equal("Next month", timeline.Final.Name);
    }

    [Fact]
    public async Task LoadAsOf_hands_the_decider_the_timeline_and_commits_under_the_boundary()
    {
        var f = new Fixture();
        var fund = Guid.NewGuid();
        await f.Append(new FundRenamed(fund, "First", Jan1));

        var result = await f.Store
            .Handle(new RenameFund(fund, "Patched", Jan15))
            .LoadAsOf(f.Timelines, cmd => Boundary(cmd.FundId), new FundEvolver())
            .Decide((cmd, timeline) => timeline.At(cmd.ValidFrom).Name == cmd.Name
                ? Problem.Create("fund.unchanged", "Already has that name.")
                : Decision.Succeed(new FundRenamed(cmd.FundId, cmd.Name, cmd.ValidFrom)))
            .Commit(Ct);

        Assert.True(result.IsSuccess);
        var timeline = await f.Timelines.ReadAsync(Boundary(fund), new FundEvolver(), cancellationToken: Ct);
        Assert.Equal("Patched", timeline.At(Feb1).Name);
    }

    // The DCB check stays positional: a retroactive fact appended while deciding is a conflict like
    // any other, whatever its valid time.
    [Fact]
    public async Task LoadAsOf_conflicts_when_the_boundary_moves_after_the_load()
    {
        var f = new Fixture();
        var fund = Guid.NewGuid();
        await f.Append(new FundRenamed(fund, "First", Jan1));

        await Assert.ThrowsAsync<DcbConflictException>(() => f.Store
            .Handle(new RenameFund(fund, "Patched", Jan15))
            .LoadAsOf(f.Timelines, cmd => Boundary(cmd.FundId), new FundEvolver())
            .Decide((cmd, _) =>
            {
                f.Append(new FundRenamed(cmd.FundId, "Meanwhile", Jan1.AddDays(-30))).GetAwaiter().GetResult();
                return Decision.Succeed(new FundRenamed(cmd.FundId, cmd.Name, cmd.ValidFrom));
            })
            .Commit(Ct));
    }

    [Fact]
    public async Task WithBitemporal_registers_a_reader_under_the_module_key_only()
    {
        var services = new ServiceCollection();
        services.AddAlberto("funds", m => m
            .WithInMemory()
            .WithEvents(Registry())
            .WithBitemporal());
        services.AddAlberto("plain", m => m
            .WithInMemory()
            .WithEvents(Registry()));

        await using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredKeyedService<Timelines>("funds"));
        Assert.Null(scope.ServiceProvider.GetKeyedService<Timelines>("plain"));
    }

    private static DcbQuery Boundary(Guid fund) => DcbQuery.For("fund", fund.ToString());

    private static IEventTypeRegistry Registry() =>
        EventTypeRegistry.CreateBuilder()
            .Add(Info<FundCreated>(), e => [new("fund", e.FundId)])
            .Add(Info<FundRenamed>(), e => [new("fund", e.FundId)])
            .Build();

    private static System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> Info<T>() =>
        (System.Text.Json.Serialization.Metadata.JsonTypeInfo<T>)JsonSerializerOptions.Default.GetTypeInfo(typeof(T));

    private sealed class Fixture
    {
        private readonly EventStore _eventStore = new(new InMemoryEventStoreBackend());
        private readonly EventSerializer _serializer = EventSerializer.FromRegistry(Registry());

        public Fixture()
        {
            Timelines = new Timelines(_eventStore, _serializer);
            Store = new AlbertoStore(_eventStore, _serializer);
        }

        public Timelines Timelines { get; }
        public AlbertoStore Store { get; }

        public async Task<long> Append(IEvent @event)
        {
            var appended = await _eventStore.AppendAsync(
            [
                new EventToPersist
                {
                    EventType = _serializer.GetEventType(@event),
                    Tags = _serializer.ExtractTags(@event),
                    EventData = _serializer.Serialize(@event),
                }
            ], cancellationToken: CancellationToken.None);
            return appended.Single().GlobalPosition;
        }
    }
}
