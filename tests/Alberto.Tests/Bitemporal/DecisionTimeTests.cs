using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Alberto.Bitemporal;
using Alberto.Commands;
using Alberto.InMemory;
using Alberto.Projections;
using Alberto.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Alberto.Tests.Bitemporal;

public sealed class DecisionTimeTests
{
    [EventType("bitemporal-decision-rate-decided")]
    private sealed record RateDecided(Guid PlanId, string Rate, DateTimeOffset ValidFrom, DateTimeOffset DecidedAt)
        : IEvent, IValidTime, IDecisionTime;

    // No decision time: decided when it was recorded, i.e. now, after every RateDecided below.
    [EventType("bitemporal-decision-rate-set")]
    private sealed record RateSet(Guid PlanId, string Rate, DateTimeOffset ValidFrom) : IEvent, IValidTime;

    private sealed record RateState
    {
        public string Applied { get; init; } = "";
    }

    private sealed class RateEvolver : Evolver<RateState>,
        IEvolve<RateState, RateDecided>,
        IEvolve<RateState, RateSet>
    {
        public RateState Apply(RateState state, RateDecided e) => state with { Applied = state.Applied + e.Rate };
        public RateState Apply(RateState state, RateSet e) => state with { Applied = state.Applied + e.Rate };
    }

    private static readonly DateTimeOffset Jan1 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset DecidedJan = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset DecidedFeb = new(2020, 2, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset DecidedMar = new(2020, 3, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly TimelineProjectionDeclaration<RateState> Declaration =
        DeclareTimelineProjection.For<RateState>("rate-timelines")
            .Evolver(new RateEvolver())
            .On<RateDecided>(e => e.PlanId.ToString())
            .On<RateSet>(e => e.PlanId.ToString())
            .Build();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task By_default_facts_valid_from_the_same_instant_apply_in_recorded_order()
    {
        var plan = Guid.NewGuid();
        await using var harness = await StartAsync(tieBreakByDecisionTime: false);
        await AppendMixedAsync(harness, plan);

        var timeline = await ReadAsync(harness, plan);

        Assert.Equal("ABC", timeline.Final.Applied);
    }

    [Fact]
    public async Task Tie_broken_by_decision_time_the_later_decided_fact_wins_even_when_some_have_none()
    {
        // A decided in March, B none (decided when recorded: now), C decided in January.
        // By position the order is A B C; by decision it is C A B. A comparer that only used
        // decision time when both facts had one would cycle here.
        var plan = Guid.NewGuid();
        await using var harness = await StartAsync(tieBreakByDecisionTime: true);
        await AppendMixedAsync(harness, plan);

        var timeline = await ReadAsync(harness, plan);

        Assert.Equal("CAB", timeline.Final.Applied);
        Assert.Single(timeline.Phases);
    }

    [Fact]
    public async Task The_stored_timeline_folds_with_the_same_tie_break_as_a_fresh_read()
    {
        var plan = Guid.NewGuid();
        await using var harness = await StartAsync(tieBreakByDecisionTime: true);
        await AppendMixedAsync(harness, plan);
        await harness.WaitForQuiescenceAsync(cancellationToken: Ct);

        var read = await ReadAsync(harness, plan);
        var stored = await harness.Services
            .GetRequiredKeyedService<Func<string?, IStateStore<TimelineDocument<RateState>>>>(
                $"rates:{Declaration.ProcessorId}")(null)
            .LoadTimelineAsync(plan.ToString(), Ct);

        Assert.Equal(read.Phases, stored.Phases);
    }

    [Fact]
    public async Task A_decided_cut_sees_only_what_had_been_decided_by_then_however_late_it_was_entered()
    {
        var plan = Guid.NewGuid();
        await using var harness = await StartAsync(tieBreakByDecisionTime: true);
        await AppendMixedAsync(harness, plan);

        var timeline = await ReadAsync(harness, plan, KnownAt.Decided(DecidedFeb));

        Assert.Equal("C", timeline.Final.Applied);
    }

    private static async Task AppendMixedAsync(AlbertoTestHarness harness, Guid plan)
    {
        await harness.AppendAsync(new RateDecided(plan, "A", Jan1, DecidedMar), Tags(plan), cancellationToken: Ct);
        await harness.AppendAsync(new RateSet(plan, "B", Jan1), Tags(plan), cancellationToken: Ct);
        await harness.AppendAsync(new RateDecided(plan, "C", Jan1, DecidedJan), Tags(plan), cancellationToken: Ct);
    }

    private static async Task<Timeline<RateState>> ReadAsync(AlbertoTestHarness harness, Guid plan, KnownAt knownAt = default)
    {
        await using var scope = harness.Services.CreateAsyncScope();
        var timelines = scope.ServiceProvider.GetRequiredKeyedService<Timelines>("rates");
        return await timelines.ReadAsync(
            DcbQuery.For("plan", plan.ToString()),
            new RateEvolver(),
            knownAt,
            Ct);
    }

    private static Task<AlbertoTestHarness> StartAsync(bool tieBreakByDecisionTime)
    {
        var stores = new ConcurrentDictionary<string, InMemoryStateStore<TimelineDocument<RateState>>>();
        return AlbertoTestHarness.StartAsync(
            "rates",
            module => module
                .WithInMemory()
                .WithEvents(Registry())
                .WithBitemporal(b =>
                {
                    if (tieBreakByDecisionTime)
                        b.TieBreakByDecisionTime();
                })
                .AddTimelineProjection(Declaration, _ => tenant => stores.GetOrAdd(tenant ?? "", _ => new())),
            cancellationToken: Ct);
    }

    private static EventTag[] Tags(Guid plan) => [new("plan", plan.ToString())];

    private static IEventTypeRegistry Registry() =>
        EventTypeRegistry.CreateBuilder()
            .Add(Info<RateDecided>(), e => [new("plan", e.PlanId)])
            .Add(Info<RateSet>(), e => [new("plan", e.PlanId)])
            .Build();

    private static JsonTypeInfo<T> Info<T>() =>
        (JsonTypeInfo<T>)JsonSerializerOptions.Default.GetTypeInfo(typeof(T));
}
