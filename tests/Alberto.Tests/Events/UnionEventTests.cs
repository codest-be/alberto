#if NET11_0_OR_GREATER
using Alberto.InMemory;
using Alberto.Messaging;
using Alberto.Projections;
using Alberto.Results;
using Alberto.Subscriptions;
using Alberto.Testing;
using Xunit;

namespace Alberto.Tests.Events;

[EventType("union-test-placed")]
public sealed record UnionPlaced([property: Tag("union-order")] string OrderId) : IEvent;

[EventType("union-test-shipped")]
public sealed record UnionShipped([property: Tag("union-order")] string OrderId) : IEvent;

public union UnionOrderEvent(UnionPlaced, UnionShipped) : IEvent;

public union UnionWithStranger(UnionPlaced, string) : IEvent;

public sealed record UnionOrder
{
    public string Log { get; init; } = "";
}

// Dispatched by reflection.
public class ReflectedUnionEvolver : Evolver<UnionOrder>, IEvolve<UnionOrder, UnionOrderEvent>
{
    public UnionOrder Apply(UnionOrder state, UnionOrderEvent @event) => state with
    {
        Log = state.Log + @event switch { UnionPlaced => "P", UnionShipped => "S" }
    };
}

// The table the source generator writes for a partial evolver, by hand: the generator does not run
// over this project. It names the union as the event type, and the dispatcher expands it.
public class GeneratedUnionEvolver : ReflectedUnionEvolver, IGeneratedEvolver<UnionOrder>
{
    Type IGeneratedEvolver<UnionOrder>.GeneratedFor => typeof(GeneratedUnionEvolver);

    IReadOnlyList<(Type EventType, Func<UnionOrder, object, UnionOrder> Apply)> IGeneratedEvolver<UnionOrder>.EvolveTable() =>
        [(typeof(UnionOrderEvent), (state, e) => Apply(state, (UnionOrderEvent)e))];
}

public class OverlappingUnionEvolver : Evolver<UnionOrder>,
    IEvolve<UnionOrder, UnionOrderEvent>,
    IEvolve<UnionOrder, UnionPlaced>
{
    public UnionOrder Apply(UnionOrder state, UnionOrderEvent @event) => state;
    public UnionOrder Apply(UnionOrder state, UnionPlaced @event) => state;
}

public class UnionEventTests
{
    private static readonly UnionOrderEvent Placed = new UnionPlaced("1");
    private static readonly UnionOrderEvent Shipped = new UnionShipped("1");

    private static readonly EventSerializer Serializer = EventSerializer.FromRegistry(
        new Dictionary<string, Type>
        {
            ["union-test-placed"] = typeof(UnionPlaced),
            ["union-test-shipped"] = typeof(UnionShipped),
        });

    private static readonly ProjectionDeclaration<UnionOrder> Projection =
        DeclareProjection.For<UnionOrder>("union-orders")
            .On<UnionOrderEvent>(
                id: e => e switch { UnionPlaced p => p.OrderId, UnionShipped s => s.OrderId },
                apply: (state, e, _) => state with { Log = state.Log + (e is UnionPlaced ? "P" : "S") })
            .Build();

    [Fact]
    public void Decision_CarriesTheCase()
    {
        Assert.IsType<UnionPlaced>(Assert.Single(Decision.Succeed(Placed).Events));
        Assert.IsType<UnionPlaced>(Assert.Single(Decision<int>.Succeed(1, Placed).Events));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Evolver_FoldsCasesIntoAUnionHandler(bool generated)
    {
        Evolver<UnionOrder> evolver = generated ? new GeneratedUnionEvolver() : new ReflectedUnionEvolver();
        Assert.Equal(generated, evolver is IGeneratedEvolver<UnionOrder>);

        var state = evolver.Evolve(new UnionOrder(), new UnionPlaced("1"));
        state = evolver.Evolve(state, (IEvent)Shipped);
#pragma warning disable IL2026, IL3050 // raw envelopes, reflection JSON
        state = evolver.Reconstitute([TestEnvelope(Shipped)], state);
#pragma warning restore IL2026, IL3050

        Assert.Equal("PSS", state.Log);
        Assert.Equal(["union-test-placed", "union-test-shipped"], evolver.HandledEventTypes.Order());
    }

    [Fact]
    public void Evolver_RejectsACaseHandledTwice() =>
        Assert.Throws<InvalidOperationException>(() => new OverlappingUnionEvolver());

    [Fact]
    public void Spec_AcceptsUnionsAndMatchesThem() =>
        Spec.For(new ReflectedUnionEvolver())
            .Given(Placed)
            .When(_ => Decision.Succeed(Shipped))
            .ThenEmits<UnionOrderEvent>(e => e is UnionShipped)
            .ThenEmitsOnly<UnionShipped>()
            .ThenState(s => Assert.Equal("PS", s.Log));

    [Fact]
    public void ProjectionSpec_RunsAUnionHandler() =>
        ProjectionSpec.For(Projection)
            .Given(new UnionPlaced("1"))
            .When(Shipped)
            .ThenDocument("1", d => Assert.Equal("PS", d.Log));

    [Fact]
    public void Projection_ReadsAnEnvelopeIntoTheUnion()
    {
        var envelope = TestEnvelope(Shipped);

        Assert.Equal("1", Projection.GetDocumentId(envelope, Serializer));
        Assert.Equal("1", Projection.GetDocumentId(envelope));
        Assert.True(Projection.Handles(Placed));
        Assert.Equal("1", Projection.GetDocumentId(Placed));
    }

    [Fact]
    public void Projection_RejectsACaseRegisteredTwice() =>
        Assert.Throws<InvalidOperationException>(() => DeclareProjection.For<UnionOrder>("twice")
            .On<UnionOrderEvent>(_ => "1", (s, _, _) => s)
            .On<UnionPlaced>(_ => "1", (s, _, _) => s));

    [Fact]
    public async Task Reactor_HandlesEveryCaseAsTheUnion()
    {
        var seen = new List<string>();
        var reactor = new FunctionalReactor<UnionOrderEvent>("r", (e, _, _) =>
        {
            seen.Add(e switch { UnionPlaced => "P", UnionShipped => "S" });
            return Task.CompletedTask;
        }, serializer: Serializer);

        await reactor.ProcessBatchAsync([TestEnvelope(Placed), TestEnvelope(Shipped)], TestContext.Current.CancellationToken);

        Assert.Equal(["P", "S"], seen);
        Assert.Equal(2, reactor.HandledEventTypes.Count);

        var builder = new ReactorBuilder<object>().On<UnionOrderEvent>((_, _, _) => Task.CompletedTask);
        Assert.Equal(2, builder.Handlers.Count);
    }

    [Fact]
    public void MessagingAndQueries_ExpandAUnionToItsCases()
    {
        var registry = new MessageMappingRegistry(null);
        registry.Map<UnionOrderEvent>((_, _, _) => ValueTask.FromResult<ExternalMessage?>(null));

        Assert.Equal(["union-test-placed", "union-test-shipped"], registry.MappedEventTypes.Order());
        Assert.Equal(
            ["union-test-placed", "union-test-shipped"],
            DcbQuery.For("union-order", "1").WithType<UnionOrderEvent>().Types.Select(t => t.Id).Order());
    }

    [Fact]
    public async Task Append_StoresTheCase()
    {
        var store = new EventStore(new InMemoryEventStoreBackend());
        var tags = Serializer.ExtractTags(Placed);

        await store.AppendAsync(
            [
                new EventToPersist
                {
                    EventType = Serializer.GetEventType(Placed),
                    Tags = tags,
                    EventData = Serializer.Serialize(Placed),
                },
                TestEvents.NewEvent(Shipped),
            ],
            cancellationToken: TestContext.Current.CancellationToken);

        var stored = await store.StreamAllAsync(cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["union-test-placed", "union-test-shipped"], stored.Select(e => e.EventType.Id));
        Assert.All(stored, e => Assert.Contains("\"OrderId\":\"1\"", e.EventData));
        Assert.Contains(tags, t => t.ToString() == "union-order:1");
    }

    [Fact]
    public void EmptyUnion_IsRejected() =>
        Assert.Contains("holds no value",
            Assert.Throws<InvalidOperationException>(() => Decision.Succeed(default(UnionOrderEvent))).Message);

    [Fact]
    public void CaseThatIsNotAnEvent_IsRejected()
    {
        Assert.Throws<InvalidOperationException>(() => Decision.Succeed((UnionWithStranger)"nope"));
        Assert.Throws<InvalidOperationException>(() => DcbQuery.For("a", "1").WithType<UnionWithStranger>());
    }

    private static IEventEnvelope TestEnvelope(UnionOrderEvent @event) => new EventEnvelope
    {
        GlobalPosition = 1,
        Id = Guid.CreateVersion7(),
        EventType = Serializer.GetEventType(@event),
        EventData = Serializer.Serialize(@event),
        Tags = [],
        Metadata = new Dictionary<string, string>(),
        CreatedAt = DateTimeOffset.UnixEpoch,
    };
}
#endif
