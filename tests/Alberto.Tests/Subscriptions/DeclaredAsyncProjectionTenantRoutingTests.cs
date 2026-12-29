using System.Collections.Concurrent;
using System.Text.Json;
using Alberto.Postgres;
using Alberto.Projections;
using Npgsql;
using Xunit;

namespace Alberto.Tests.Subscriptions;

/// <summary>
/// A projection is one processor, but a store's tenancy is fixed when the store is built —
/// and the control loop hands one processor every tenant's events. These tests pin the
/// resolution: <see cref="DeclaredAsyncProjection{TState}"/> builds one store per tenant from
/// the factory it was given, and routes each event to the store for the tenant that event
/// carries.
///
/// <para>
/// Before this, a projection held a single store built once, so a tenant-enabled module's
/// projection had to be registered either with one tenant hard-coded (wrong for every other
/// tenant) or with none at all (a write that fails on a tenant-keyed table). Both were
/// reachable by writing perfectly ordinary registration code; neither was a compile error.
/// </para>
/// </summary>
public class DeclaredAsyncProjectionTenantRoutingTests
{
    [EventType("routing-order-created")]
    public record OrderCreated(Guid OrderId, decimal Amount) : IEvent;

    public record OrderSummary
    {
        public Guid OrderId { get; init; }
        public decimal Amount { get; init; }
    }

    private static ProjectionDeclaration<OrderSummary> Declaration() =>
        DeclareProjection.For<OrderSummary>("tenant-routing-v1")
            .On<OrderCreated>(
                id: e => e.OrderId.ToString(),
                apply: (state, e, ctx) => new OrderSummary
                {
                    OrderId = e.OrderId,
                    Amount = state.Amount + e.Amount,
                })
            .Build();

    /// <summary>
    /// Records which tenant each store was built for so a test can assert both what a store
    /// holds and how many were built.
    /// </summary>
    private sealed class RecordingStoreFactory
    {
        public ConcurrentDictionary<string, RecordingStore> Stores { get; } = new();
        public List<string?> Requests { get; } = [];

        public const string NullTenant = "<null>";

        public IStateStore<OrderSummary> Create(string? tenantId)
        {
            Requests.Add(tenantId);
            var store = new RecordingStore();
            Stores[tenantId ?? NullTenant] = store;
            return store;
        }

        public RecordingStore For(string? tenantId) => Stores[tenantId ?? NullTenant];
    }

    private class RecordingStore : IStateStore<OrderSummary>, IAsyncDisposable
    {
        private readonly Dictionary<string, OrderSummary> _store = new();

        public IReadOnlyDictionary<string, OrderSummary> Documents => _store;
        public List<string> WriteOrder { get; } = [];
        public int Writes { get; private set; }
        public bool Disposed { get; private set; }

        public Task<IReadOnlyDictionary<string, OrderSummary>> LoadManyAsync(
            IEnumerable<string> documentIds,
            CancellationToken cancellationToken = default)
        {
            var result = new Dictionary<string, OrderSummary>();
            foreach (var id in documentIds)
            {
                if (_store.TryGetValue(id, out var state))
                    result[id] = state;
            }
            return Task.FromResult<IReadOnlyDictionary<string, OrderSummary>>(result);
        }

        public Task ApplyChangesAsync(
            IReadOnlyDictionary<string, OrderSummary> upserts,
            IReadOnlyCollection<string> deletes,
            CancellationToken cancellationToken = default)
        {
            Writes++;
            foreach (var (id, state) in upserts)
            {
                _store[id] = state;
                WriteOrder.Add(id);
            }

            foreach (var id in deletes)
                _store.Remove(id);

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<OrderSummary>> ListRecentAsync(
            int limit = 20,
            CancellationToken cancellationToken = default)
        {
            IReadOnlyList<OrderSummary> result = _store.Values.Reverse().Take(limit).ToList();
            return Task.FromResult(result);
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private static IEventEnvelope Envelope(string? tenantId, IEvent @event, long position) =>
        new EventEnvelope
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            GlobalPosition = position,
            EventType = new EventType(EventTypeAttribute.GetEventTypeId(@event.GetType())),
            Tags = [],
            EventData = JsonSerializer.Serialize(@event, @event.GetType()),
            Metadata = new Dictionary<string, string>(),
            CreatedAt = DateTime.UtcNow,
        };

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ProcessEvent_WritesToTheStoreForTheEventsTenant()
    {
        var factory = new RecordingStoreFactory();
        var projection = new DeclaredAsyncProjection<OrderSummary>(Declaration(), factory.Create);
        var orderA = Guid.NewGuid();
        var orderB = Guid.NewGuid();

        await projection.ProcessEventAsync(Envelope("acme", new OrderCreated(orderA, 10m), 1), Ct);
        await projection.ProcessEventAsync(Envelope("globex", new OrderCreated(orderB, 20m), 2), Ct);

        Assert.Contains(orderA.ToString(), factory.For("acme").Documents);
        Assert.DoesNotContain(orderB.ToString(), factory.For("acme").Documents);
        Assert.Contains(orderB.ToString(), factory.For("globex").Documents);
        Assert.DoesNotContain(orderA.ToString(), factory.For("globex").Documents);
    }

    /// <summary>
    /// Stores are built once per tenant and reused. A store built per event would be a
    /// connection (or a whole DbContext factory) per event, and any state a store holds —
    /// InMemoryStateStore's dictionary, for one — would be thrown away between events.
    /// </summary>
    [Fact]
    public async Task StoresAreBuiltOncePerTenant_NotOncePerEvent()
    {
        var factory = new RecordingStoreFactory();
        var projection = new DeclaredAsyncProjection<OrderSummary>(Declaration(), factory.Create);

        for (var i = 0; i < 3; i++)
            await projection.ProcessEventAsync(
                Envelope("acme", new OrderCreated(Guid.NewGuid(), 1m), i + 1), Ct);
        await projection.ProcessEventAsync(
            Envelope("globex", new OrderCreated(Guid.NewGuid(), 1m), 4), Ct);

        Assert.Equal(["acme", "globex"], factory.Requests);
    }

    /// <summary>
    /// The same routing in the batch path. Batches arrive straight off the event log, so a
    /// batch spanning several tenants is the normal case, not an edge one.
    /// </summary>
    [Fact]
    public async Task ProcessBatch_RoutesEachEventToItsOwnTenantsStore()
    {
        var factory = new RecordingStoreFactory();
        var projection = new DeclaredAsyncProjection<OrderSummary>(Declaration(), factory.Create);
        var orderA = Guid.NewGuid();
        var orderB = Guid.NewGuid();

        await projection.ProcessBatchAsync(
        [
            Envelope("acme", new OrderCreated(orderA, 10m), 1),
            Envelope("globex", new OrderCreated(orderB, 20m), 2),
        ], Ct);

        Assert.Contains(orderA.ToString(), factory.For("acme").Documents);
        Assert.DoesNotContain(orderB.ToString(), factory.For("acme").Documents);
        Assert.Contains(orderB.ToString(), factory.For("globex").Documents);
        Assert.DoesNotContain(orderA.ToString(), factory.For("globex").Documents);
    }

    /// <summary>
    /// A store that does not say which documents it writes may share them with another tenant's,
    /// so its batch is split into contiguous runs and the log's order is kept exactly.
    /// </summary>
    [Fact]
    public async Task ProcessBatch_InterleavedTenants_PreservesPerTenantOrder()
    {
        var factory = new RecordingStoreFactory();
        var projection = new DeclaredAsyncProjection<OrderSummary>(Declaration(), factory.Create);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        await projection.ProcessBatchAsync(
        [
            Envelope("acme", new OrderCreated(first, 10m), 1),
            Envelope("globex", new OrderCreated(Guid.NewGuid(), 99m), 2),
            Envelope("acme", new OrderCreated(second, 20m), 3),
        ], Ct);

        Assert.Equal([first.ToString(), second.ToString()], factory.For("acme").WriteOrder);
        // An interrupted run must reuse the store already built for that tenant, so "acme"
        // is asked for once even though it owns two of the three runs.
        Assert.Equal(["acme", "globex"], factory.Requests);
    }

    /// <summary>
    /// Events for one tenant that are split across runs still fold into one document — the
    /// store is the same instance, so the second run loads what the first wrote.
    /// </summary>
    [Fact]
    public async Task ProcessBatch_InterleavedTenants_FoldsIntoOneDocument()
    {
        var factory = new RecordingStoreFactory();
        var projection = new DeclaredAsyncProjection<OrderSummary>(Declaration(), factory.Create);
        var orderId = Guid.NewGuid();

        await projection.ProcessBatchAsync(
        [
            Envelope("acme", new OrderCreated(orderId, 10m), 1),
            Envelope("globex", new OrderCreated(Guid.NewGuid(), 99m), 2),
            Envelope("acme", new OrderCreated(orderId, 20m), 3),
        ], Ct);

        Assert.Equal(30m, factory.For("acme").Documents[orderId.ToString()].Amount);
    }

    private sealed class PartitionedStore(object table, string? tenantId) : RecordingStore, IPartitionedStateStore
    {
        public (object Table, string? TenantId) Partition => (table, tenantId);
    }

    /// <summary>
    /// Stores that declare one table and different tenants share no document, so alternating
    /// tenants cost one write each rather than one per event, still folding in log order.
    /// </summary>
    [Fact]
    public async Task ProcessBatch_PartitionedStores_WritesOncePerTenant_InLogOrder()
    {
        var stores = new Dictionary<string, PartitionedStore>();
        var projection = new DeclaredAsyncProjection<OrderSummary>(
            Declaration(), t => stores[t!] = new PartitionedStore("table", t));
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());

        await projection.ProcessBatchAsync(
        [
            Envelope("acme", new OrderCreated(first, 10m), 1),
            Envelope("globex", new OrderCreated(first, 99m), 2),
            Envelope("acme", new OrderCreated(second, 20m), 3),
            Envelope("globex", new OrderCreated(first, 1m), 4),
            Envelope("acme", new OrderCreated(first, 5m), 5),
        ], Ct);

        Assert.All(stores.Values, s => Assert.Equal(1, s.Writes));
        Assert.Equal([first.ToString(), second.ToString()], stores["acme"].WriteOrder);
        Assert.Equal(15m, stores["acme"].Documents[first.ToString()].Amount);
        Assert.Equal(100m, stores["globex"].Documents[first.ToString()].Amount);
    }

    /// <summary>The Postgres store is the one that earns the grouping, so it has to qualify for it.</summary>
    [Fact]
    public void PostgresStores_OfOneProjection_ShareATableAndDifferByTenant()
    {
        using var dataSource = NpgsqlDataSource.Create("Host=unused");
        IPartitionedStateStore Store(string tenant) =>
            new PostgresStateStore<OrderSummary>(dataSource, "routing", tenantId: tenant);

        Assert.Equal(Store("acme").Partition.Table, Store("globex").Partition.Table);
        Assert.NotEqual(Store("acme").Partition, Store("globex").Partition);
        Assert.Equal(Store("acme").Partition, Store("acme").Partition);
    }

    /// <summary>
    /// The order-sensitive cases: a cross-tenant projection (every store names one tenant) and
    /// stores over different tables, which may still be one database reached twice. Each records
    /// the positions it folds, and both must fold the whole batch in log order.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProcessBatch_StoresThatMayShareADocument_KeepGlobalOrder(bool crossTenant)
    {
        var folded = new List<long>();
        var declaration = DeclareProjection.For<OrderSummary>("tenant-routing-order-v1")
            .On<OrderCreated>(id: _ => "overview", apply: (state, _, ctx) =>
            {
                folded.Add(ctx.Position);
                return state with { Amount = ctx.Position };
            })
            .Build();
        var projection = new DeclaredAsyncProjection<OrderSummary>(declaration, t => crossTenant
            ? new PartitionedStore("table", "*")
            : new PartitionedStore($"table-{t}", t));

        await projection.ProcessBatchAsync(
        [
            Envelope("acme", new OrderCreated(Guid.NewGuid(), 1m), 1),
            Envelope("globex", new OrderCreated(Guid.NewGuid(), 1m), 2),
            Envelope("acme", new OrderCreated(Guid.NewGuid(), 1m), 3),
        ], Ct);

        Assert.Equal([1L, 2L, 3L], folded);
    }

    /// <summary>
    /// A module without tenancy sends events carrying no tenant, and the factory is asked for
    /// exactly that: <c>null</c>, not a stand-in string. A store built for a non-tenant schema
    /// must not be handed a tenant it would then put in a <c>WHERE</c> clause.
    /// </summary>
    [Fact]
    public async Task NullTenant_IsPassedThroughAsNull_AndCachedLikeAnyOther()
    {
        var factory = new RecordingStoreFactory();
        var projection = new DeclaredAsyncProjection<OrderSummary>(Declaration(), factory.Create);

        await projection.ProcessEventAsync(
            Envelope(null, new OrderCreated(Guid.NewGuid(), 1m), 1), Ct);
        await projection.ProcessEventAsync(
            Envelope(null, new OrderCreated(Guid.NewGuid(), 1m), 2), Ct);

        Assert.Equal([null], factory.Requests);
    }

    [Fact]
    public async Task DisposeAsync_DisposesEveryTenantsStore()
    {
        var factory = new RecordingStoreFactory();
        var projection = new DeclaredAsyncProjection<OrderSummary>(Declaration(), factory.Create);

        await projection.ProcessEventAsync(
            Envelope("acme", new OrderCreated(Guid.NewGuid(), 1m), 1), Ct);
        await projection.ProcessEventAsync(
            Envelope("globex", new OrderCreated(Guid.NewGuid(), 1m), 2), Ct);

        await projection.DisposeAsync();

        Assert.True(factory.For("acme").Disposed);
        Assert.True(factory.For("globex").Disposed);
    }
}
