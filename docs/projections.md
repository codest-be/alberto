# Projections

A projection turns the log into something cheap to query. It is a pure function from
`(state, event) → state`, run by the control loop, with a checkpoint of its own so it can be
paused, rewound or rebuilt without touching anything else.

Alberto has two families:

| | Declared projections | EF projections |
|---|---|---|
| State is | Any type, stored as JSON | An EF entity, in your own table |
| Store | `PostgresStateStore<T>` / `InMemoryStateStore<T>` | `EfStateStore<TEntity, TDbContext>` |
| Register with | `AddProjection` | `AddEfProjection` |
| Query it with | The store's `LoadManyAsync`, by document id | LINQ over your `DbSet` |
| Good for | Documents, counters, summaries you look up by key | Anything you want to filter, join or sort in SQL |

Both are driven by the same declaration API and both support live rebuilds.

## Declaring one

```csharp
public static class OrdersOverviewProjection
{
    public static readonly ProjectionDeclaration<OrdersOverview> Declaration =
        DeclareProjection.For<OrdersOverview>(nameof(OrdersOverviewProjection))
            .Collection("orders_overview")
            .InitialState(() => new OrdersOverview())
            .On<OrderPlaced>(
                id:    _ => "overview",
                apply: (state, e, ctx) => state with
                {
                    TotalOrders = state.TotalOrders + 1,
                    TotalValue  = state.TotalValue + e.Amount,
                })
            .On<OrderCancelled>(
                id:    _ => "overview",
                apply: (state, _, _) => state with { TotalOrders = state.TotalOrders - 1 })
            .Build();
}
```

- **`For<TState>(processorId)`.** The processor id is the projection's identity: its checkpoint
  key, and what you pass to `IProjectionRebuildStore.StartAsync`. Use
  `nameof(TheProjectionClass)` so it survives renames visibly rather than silently.
- **`Collection(name)`.** Optional; defaults to the processor id. It names the logical document
  set inside `alberto_projection_states`.
- **`InitialState(factory)`.** Optional; defaults to `new TState()`. `TState` must have a
  parameterless constructor.
- **`On<TEvent>(id, apply)`.** `id` selects the document this event updates, and returning `null`
  skips the event entirely. `apply` gets the current state, the parsed event, and a
  `ProjectionContext` carrying `EventId`, `Position`, `Timestamp`, `TenantId` and `Metadata`.

`apply` returns a `ProjectionResult<TState>`:

```csharp
state with { Total = state.Total + 1 }      // implicit → Set
ProjectionResults.Delete<OrdersOverview>()  // remove the document
ProjectionResults.Unchanged<OrdersOverview>()  // no write at all
```

`Unchanged` is worth reaching for: it skips the write, not just the value change.

On .NET 11, `On<TUnion>` registers one handler for every case of a
[union of events](events.md#union-types-net-11):

```csharp
.On<OrderEvent>(
    id:    _ => "overview",
    apply: (state, e, _) => e switch
    {
        OrderPlaced placed => state with { TotalValue = state.TotalValue + placed.Amount },
        OrderCancelled     => state with { TotalOrders = state.TotalOrders - 1 },
    })
```

### Keep `apply` pure

It must be a function of its arguments alone. No clock, no `Guid.NewGuid()`, no HTTP calls, no
reads of other documents. A rebuild replays the entire log through this function and has to arrive
at the same answer; anything ambient makes the rebuilt copy differ from the live one. Side effects
belong in a [reactor](reactors-and-outbox.md).

### Testing it

Purity is what makes the declaration testable on its own, and `ProjectionSpec` in
`Alberto.Testing` is what does it: events in, documents out, no state store and no control loop.

```csharp
ProjectionSpec.For(OrdersOverviewProjection.Declaration)
    .Given(new OrderCreated(orderId, customerId, [widget], null))
    .When(new OrderConfirmed(orderId, now))
    .ThenDocument(overview =>
    {
        overview.DraftOrders.Should().Be(0);
        overview.ConfirmedOrders.Should().Be(1);
    });
```

`Given` and `When` both fold; the split is documentation, plus the line `ThenUnchanged` and
`ThenDeleted` compare across. Events the projection declares no handler for pass through untouched,
as they do in production, so a test can hand it whatever slice of the log it cares about.

`ThenDocument(id, …)`, `ThenNoDocument(id)`, `ThenNoDocuments()`, `ThenDocumentCount(n)`,
`ThenDeleted(id)`, `ThenUnchanged()` and `ThenDocuments(…)` are the rest of the verbs;
`ForTenant`, `At`, `AtPosition` and `WithMetadata` set the `ProjectionContext` the handlers see.
Timestamps default to `ProjectionSpec.Epoch` and event ids are derived from the position, so two
runs of a specification are the same run — which is the same determinism a rebuild depends on.

Each stage of that chain is its own type, so the order is a compile error rather than a runtime
one: nothing asserts before something has been projected, `Given` is gone once the projection has
acted, and `ThenDeleted` and `ThenUnchanged` appear only after a `When` for them to compare
across. The context verbs are on every stage, because context is set for what comes next.

None of this knows where the document lands, so [an EF projection](#ef-projections) is specified
exactly like a JSONB one. To test the storage as well, or the control loop that drives it, use
`AlbertoTestHarness` over the in-memory backend instead.

## Storing it

`AddProjection` pairs the declaration with a factory for where state lands:

```csharp
.AddProjection(OrdersOverviewProjection.Declaration, ctx =>
{
    var dataSource = ctx.Services.GetRequiredKeyedService<NpgsqlDataSource>(ModuleKey);
    return () => new PostgresStateStore<OrdersOverview>(
        dataSource,
        projectionType: nameof(OrdersOverviewProjection),
        schema: "orders",
        rebuildVersion: ctx.RebuildVersion);
})
```

The factory returns a *factory* because a store is created per tenant and per rebuild version, not
once. `ctx` is a `ProjectionStoreContext` with two members:

- `ctx.Services`: the provider.
- `ctx.RebuildVersion`: a `Func<int>`. **Pass it through; never call it and cache the result.**
  Promotion changes the answer underneath a store that is already running.

In tests and samples, swap the store and change nothing else:

```csharp
var overview = new InMemoryStateStore<OrdersOverview>();
.AddProjection(OrdersOverviewProjection.Declaration, _ => _ => overview)
```

### Reading it back

`IStateStore<TState>` is deliberately small, two methods, both keyed by document id:

```csharp
Task<IReadOnlyDictionary<string, TState>> LoadManyAsync(IEnumerable<string> documentIds,
                                               CancellationToken cancellationToken = default);
Task ApplyChangesAsync(IReadOnlyDictionary<string, TState> upserts,
                       IReadOnlyCollection<string> deletes,
                       CancellationToken cancellationToken = default);
```

Each adapter owns the transaction it applies a change set under; the interface does not hand one
across, because a projection processor commits its own batch and there is nothing outside it to
enlist in.

That is the whole read surface: **fetch documents whose ids you already know.** There is no list,
no filter and no sort. Wanting any of those is the signal to use an EF projection instead of
forcing it through a document store: with EF you get LINQ over a `DbSet` and real columns to
index, which is the trade the two options exist to let you make.

**Building a store outside the module builder** (a query handler, a GraphQL resolver) is where a
subtle bug lives. A store constructed with the default rebuild version pins itself to version 1 and
keeps serving the *pre-rebuild* copy forever after a promotion. Use `ProjectionVersions.LiveVersion`:

```csharp
new PostgresStateStore<OrdersOverview>(
    dataSource,
    projectionType: nameof(OrdersOverviewProjection),
    schema: "orders",
    rebuildVersion: ProjectionVersions.LiveVersion(sp, ModuleKey, nameof(OrdersOverviewProjection)),
    tenantId: tenantId);
```

It resolves to version 1 forever in a module with no rebuild pipeline, so it is safe to use
unconditionally. Note the named arguments. `PostgresStateStore`'s parameters are all optional
strings and a positional mistake binds silently.

## EF projections

When the read model wants to be a real table you can filter, join and page over:

```csharp
public sealed class OrderSummaryEntity : IProjectionEntity
{
    // Bookkeeping. The interface only reads these; the framework writes them, so
    // the setters can stay private. EF binds private setters.
    public string DocumentId { get; private set; } = "";
    public DateTimeOffset UpdatedAt { get; private set; }
    public long LastProcessedPosition { get; private set; }
    public uint Version { get; private set; }     // EF concurrency token
    public int RebuildVersion { get; private set; }

    public string CustomerName { get; set; } = "";
    public decimal Total { get; set; }
}
```

Configure it in `OnModelCreating`. **This is not optional**:

```csharp
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    modelBuilder.ProjectionEntity<OrderSummaryEntity>(entity =>
    {
        entity.ToTable("order_summaries");
        entity.Property(e => e.CustomerName).HasMaxLength(200);
    });
}
```

`ProjectionEntity<T>()` makes the key `(DocumentId, RebuildVersion)`, defaults the version column
to 1 so existing rows keep working, and adds a `(RebuildVersion, UpdatedAt)` index. Without it, a
shadow rebuild's rows collide with the live rows on insert and the rebuild overwrites the very
projection it was shadowing. Adding it to an existing model is a schema change: generate a
migration.

**Filtering application reads to the active version.** Pass the processor id,
`modelBuilder.ProjectionEntity<T>(processorId, ...)`, and plain `Set<T>()` reads only return rows of
the processor's active rebuild version, resolved in SQL per query from
`alberto_projection_rebuild_meta`. That table must be in the same database as the `DbContext`
(Postgres event store; set `rebuildMetaSchema` if it is not the model's default schema). Opt out per
query with `.IgnoreQueryFilters([ProjectionQueryFilters.ActiveVersion])`; your own filters still
apply. The overload without a processor id adds no filter.

Then wire the module and the projection:

```csharp
.WithEntityFramework<OrdersDbContext>(options =>
    options.UseNpgsql(connectionString, npgsql =>
        npgsql.MigrationsHistoryTable("__EFMigrationsHistory", "orders")))
.AddEfProjection<OrderSummaryEntity, OrdersDbContext>(OrderSummaryEfProjection.Declaration)
```

EF projections batch: a whole control-loop batch accumulates in the change tracker and flushes with
one `SaveChanges`.

### Reacting after the commit

Name a handler class and the events it should hear about. It is called with the typed event once the
projection has committed it, so it can read the row that event wrote:

```csharp
.AddEfProjection<OrderSummaryEntity, OrdersDbContext, OrderChanges>(
    OrderSummaryEfProjection.Declaration,
    afterCommit: on => on
        .On<OrderPlaced>((h, e, ct) => h.Tell(e.OrderId, ct))
        .On<OrderShipped>((h, e, ct) => h.Tell(e.OrderId, ct)))
```

The `On` handlers are the same as those of [`React<T>`](reactors-and-outbox.md#one-reactor-for-several-event-types):
`OrderChanges` is registered as scoped for you, resolved from a fresh scope per event, and there is an
overload that also passes the `ReactorContext`. Registering an event the projection does not handle
throws at startup, because it would never be called.

The handler runs once per event. To handle a batch as a whole, use the overload whose `afterCommit`
is a factory, `sp => (events, cancellationToken) => ...`. It receives the raw envelopes of every event
the projection handled.

**It is at-least-once.** If the handler throws, or the process stops before the checkpoint is
saved, the events are delivered again and it runs again, even though the projection has
nothing left to write. An operator rewind runs it again too. So make it idempotent. It runs as part
of the projection's own processing: while it is retried the projection waits, and one that keeps
failing dead-letters its event like any other handler failure. When the side effect must not hold the
projection back, use a [reactor](reactors-and-outbox.md#pushing-changes-to-a-graphql-subscription)
instead.

A new projection starts at the beginning of the log, so its handler sees the whole history once.

**It fires on live processing only, never during a rebuild replay.** A rebuild replays the entire
log into a shadow version that no reader can see yet, so firing the callback there would re-emit
every notification the system has ever sent, once per rebuild, for state that is not live. A
webhook that has already fired cannot be unfired.

The consequence, so it is a choice and not a surprise: anything the callback maintains *outside*
the `DbContext` (a search index, an external cache) is not rebuilt by
a rebuild, and needs a refresh path of its own. Keep the callback to things that are
cheap to redo, and put anything that must survive a rebuild in the projection entity itself.

### EF projections on a tenant-enabled module

`IProjectionEntity` has exactly the columns above. There is no tenant among them, and adding a
`TenantId` property to your entity does not change what the store queries on. Both the async store
and the inline projection load and write by `(DocumentId, RebuildVersion)`, so on a module that
declared `.WithTenancy()` two tenants producing the same document id share one row: last write
wins, and every read after it returns the other tenant's data.

Whether that can happen is a property of the declaration's id selectors, which Alberto cannot
inspect, so it has to be stated. Registration fails with `ALB0027` until it is:

```csharp
// Every handler keys the document on the order's GUID, so no two tenants can collide.
.AddEfProjection<OrderSummaryEntity, OrdersDbContext>(
    OrderSummaryEfProjection.Declaration,
    documentIds: EfDocumentIdUniqueness.AcrossTenants)
```

If the ids are *not* unique across tenants, make them so by prefixing a discriminator the event
itself carries (`id: e => $"{e.TenantId}/{e.OrderId}"`), give each tenant its own database with
`.WithTenancy(t => t.AcrossPostgresDatabases(...))`, or use the JSONB state store via
`AddProjection`, whose tenancy is part of the migrated schema and needs no such promise.

Single-tenant modules are unaffected. There is no second tenant to collide with, and the
parameter's default is correct there.

### Inline vs async

```csharp
.AddEfProjection<OrderSummaryEntity, OrdersDbContext>(decl, ProjectionMode.Inline)
```

| | `Async` (default) | `Inline` |
|---|---|---|
| Runs | On the control loop, own checkpoint | Inside `AppendAsync`, before it returns |
| Consistency | Eventual (≈ polling interval) | Read-your-writes |
| A failure | Dead-letters; the mutation still succeeded | Throws out of `AppendAsync` |
| Latency cost | None on the write path | Its write latency, added to every mutation |
| Rebuildable | Yes | **No.** Inline projections register no state clearer |

An inline projection always runs inside the append: after the events are inserted, while the backend's
append lock is held, before the events become visible. Appends take turns, so it sees events in log
order, and a projection that throws aborts the append (no events, no position). There is no other
inline mode; work that should follow the commit is a post-append handler or a reactor.

On Postgres the projection joins the append transaction and its writes roll back with it. This has costs:

- The DbContext must point at the same database as the events. Otherwise the first append throws.
- The DbContext must not use `EnableRetryOnFailure`: EF refuses a retrying strategy inside a transaction
  it did not start. The append throws a clear error.
- The append lock is held for as long as the projection runs, so keep it short.

The in-memory backend has no database transaction, so a projection receives `AppendTransaction.None`
and writes through a context of its own. The ordering and the failure behaviour are the same: the
projection runs before the events become visible, and one that throws leaves no events behind and takes
no position. Reads and the head are never blocked by it. Its writes do not roll back with the append,
and the DbContext may point at any database. Two things follow: a projection (or anything it calls)
must not append to the same in-memory store, or it waits for itself, and a slow projection makes every
other append to that store wait.

A projection you write yourself and register with `RegisterInlineProjection` implements
`IInlineProjection.ProcessAsync(events, transaction, cancellationToken)`. When
`transaction.Connection` is not null, write through that connection and transaction so the writes are
atomic with the append; otherwise write however you like. Do not catch and swallow a database error
inside a Postgres transaction: the transaction is already aborted, and the append fails at commit.

Use `Inline` only for narrow per-user projections the caller will immediately re-query. Everything
else should be `Async`; "the UI flickers" is better solved by returning the decision's own result
than by putting a projection on the write path.

An async projection can still be read straight after a write without sleeping for it:

```csharp
var projections = sp.GetRequiredKeyedService<ProjectionCatchUp>("orders");
await projections.WaitForProjectionAsync("order-summary");
```

It reads the store's head once and returns as soon as that processor's checkpoint has passed it,
throwing `TimeoutException` rather than serving a stale read. It watches a checkpoint the local
control loop advances, so it reports progress made *in this process*: on a replica that does not
run the processor it waits out its timeout however far along the projection actually is.

## Rebuilding a projection

Change how a projection interprets history and its stored state is now wrong. A rebuild replays the
whole log into a **second copy** while the live copy keeps serving reads, then swaps them in one
transaction. Readers move from a complete old projection to a complete new one; there is no window
where it is empty or half-built.

```
              live loop ──────────────────────────────▶  version 1  ◀── readers
                                                              │
  start ──▶  shadow loop (own checkpoint, from position 0) ─▶ version 2
                                                              │
  promote ──▶ version 2 becomes active, version 1 unreachable ──┘  (one transaction; rows swept later)
```

### Enabling it

```csharp
.WithRebuilds()
```

Plus the two requirements you have already met if you followed the sections above:

1. Document stores resolve their version through `ctx.RebuildVersion`.
2. EF entities are configured with `ProjectionEntity<T>()`.

A projection meeting neither will have its **live state overwritten by the replay** instead of
shadowed. There is no way for the coordinator to detect this for you.

`WithRebuilds()` registers the machinery but starts nothing. `WithRebuilds(autoPromote: false)`
parks a finished rebuild at `ready` until an operator promotes it.

### Running one

```csharp
var rebuilds = sp.GetRequiredKeyedService<IProjectionRebuildStore>("orders");

await rebuilds.StartAsync("OrdersOverviewProjection", "OrdersOverviewProjection", targetPosition: head);
await rebuilds.GetAsync("OrdersOverviewProjection", "OrdersOverviewProjection");
await rebuilds.RequestPromotionAsync("OrdersOverviewProjection");   // only needed with autoPromote: false
await rebuilds.RequestAbortAsync("OrdersOverviewProjection");
```

**The replay runs in your application, not in the caller.** These calls only move the state
machine. A
module without `WithRebuilds()` will leave a started rebuild sitting at `rebuilding` forever.

The coordinator holds no state of its own. Everything derives from
`alberto_projection_rebuild_meta`, so a rebuild started from one process is picked up by another,
and a coordinator that crashes mid-rebuild resumes on restart.

### Limits

- One rebuild per processor at a time; two operators racing cannot both win.
- Version numbers only ever go up, including across aborts, so `ListAsync` will
  show gaps after a few abandoned attempts. That is deliberate: an abort cannot stop the shadow
  loop in the application process synchronously, so handing its number to the next rebuild would
  let its last few writes seed the replay.
- Run more than one replica of the module and you need leases enabled
  (`.WithControlLoop(o => o with { Leases = o.Leases with { Enabled = true } })`), or two replicas
  replay into the same version.
- A discarded version's rows are not deleted by the transition that discards them. A reader
  resolves the active version and *then* queries it, so deleting inside the flip would leave a
  reader holding a number that had just stopped existing. The superseded (or abandoned) version
  survives until the coordinator's sweep reclaims it, a grace period of twice the version-cache
  refresh interval after the transition. Expect a dead
  version's rows to stay on disk for a few seconds after a promote or abort.
- A rebuild reprocesses every event. **Reactors are not rebuilt.** Replaying side effects is not
  something the coordinator can make safe.
- Inline projections cannot be rebuilt this way.

The mechanics are in
[architecture/async-processing.md](architecture/async-processing.md#projection-rebuilds).

## Choosing a document id

`id: e => …` is the sharpest design decision in a projection, because it decides the write
contention and the read shape at once:

| `id` returns | You get | Watch out for |
|---|---|---|
| A constant (`"overview"`) | One global counter document | Every event writes the same row |
| An entity id | One document per entity | Usually right |
| A composite (`$"{tenant}:{month}"`) | One per bucket | Ids are strings; keep them stable forever |
| `null` | The event is skipped | The intended way to filter |

Ids are opaque strings. Anything you can compute from the event alone is fair game, but changing
the scheme later means a rebuild, because the old documents are keyed the old way.
