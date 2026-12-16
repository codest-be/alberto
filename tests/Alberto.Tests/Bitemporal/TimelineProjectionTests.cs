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

public sealed class TimelineProjectionTests
{
    [EventType("bitemporal-projection-salary-set")]
    private sealed record SalarySet(Guid EmployeeId, decimal Amount, DateTimeOffset ValidFrom) : IEvent, IValidTime;

    [EventType("bitemporal-projection-employee-hired")]
    private sealed record EmployeeHired(Guid EmployeeId) : IEvent;

    private sealed record SalaryState
    {
        public decimal Amount { get; init; }
        public bool Hired { get; init; }
    }

    private sealed class SalaryEvolver : Evolver<SalaryState>,
        IEvolve<SalaryState, SalarySet>,
        IEvolve<SalaryState, EmployeeHired>
    {
        public SalaryState Apply(SalaryState state, SalarySet e) => state with { Amount = e.Amount };
        public SalaryState Apply(SalaryState state, EmployeeHired e) => state with { Hired = true };
    }

    private static readonly TimelineProjectionDeclaration<SalaryState> Declaration =
        DeclareTimelineProjection.For<SalaryState>("salary-timelines")
            .Evolver(new SalaryEvolver())
            .On<SalarySet>(e => e.EmployeeId.ToString())
            .On<EmployeeHired>(e => e.EmployeeId.ToString())
            .Build();

    private static readonly DateTimeOffset Jan1 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Jan15 = new(2026, 1, 15, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Feb1 = new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Mar1 = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_correction_recorded_late_is_folded_into_its_place_in_the_stored_timeline()
    {
        var employee = Guid.NewGuid();
        await using var harness = await StartAsync(m => m);

        await harness.AppendAsync(new SalarySet(employee, 5000m, Jan1), cancellationToken: Ct);
        await harness.AppendAsync(new SalarySet(employee, 6000m, Feb1), cancellationToken: Ct);
        await harness.AppendAsync(new SalarySet(employee, 5500m, Jan15), cancellationToken: Ct); // recorded last
        await harness.WaitForQuiescenceAsync(cancellationToken: Ct);

        var timeline = await Reader(harness)(null).LoadTimelineAsync(employee.ToString(), Ct);

        Assert.Equal(5000m, timeline.At(Jan1).Amount);
        Assert.Equal(5500m, timeline.At(Jan15.AddDays(5)).Amount);
        Assert.Equal(6000m, timeline.At(Mar1).Amount);
        Assert.Equal(3, timeline.Phases.Count);
    }

    [Fact]
    public async Task A_future_dated_fact_is_stored_now_and_in_force_only_from_its_valid_time()
    {
        var employee = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await using var harness = await StartAsync(m => m);

        await harness.AppendAsync(new SalarySet(employee, 5000m, now.AddDays(-10)), cancellationToken: Ct);
        await harness.AppendAsync(new SalarySet(employee, 7000m, now.AddDays(20)), cancellationToken: Ct);
        await harness.WaitForQuiescenceAsync(cancellationToken: Ct);

        var timeline = await Reader(harness)(null).LoadTimelineAsync(employee.ToString(), Ct);

        Assert.Equal(5000m, timeline.At(now).Amount);
        Assert.Equal(7000m, timeline.At(now.AddDays(21)).Amount);
    }

    [Fact]
    public async Task An_event_without_a_valid_time_takes_effect_when_it_was_recorded()
    {
        var employee = Guid.NewGuid();
        await using var harness = await StartAsync(m => m);

        await harness.AppendAsync(new EmployeeHired(employee), cancellationToken: Ct);
        await harness.WaitForQuiescenceAsync(cancellationToken: Ct);

        var timeline = await Reader(harness)(null).LoadTimelineAsync(employee.ToString(), Ct);

        Assert.False(timeline.At(DateTimeOffset.UtcNow.AddDays(-1)).Hired);
        Assert.True(timeline.At(DateTimeOffset.UtcNow.AddSeconds(1)).Hired);
    }

    [Fact]
    public async Task A_key_with_no_document_reads_as_an_empty_timeline()
    {
        await using var harness = await StartAsync(m => m);

        var timeline = await Reader(harness)(null).LoadTimelineAsync(Guid.NewGuid().ToString(), Ct);

        Assert.Empty(timeline.Phases);
        Assert.Equal(0m, timeline.At(Mar1).Amount);
    }

    [Fact]
    public void Delivering_the_same_event_twice_leaves_the_document_as_it_was()
    {
        var projection = Declaration.ToProjection(EventSerializer.FromRegistry(Registry()));
        var raised = new SalarySet(Guid.NewGuid(), 5000m, Jan1);
        var context = new ProjectionContext
        {
            EventId = Guid.NewGuid(),
            Position = 7,
            Timestamp = Jan1,
            Metadata = new Dictionary<string, string>(),
        };

        var once = Assert.IsType<ProjectionResult<TimelineDocument<SalaryState>>.Set>(
            projection.Apply(new TimelineDocument<SalaryState>(), raised, context));
        var twice = projection.Apply(once.State, raised, context);

        Assert.Single(once.State.Facts);
        Assert.IsType<ProjectionResult<TimelineDocument<SalaryState>>.Unchanged>(twice);
    }

    [Fact]
    public void A_refold_reads_valid_time_from_the_payload_not_from_what_was_stored()
    {
        // Stands for an upcaster added after the fact was stored: the stored valid time says Feb1,
        // the payload as read now says Jan1. A fresh read sees Jan1, so the projection must too.
        var serializer = EventSerializer.FromRegistry(Registry());
        var projection = Declaration.ToProjection(serializer);
        var employee = Guid.NewGuid();
        var stale = new TimelineDocument<SalaryState>
        {
            Facts =
            [
                new TimelineFact(1, Feb1, Jan1, "bitemporal-projection-salary-set", 1,
                    serializer.Serialize(new SalarySet(employee, 5000m, Jan1))),
            ],
        };
        var context = new ProjectionContext
        {
            EventId = Guid.NewGuid(),
            Position = 2,
            Timestamp = Mar1,
            Metadata = new Dictionary<string, string>(),
        };

        var result = Assert.IsType<ProjectionResult<TimelineDocument<SalaryState>>.Set>(
            projection.Apply(stale, new SalarySet(employee, 6000m, Mar1), context));

        Assert.Equal(5000m, result.State.ToTimeline().At(Jan15).Amount);
    }

    [Fact]
    public async Task Each_tenant_gets_its_own_timeline_from_the_ordinary_per_tenant_stores()
    {
        var employee = Guid.NewGuid();
        await using var harness = await StartAsync(m => m.WithTenancy());

        await harness.AppendAsync(new SalarySet(employee, 5000m, Jan1), tenantId: "acme", cancellationToken: Ct);
        await harness.AppendAsync(new SalarySet(employee, 9000m, Jan1), tenantId: "globex", cancellationToken: Ct);
        await harness.WaitForQuiescenceAsync(cancellationToken: Ct);

        var reader = Reader(harness);
        Assert.Equal(5000m, (await reader("acme").LoadTimelineAsync(employee.ToString(), Ct)).At(Mar1).Amount);
        Assert.Equal(9000m, (await reader("globex").LoadTimelineAsync(employee.ToString(), Ct)).At(Mar1).Amount);
    }

    private static Task<AlbertoTestHarness> StartAsync(Func<AlbertoModuleBuilder, AlbertoModuleBuilder> configure)
    {
        var stores = new ConcurrentDictionary<string, InMemoryStateStore<TimelineDocument<SalaryState>>>();
        return AlbertoTestHarness.StartAsync(
            "payroll",
            module => configure(module
                .WithInMemory()
                .WithEvents(Registry())
                .AddTimelineProjection(Declaration, _ => tenant => stores.GetOrAdd(tenant ?? "", _ => new()))),
            cancellationToken: Ct);
    }

    private static Func<string?, IStateStore<TimelineDocument<SalaryState>>> Reader(AlbertoTestHarness harness) =>
        harness.Services.GetRequiredKeyedService<Func<string?, IStateStore<TimelineDocument<SalaryState>>>>(
            $"payroll:{Declaration.ProcessorId}");

    private static IEventTypeRegistry Registry() =>
        EventTypeRegistry.CreateBuilder()
            .Add(Info<SalarySet>(), e => [new("employee", e.EmployeeId)])
            .Add(Info<EmployeeHired>(), e => [new("employee", e.EmployeeId)])
            .Build();

    private static JsonTypeInfo<T> Info<T>() =>
        (JsonTypeInfo<T>)JsonSerializerOptions.Default.GetTypeInfo(typeof(T));
}
