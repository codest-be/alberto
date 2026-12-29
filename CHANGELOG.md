# Changelog

All notable changes to the Alberto NuGet packages are documented here.
Format follows [Keep a Changelog](https://keepachangelog.com/en/1.0.0/), and versions follow
[semantic versioning](https://semver.org/). See [docs/releasing.md](docs/releasing.md) for what
counts as a major, minor, and patch in this project.

The road to 1.0 is collected in [docs/migrating-to-1.0.md](docs/migrating-to-1.0.md).

> **Do not hand-edit this file in a pull request.** Each section is drafted by the release
> workflow from the closed issues in its milestone, and edited into prose on the release PR.
> See [CONTRIBUTING.md](CONTRIBUTING.md#making-changes).

---

## [Unreleased]

---

## [0.22.0] - 2026-12-29

Projections catch up faster, concurrent appends share commits, and a slow handler no longer makes a
module read as unhealthy. No code changes needed to upgrade. A minor because it adds API and changes
behaviour, all of it under Changed. One Postgres migration (`017`), which replaces functions only and
runs on startup as usual.

### Added

- `ControlLoopOptions.StaleAfter`, or `ControlLoop:StaleAfter` in configuration, sets how long a processor may go without finishing a batch before the `alberto-processors-{moduleKey}` health check calls it stuck. Experimental (`ALB9002`), like the health check itself. Zero or less is refused at startup with `ALB0004` (#339)

### Changed

- Projections on a multi-tenant module catch up faster when tenants alternate in the log. Each tenant's events in a batch are now applied together, in log order, and `PostgresStateStore` writes a batch in one round trip instead of three. With 20 mixed tenants: 1,835 to 42 µs per event in batches of 1,000, and 1,837 to 327 µs in batches of 100. A single tenant sees no clear difference (#344)
  - If one tenant keeps failing in such a batch, more events of the other tenants are delivered again than before.
- Concurrent appends that wait for the same lock can share one transaction. 32 writers without a boundary went from 513 to 133 µs per append on disk. One writer, or many writers on one shared boundary, see no clear difference (#344)
  - A lost connection or a timeout during a shared commit now fails every append in it, not one.
  - Cancelling an append that was already sent with others no longer cancels it. It reports what really happened.
- Conflict checks on all tags, and on types with tags, read far fewer rows while they hold the append lock. On 200,000 events, one rare and one busy tag went from 37.5 to 0.16 ms (#344)
  - One case is slower: tags that are all busy, never occur on the same event, and an expected position thousands of events old. It went from 40 to 82 ms, and from 45 to 120 ms on a multi-tenant store.
- Loading a boundary allocates about a third less memory per event, and holds its connection while the events are folded (#344)
- The processor health check waits 5 minutes, or five polling intervals if that is longer, before it calls a processor stuck. It was 5 seconds, which a slow handler passed while working normally. A processor that stopped on an error is still reported at once. To hear sooner of a handler that never returns, set `StaleAfter` lower (#342)

### Fixed

- An all-tags boundary that lists the same tag twice now reports conflicts. It never did (#344)

---

## [0.21.0] - 2026-12-29

Fixes a conflict that multi-tenant modules could miss and an `afterCommit` that could be lost, and
removes what was left of tenant leases. A minor because these change the API's behaviour. If you use
`afterCommit`, check that your callback can safely run twice. One Postgres migration (`016`, multi-tenant stores
only), which drops two unused tables and a function and runs on startup as usual.

### Breaking changes

- `IEventStore.GetLastPositionAsync` returns the current tenant's own last position on a multi-tenant module, or 0 when that tenant has no events. It used to return the last position across all tenants (#329)
  - Using it as the expected position of an append: nothing to change, this is the case that is now correct.
  - Using it as the end of the whole log from inside a tenant's request: call it without a tenant context. To wait for a projection, use `ProjectionCatchUp`, which is unchanged.
- `IFencedCheckpointStore.SaveIfLeaseHeldAsync`, and `PostgresCheckpointStore`'s implementation, no longer take `useProcessorLeaseFencing`. Every write is fenced on the processor lease (#333)
  - Remove the argument. A call that passed `true` behaves as before. A call that passed `false` or left it out was checked against a table nothing writes and always returned `false`; it now checks the processor lease.
  - Your own `IFencedCheckpointStore` drops the parameter from its signature.
- An EF projection's `afterCommit` callback is now at-least-once, so it can run more than once for the same event (#336)
  - Make the callback idempotent. It runs again after a failed callback or a crash before the checkpoint was saved.
  - It also runs again when you rewind the projection's checkpoint with `RewindAsync` or `ResetAsync`. For a silent replay, use a projection rebuild, which never runs it.

### Added

- `AddEfProjection<TEntity, TDbContext, THandler>(declaration, on => on.On<TEvent>(...))` in `Alberto.EntityFramework` gives `afterCommit` typed handlers, the same ones as `React<THandler>`. Registering an event the projection does not handle throws at startup. The callback that receives the raw batch stays (#336)

### Changed

- Migration `016_DropTenantLeases` drops `alberto_tenant_leases`, `alberto_tenant_assignments` and `alberto_save_checkpoint_if_lease_held` from multi-tenant stores. Alberto never wrote to either table. If you have monitoring queries on them, use `alberto_processor_leases` (#333)
- The documentation no longer describes tenant leases. Work is divided between replicas per processor, so tenants share a processor's throughput; see [docs/multi-tenancy.md](docs/multi-tenancy.md#replicas-and-tenants) (#333)
- On `net10.0`, the `Microsoft.Extensions.*`, `System.Text.Json` and EF Core dependencies move from 10.0.15 to 10.0.16
- `Alberto` and `Alberto.Telemetry` depend on OpenTelemetry 1.22.0, and `Alberto.Testing.Xunit` on xUnit v3 4.0.4
- The position-feed facts in `EventStoreBackendSpecification` (`Alberto.Testing.Xunit`) start from an event they append, so they also hold for a tenant-scoped backend (#329)

### Fixed

- An EF projection's `afterCommit` is no longer lost when the callback fails, or the process stops, after the projection committed but before its checkpoint was saved. The redelivered events were skipped as already processed, and the callback with them (#336)
- Two appends of the same tenant no longer both succeed when they should conflict. If another tenant committed in between, `GetLastPositionAsync` could return a position past an event the first append still had in flight, and using it as the expected position hid that event from the conflict check. Affects multi-tenant modules that pass the position themselves, through `AppendAsync`, `Commit(query, expectedPosition, ...)` or `LoadUnder`. The `Load(...)` pipeline was not affected (#329)

---

## [0.20.0] - 2026-12-08

Operators can now work dead letters one at a time: retry a single letter, or dismiss one so it
stays on record but is never retried. A minor because it adds API. Two Postgres migrations, both
an added column (`014`, `015`), which run on startup as usual.

### Added

- `IDeadLetterStore.MarkLetterForRetryAsync(processorId, eventId)` marks one letter for retry instead of every letter of the processor, and returns `false` when the letter is gone (the retry loop already completed it). It never recreates a letter (#317)
- `IDeadLetterStore.DismissLetterAsync(processorId, eventId)` and `DismissAsync(processorId)` dismiss letters without deleting them. A dismissed letter stays visible through `GetAsync` with its new `DeadLetterEntry.DismissedAt`, is never claimed for retry, automatic or manual, and keeps its dismissal when the same event fails again. `MarkLetterForRetryAsync` undoes it; the processor-wide `MarkForRetryAsync` leaves dismissed letters alone. Dismissing does not stop a retry already in flight: if that retry succeeds the letter is removed, if it fails the letter stays dismissed (#317)
- `DeadLetterStoreSpecification` and `ClaimableDeadLetterStoreSpecification` in `Alberto.Testing.Xunit` gain facts for all of the above (#317, #319)

### Changed

- The three new methods are default interface methods that throw `NotSupportedException`, so a dead-letter store of your own still compiles. If it runs the conformance specifications, the new facts fail until you implement them

### Fixed

- Marking a dead letter for retry while the retry loop holds a claim on it no longer gets lost when that retry fails. Abandoning a failed retry used to clear the retry request unconditionally; it now keeps a request made after the claim, so the letter is claimed again on the next poll. Applies to `MarkForRetryAsync` and `MarkLetterForRetryAsync` alike (#319)

---

## [0.19.1] - 2026-12-07

One fix for host shutdown. Upgrade if you stop a host from two places at once, as a
`WebApplicationFactory` test of a minimal-hosting app does. No migrations, no API changes.

### Fixed

- Stopping a host from two callers at once no longer fails with a `NullReferenceException` from `DeadLetterDueGate.DisposeAsync`, once per module on Postgres. A minimal-hosting app under `WebApplicationFactory` is stopped by its own `app.Run()` and by the factory together, and both reached the dead-letter gate's dispose; the second one disposed a token source the first had already cleared. The gate now stops once and every caller waits for that stop, and the control loops and the lease group read their token source and timers once, so stopping and disposing are safe in every state and from concurrent callers. With leases on, every concurrent stopper still waits for the lease timers before the leases are released (#314)

---

## [0.19.0] - 2026-12-02

C# union types work as events and as handler types on .NET 11. A minor with one break, which only
reaches `net11.0` applications built with trim or Native AOT analysis. No migrations.

### Breaking changes

- On `net11.0`, the type parameters that can name a union now keep their public constructors under trimming, because a union's cases are read from them (#308)
  - A generic method of your own that forwards its type parameter to `IEvolve`, projection `On`, `ReactTo`, `React(...).On`, message `Map`, `DcbQuery.WithType` or `ThenEmits` gets warning IL2091. Add `[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]` to that type parameter.
  - Your own `IMessageMappingRegistry` has to put the same attribute on the type parameter of `Map<TEvent>`.

### Added

- Union types on `net11.0`. Declare the union with `: IEvent` and make every case an `[EventType]` event. A union value is accepted by `Decision.Succeed`, `Evolve`, `Spec`, `ProjectionSpec`, `EventSerializer` and `TestEvents`, and only the case it holds is stored. A union as the handler type covers all of its cases in `IEvolve`, projection `On`, reactors, message mappings, `DcbQuery.WithType` and `ThenEmits`. A union is never an event type of its own. See [docs/events.md](docs/events.md#union-types-net-11) (#308)

### Changed

- `ReactTo`, `React(...).On` and the message `Map` overloads no longer require the event type to be a class, on both targets

---

## [0.18.0] - 2026-11-24

A minor because `EventStoreBackendSpecification` gained four tests: a backend that inherits it now
has to honour the in-append `AppendAsync` overload. Nothing else changes for consumers. No migrations.

### Added

- `EventStoreBackendSpecification` covers the in-append `AppendAsync(events, dcbQuery, expectedPosition, inTransaction, ct)` overload: the callback sees the envelopes the append returns, a read inside it sees none of them, a throw rolls the append back and frees the lock, and a DCB conflict throws `DcbConflictException` before the callback runs. A third-party backend that inherits the specification picks these up on upgrade (#303)

### Changed

- `Alberto.Testing.Xunit` is built against xunit.v3 4.0.3. Its xunit references stay private, but test projects that run the specification should be on xunit.v3 4.x
- `Alberto.Postgres` depends on Npgsql 10.0.4

### Internal

- The EF inline projection ordering tests guard against a hang with a 30 s bound instead of 3 s, so cold runs under coverage no longer fail (#304)
- The test projects use xUnit asserts; FluentAssertions is gone (#292)

---

## [0.17.0] - 2026-11-24

Inline projections now mean one thing on every backend: they run inside the append, in log order,
and a throw aborts the append. Upgrade carefully if you wrote your own inline projection or event
store backend, or caught `InlineProjectionExhaustedException`. No migrations.

### Breaking changes

- Every inline projection now runs inside the append, under the backend's append lock, before the events become visible, in log order. A throw aborts the append: no events are stored and no position is consumed. There is no post-commit inline path any more; work that must happen after commit belongs in an `IPostAppendHandler` or a reactor (#301)
  - `IInlineProjection` has one method, `ProcessAsync(events, AppendTransaction transaction, ct)`. Replace `ProcessAsync(events, ct)`, and fold any `ITransactionalInlineProjection.ProcessInTransactionAsync` into it. `ITransactionalInlineProjection` is gone.
  - `IEventStoreBackend` now requires `AppendAsync(events, dcbQuery, expectedPosition, inTransaction, ct)`: run `inTransaction` under your append lock before the events become visible, and discard the append if it throws. `ITransactionalEventStoreBackend` and `SupportsAppendTransaction` are gone.
  - `AppendTransaction.Connection` and `Transaction` are nullable. `AppendTransaction.None` (both null) means the backend has no database transaction, which is what the in-memory backend hands over; write on your own connection then.
  - Inline EF projections no longer retry and `InlineProjectionExhaustedException` is gone. A write conflict fails the append and the caller retries the command; catch the original exception from `AppendAsync`.
- The in-memory backend now runs inline projections before it publishes the events, so tests on `AlbertoTestHarness` see Postgres semantics: log order across concurrent appends, and a throwing projection fails the append and leaves no events. Appends to one in-memory backend wait for an in-flight inline step, and an inline step that appends to the same in-memory backend waits until its token is cancelled. Reads and the head are never blocked. Writes a projection already saved on its own context are not rolled back when the append aborts (#300)

### Fixed

- An inline EF projection of a document with an owned collection threw `InvalidOperationException` ("The value of shadow key property ... is unknown") on any update or delete of an existing document. Inline and async EF projections now write with one recipe: tracked load by document and rebuild version, then copy values and owned navigations, with deletes winning (#299)

### Documentation

- `docs/projections.md`, `concepts.md`, `operations.md` and `migrating-to-1.0.md` describe the single in-append inline contract (#297)

---

## [0.16.1] - 2026-11-24

Two fixes for processors on Postgres. Upgrade if you append from several tenants at once or run
processors with leases. No migrations, no API changes.

### Fixed

- Under concurrent appends from several tenants, a committed event could be passed by every caught-up processor and never projected or reacted to, with nothing behind, faulted or dead-lettered. The head proved a gap in the log permanent against the snapshot's `xmax`, which Postgres sets to the newest *completed* transaction id plus one, so an open append with a newer id was invisible to the proof. When it sees a gap, the head now bounds the proof by its own transaction id, and stays below the gap until every append that could fill it has ended. A head poll that sees a gap now takes one transaction id; polls without a gap are unchanged. Affects 0.15.x and 0.16.0 (#294)
- With leases on, a processor's dead-letter retries now run only on the replica that holds its lease, and between its live dispatches there, never beside one. Before, every replica claimed and ran them, so a retry could run beside a live event for the same processor. A replica that loses the lease leaves its claimed entries for the new holder once their claim lease expires. With leases off nothing changes (#290)

---

## [0.16.0] - 2026-11-23

Inline EF projections now run inside the append's transaction, so they are in log order and
atomic with the events. New processors can start without replaying the log, and one reactor can
handle several event types. No migrations.

### Breaking

For inline EF projections (`ProjectionMode.Inline`) on Postgres:

- A projection that throws now rolls the append back. Before, the events were committed and the caller got the exception afterwards.
- The projection's DbContext must be in the event store's database, and must not use `EnableRetryOnFailure` (EF refuses a retrying strategy inside a transaction it did not start). Either one throws on the first inline run, naming the fix: change the context, or use `ProjectionMode.Async`.
- A hand-written `ITransactionalInlineProjection` that swallows a database error fails the append with `InvalidOperationException` rather than having it roll back silently.
- Appends in one tenant are serialised while inline projections run, so keep inline projections small. The in-memory backend and backends without `ITransactionalEventStoreBackend` keep the after-commit path.

### Fixed

- Inline projections no longer lose an event when two appends for one document project out of order (#285), and a crash between the append and its inline projection no longer leaves the row behind, because there is no such window any more (#286)

### Added

- `ProcessorExecutionOptions.StartFrom`: `ProcessorStart.Head` skips the log, and `ProcessorStart.CheckpointOf(ids)` continues from the lowest of those processors' checkpoints, for a rename or merge. The old rows stay for rollback and count as claimed in the orphan check. Set in code only (#283)
- `React<THandler>(r => r.On<A>().On<B>())`: one reactor for several event types, under one processor id and lease, in log order (#284)

---

## [0.15.2] - 2026-11-22

### Changed

- **Telemetry:** a command passed as an anonymous object is now named after its member names in
  the `alberto.command {CommandType}` span and the `alberto.command.type` tag, as
  `{ clientId, therapistId }`, instead of the compiler's `<>f__AnonymousTypeN`. Property values
  never appear in the name. Named commands keep their type name. (#276)

---

## [0.15.1] - 2026-11-19

Fewer database round trips and scans on the append, checkpoint, lease, polling, projection and
outbox paths. No public API changes. Upgrading runs migrations 009 to 013. Two of them build an
index without `CONCURRENTLY` (noted below). A replica still on 0.15.0 keeps working against the
migrated schema during a rolling deploy.

### Changed

- An append whose condition names both event types and tags checks for conflicts only above the expected position; it no longer scans every matching event. Conflict semantics are unchanged (migration 009) (#266)
- Checkpoint flush, checkpoint resync and lease acquisition are one statement each, not one round trip per processor. Reset detection is part of the fenced write, and a lease attempt that loses no longer draws a fence token. With `Leases.Rebalance` on, acquisition is still one statement per processor (#267)
- A processor with no matching events skips its read and moves its checkpoint forward from the head snapshot, typed reads are driven from `alberto_event_type_positions`, and idle loops back off to 1 s while LISTEN is healthy. On a multi-tenant store, migration 010 adds an index on that table without `CONCURRENTLY`, which blocks writes to the table while it builds (#268)
- Append returns only position and timestamp from the database and builds the envelopes from the events it sent. Migration 011 adds `_lean` append functions next to the originals. On a multi-tenant store a known tenant's `alberto_tenants` row is no longer rewritten on every append, so `last_seen_at` can be up to a minute behind (#269)
- `PostgresStateStore` writes a batch in one upsert and one delete, `ListRecentAsync` is served in order by an index (migration 012, built without `CONCURRENTLY`), `EfStateStore` reads a batch's rows once, and a discarded rebuild version is deleted in batches of 5000. Rebuild replay has its own batch size, `ControlLoop:Rebuilds:BatchSize`, default 1000 (#270)
- The outbox relay records a batch's failed deliveries in one statement, after the batch or once half the claim lease has elapsed, and wakes as soon as the `OutboxHandler` in the same process enqueues. An idle relay backs off up to 5 s, so an entry written by another process can wait that long where it waited one `PollingInterval`. Dead-letter retry does one read per module per interval, and only processors with a dead letter due claim. Migration 013 adds a partial index on `failed` outbox rows and drops `idx_alberto_dead_letter_processor`, which the unique `(processor_id, event_id)` index already covers (#271)
- On a sharded module with no default shard, the refusal of an unknown tenant id is cached for 5 s; it no longer costs one control-database read per request. A tenant assigned by another process resolves up to 5 s later on a replica that cached the refusal (#272)
- Internal: the projection fold, the retry and dead-letter tail and the in-memory DCB match each have one implementation. `DeadLettered`, `DeadLetterStored` and `DeadLetteredCount` on the consume contexts are set after the dead-letter store write, not before (#263)
- Internal: the in-memory backend has one checkpoint store, the fenced one, which `.WithInMemory()` already used (#274)

---

## [0.15.0] - 2026-11-18

### Changed

- A replica that takes a lease back reads its checkpoint from the store, not from a stale cache, so reactors no longer fire twice (#260)
- A shed lease is released at once, and a replica below its share scans every LeaseDuration/12 for one LeaseDuration, so a new replica reaches its share within one renewal plus one fast scan (about 25 s with 60 s leases), not after a full lease expiry (#259)

---

## [0.14.0] - 2026-11-18

0.13.0 was tagged but never published to nuget.org; this is the first release that ships its changes.

### Changed

- A held gap backs off to the full refresh interval (#256)
- ProjectionCatchUpAcrossReplicasTests flakes on the release runner, blocking the 0.13.0 publish (#254)
- Spread processor leases fairly across replicas (#249)

---

## [0.13.0] - 2026-11-17

### Fixed

- The stable head no longer skips an append still open in a multi-tenant store while other tenants'
  appends commit above it; that event was lost to every subscriber. A gap is passed only once the
  database proves no transaction can still fill it, and a held gap is looked at again within
  milliseconds rather than at the next refresh (#251)

### Changed

- ProjectionCatchUp times out on replicas that do not hold the processor lease (#247)
- TelemetryEnabled_false_suppresses_Alberto_append_activities is flaky (#237)

---

## [0.12.0] - 2026-11-15

### Added

- `Alberto.Testing.MessageCollector`: an `IMessageTransport` that records what the outbox relay
  publishes, optionally after delivering to an inner transport. `WaitForPublishedAsync`, by message
  type and tenant or by predicate, returns the message or throws `TimeoutException` (#242)
- `IEventStore.WaitForEventAsync(query, what, predicate?)` in `Alberto.Testing`: waits for an event
  a reactor appends after the command returned, and returns its envelope (#242)

### Fixed

- A release merge commit no longer builds a beta package that the tag run immediately repeats (#239)

---

## [0.11.0] - 2026-11-14

### Fixed

- Projection rebuild cannot advance when ControlLoop:Leases:Enabled is true (#233)
- Per-processor BatchingMode, MaxConcurrency and TraceParenting configuration never reaches the control loop (#232)

---

## [0.10.0] - 2026-11-14

A breaking cleanup of the public surface before 1.0 freezes it. No migrations and no behaviour
changes: an application that compiles against 0.10.0 runs as it did on 0.9.0. Almost all of the
work is adding `using` lines the compiler asks for; [UPGRADING.md](UPGRADING.md) has the tables.

**All ten packages must now be on the same version.** They share internals, so each depends on the
others at exactly `[0.10.0]`. Mixing versions fails at restore instead of at runtime.

### Changed (breaking)

- **Event store reads are split into batch `Read*` and lazy `Stream*`** (#230). The old
  `StreamAsync` and `StreamAllAsync` returned a materialised collection. They are now `ReadAsync`
  and `ReadAllAsync`, with a required `limit`. `StreamAsync` and `StreamAllAsync` return
  `IAsyncEnumerable<IEventEnvelope>` and read as they are enumerated. `await store.StreamAsync(q)`
  becomes `await store.StreamAsync(q).ToListAsync()`, or an `await foreach`.
- **`IEventStoreBackend` extends `IEventStore`** and adds only `ReadAllOfTypesAsync`, which
  replaces `StreamAllOfTypesAsync` and has no default implementation: a custom backend must
  filter. `ShardRoutingEventStoreBackend` is gone; sharding routes at `IEventStore`.
- **`Alberto.Subscriptions` is split by concern** (#230): `Alberto.Checkpoints`, `Alberto.Leases`,
  `Alberto.DeadLetters` and `Alberto.Projections`. The control loop, processors, reactors and
  middleware stay where they were. No type changed shape.
- **`Result`, `Result<T>`, `Problem`, `Decision` and `Decision<T>` moved to `Alberto.Results`**, so
  `using Alberto;` no longer puts a type called `Result` into code that has its own.
- **`DcbModuleBuilder` is `AlbertoModuleBuilder`** (and its `Extensions` class likewise). `DcbQuery`
  and `DcbConflictException` keep their names. The two `ServiceCollectionExtensions` classes are
  `AlbertoServiceCollectionExtensions` and `AlbertoTelemetryServiceCollectionExtensions`; call
  sites are unaffected.
- **Every `CancellationToken` parameter is named `cancellationToken`.** Some were `ct`. Only named
  arguments break.
- **Backend classes are internal**: the Postgres event store backend, lease manager, rebuild
  store, tenant shard map and dead-letter store, and every in-memory class except
  `InMemoryStateStore<T>`. Resolve the interface from the module's keyed services.
  `PostgresStateStore<T>`, `PostgresOutboxStore` and `PostgresCheckpointStore` stay public.
- **The `*Overrides` configuration mirrors are internal**, apart from `RetryOverrides`,
  `HaltOverrides` and `RedeliveryOverrides`. Configuration keys are unchanged.
- **`IProjectionEntity` is getter-only**; the framework stamps an entity through its own setter,
  which may now be private. `Attempt`, `LastError`, `DeadLettered` and `DeadLetteredCount` on the
  middleware contexts have no public setter.

### Added

- **`AddEventStoreBackend` on the module context** (#230). A third-party backend registers itself
  through public API, with append interceptors applied, where it previously needed
  `InternalsVisibleTo`.
- Five streaming-read facts in `EventStoreBackendSpecification` (43 in total). A backend that
  inherits the specification picks them up.

### Removed

- **API nothing in the library used** (#230): `ProcessingResult`; `ITenantProcessorLock`,
  `ITenantLease`, `TenantLease`, `TenantLeaseInfo` and `PostgresTenantProcessorLock`;
  `IProcessorLeaseManager.GetAllLeasesAsync` and `ProcessorLeaseInfo`; the metrics
  `alberto.tenant_locks_acquired` and `alberto.tenant_lock_failures`. The `alberto_tenant_leases`
  table stays in the schema, unused.
- **`Alberto.Testing.Xunit` no longer needs FluentAssertions at runtime.** The specifications
  assert with xUnit.

---

## [0.9.0] - 2026-11-14

Adds .NET 11 and an opt-in query filter that hides inactive rebuild versions from EF projection
reads. No breaking changes and no migrations.

### Added

- **EF projections can filter application reads to the active rebuild version** (#228). Map the
  entity with the new `modelBuilder.ProjectionEntity<T>(processorId, configure)` overload and a
  plain `DbSet` query returns only the rows of the version currently serving reads: no duplicates
  while a shadow rebuild is in flight, no superseded rows after a promotion. The active version is
  resolved in SQL on every query, so a promotion is visible on the next read. Opt out per query with
  `.IgnoreQueryFilters([ProjectionQueryFilters.ActiveVersion])`; other named filters stay applied.
  The filter reads `alberto_projection_rebuild_meta`, so it requires the event store's Postgres
  schema in the same database as the `DbContext`. The existing `ProjectionEntity<T>(configure)`
  overload is unchanged and applies no filter. See [docs/projections.md](docs/projections.md).
- **.NET 11** (#225). Every package now targets `net10.0` and `net11.0`.

### Changed

- Dependencies updated to their latest releases (#225), including Npgsql 10.0.3 and
  OpenTelemetry 1.21.0. EF Core stays on 10.x on both targets until the Npgsql EF provider ships
  11.0.

### Removed (repository only, no package affected)

- The example applications moved to
  [codest-be/alberto-examples](https://github.com/codest-be/alberto-examples), and the operator CLI
  and the parked admin projects were deleted (#226). None of these were published to nuget.org;
  the ten packages are unchanged. [docs/operations.md](docs/operations.md) covers operating a
  store without the CLI.

---

## [0.8.0] - 2026-11-14

A performance release: processors stop reading events they do not handle, and the append, head,
outbox and dead-letter paths drop work they did not need. One migration (008) runs on startup.

**Behaviour change, no code change:** a relay registered through `WithOutbox` without
`relayBatchSize` now claims up to 100 entries per poll, where it claimed 1. A relay that dies
mid-batch redelivers what it had published but not yet marked, so the batch size is the ceiling
on duplicates from one crash. Pass `relayBatchSize: 1` for the old behaviour.
[UPGRADING.md](UPGRADING.md) has the details.

### Added

- **`IEventStoreBackend.StreamAllOfTypesAsync`** (#221). Reads the log for a set of event types.
  It defaults to `StreamAllAsync`, so a custom backend keeps working; the Postgres and in-memory
  backends filter in the store.
- **`IEventStoreHeadBackend.GetStableHeadUpToAsync`** (#219). Bounds the barrier query to the
  window the head just read. It defaults to `GetStableHeadAsync`.
- **`IOutboxStore.MarkDeliveredBatchAsync`** (#219). Marks a batch of claims in one round trip.
  The default loops the single mark.
- **Conformance specifications** (#219, #221) for the three above and for abandoning a due dead
  letter, in `Alberto.Testing.Xunit`.

### Changed

- **Control loops read only the event types they handle** (#221). A processor used to read and
  deserialize every event and discard the ones it had no handler for. The filter now runs in the
  store, and after a short batch the checkpoint moves to the stable head rather than to the last
  event the processor was given.
- **Migration 008 drops three redundant indexes** (#219): `ix_alberto_events_inflight`, which was
  a second copy of the primary key written on every append, and two on
  `alberto_projection_states` that duplicated a surviving one.
- **The outbox relay publishes a batch in order and marks it in one round trip** (#219), and
  `WithOutbox(relayBatchSize:)` defaults to 100, matching `OutboxRelay`. Claiming walks its
  indexes instead of sorting the backlog, and delivered entries are purged in batches of 5,000.
- **The head skips the barrier round trip** when the window it read advanced nothing (#219).
- `[EventType]` lookups and mapped event types are cached, and the append payload reaches its
  `jsonb` parameter as UTF-8 bytes rather than through a string (#219).

### Fixed

- **An abandoned dead-letter retry was claimed again on the next poll** (#219).
  `AbandonRetryAsync` now clears `next_retry_at` when it is still the schedule the claim was made
  on; a schedule written during the retry is kept.
- **In-memory backend: an append that failed validation part-way stored its first events** (#219).
  It now stores nothing.
- Dead-letter writes use the injected `TimeProvider` (#219).

---

## [0.7.0] - 2026-11-04

A reactor that fails because something outside is down now comes back by itself, and a projection
that cannot apply an event stops there instead of skipping it. One migration (007) runs on startup.

**Behaviour change, no code change:** a failing projection no longer dead-letters the event and
moves on; it halts until the event applies, so alert on `alberto.processor.halted > 0`. Reactor
dead letters are redelivered automatically by default, so handlers run again on their own (they
already had to be idempotent for the fast retries). [UPGRADING.md](UPGRADING.md) has the details.

### Added

- **Automatic redelivery** (#216). A reactor or message-subscription dead letter whose error is
  transient or unknown gets a `next_retry_at`, and the dead-letter retry loop picks it up when it
  is due: 1 min, 4 min, 16 min, about 1 h, about 4 h, then 12 h, ten times in all (about 2.7
  days). A failure updates the same row (`redelivery_count`); after the last try, or on a
  permanent error, it stays parked for a manual retry as before. Set it per module
  (`ControlLoop:Redelivery`, `WithControlLoop`) or per processor (`Processors:<id>:Redelivery`,
  `:Retry`, or `ProcessorExecutionOptions`); `Enabled: false` switches it off. Migration 007 adds
  the two columns and a partial index; existing dead letters are not redelivered.
- **`alberto dead-letters` shows the next retry** (#216), or `parked`.
- **Metrics** (#216): `alberto.dead_letter.redeliveries`, `alberto.processor.halts` and the
  `alberto.processor.halted` gauge.

### Changed

- **Projections halt instead of dead-lettering** (#216). After the fast retries a projection stays
  on the failing event and retries it in place (`Halt`: 1 s doubling to 1 min) until it applies,
  reporting itself faulted and unhealthy meanwhile. Each processor has its own loop, so one halted
  projection holds up no other. The outbox handler halts too, so messages keep their order.
  Redelivery or `DeadLetterOnMaxRetries` set on a projection is rejected at startup (`ALB0028`).
- **Fast retries wait on the injected `TimeProvider`** (#216).
- **`DefaultErrorClassifier` unwraps an `AggregateException` inside an exception chain** (#216),
  so a wrapped socket error or timeout counts as transient.
- **`IClaimableDeadLetterStore.ClaimDueAsync`** (#216) has a default body that claims only rows
  marked for retry: a custom store keeps compiling, and redelivers automatically once it
  implements the due-time claim.

---

## [0.6.0] - 2026-10-15

One request is now one trace, from the command through the append, the reactors and the outbox
to the message on the transport. The outbox and the control loop survive failures they used to
die on, and the event registry can be source-generated for Native AOT. Two migrations (005, 006)
run on startup.

**Breaking, for telemetry consumers:** span names, span attributes, metric tags and the stored
trace-context keys changed. Dashboards, alerts, sampling rules and anything reading `_traceId`
from event metadata need updating. **Breaking, for code:** `TraceContext` changed shape, and a
custom `IDeadLetterStore` must keep one entry per processor and event. Each change is described,
with its fix, in [migrating-to-1.0.md](docs/migrating-to-1.0.md) under the IDs given below.

### Added

- **End-to-end tracing** (#211). Appends stamp W3C `traceparent`/`tracestate` into event metadata
  whenever an activity is current, even with Alberto's telemetry off. Outbox entries carry it, and
  `OutboxRelay` opens a `send {MessageType}` producer span and injects its context into the
  transported message, so the broker consumer joins the trace. Reactor and outbox-handler spans
  are children of the append trace; batch spans link every upstream trace (up to 32).
- **Command spans** (#211). `alberto.command {CommandType}` with `alberto.load`, `alberto.decide`
  and append children; the root carries the outcome (`committed`, `rejected`, `conflict`,
  `error`), the retry attempt and the problem codes. Event store reads get an `alberto.read` span.
- **Background spans** (#211). `alberto.poll`, `alberto.checkpoint.save`,
  `alberto.lease.acquire`/`renew`/`release`, `alberto.rebuild`, `alberto.outbox.purge` and
  `alberto.projection.inline`, all roots. Drop them by name in your sampler if you don't want
  them; polls and checkpoint saves arrive at the polling rate.
- **Metrics** (#211). Write-side metrics are tagged by `module`/`shard`, append duration by
  `outcome`, conflicts by `kind`; histograms declare 1 ms–10 s buckets; `alberto.event.age` is
  new. Instruments come from the host's `IMeterFactory` when there is one. The meter is still
  named `Alberto`.
- **Processor liveness health check** (#74). Each module registers
  `alberto-processors-{moduleKey}`: a faulted processor, or one with no heartbeat within
  max(5 s, 5× polling interval), reports Unhealthy. It is active once the host calls
  `AddHealthChecks()`. Experimental (`ALB9002`).
- **Why a processor stopped survives a restart** (#73). A faulted control loop writes the fault
  (when, what, and the event it failed on) to its checkpoint row (migration 005). `alberto status`
  and `alberto checkpoints` show it. A healthy run, a reset or a rewind clears it.
- **Source-generated event registry for Native AOT** (#197, #198, #200). Put
  `[AlbertoEventRegistry(typeof(YourJsonContext))]` on a `partial` class to get a generated
  `Registry` to pass to `WithEvents`; mark evolvers `partial` to get generated dispatch tables
  (ALB3004 warns when one isn't). Opt-in: without the attribute nothing changes. Upcasters gain
  `From<TOld>(int, JsonTypeInfo<TOld>, …)`. See the Native AOT section of the docs.
- **Typed tag extractors** (#180). `EventTypeRegistryBuilder.Add(typeInfo, e => [new("order",
  e.OrderId)])` needs no cast. `EventTypeRegistryVerifier.Verify` in `Alberto.Testing` checks a
  hand-written registry against the `[EventType]`/`[Tag]` attributes.
- **`PostgresOptions.EnsureDatabase`** (#182, default `true`, `Postgres:EnsureDatabase`). Set it to
  `false` to migrate with a role that can only reach its own, existing database. Migrations log
  through `ILogger` instead of the console, and `PostgresMigrator.Migrate(cs, MigrationOptions?)`
  is new for migrating outside the host.
- **Processor leases on the in-memory backend** (#159). `.WithInMemory()` with
  `Leases.Enabled = true` now starts instead of failing with ALB0024.

### Changed

- **Span and attribute names follow OpenTelemetry semantic conventions** (#211, TT-4).
  `Alberto.Append` → `append {module}`, `Alberto.Consume {id}` → `process {id}`; Alberto
  attributes move under `alberto.*`; `messaging.*` and `db.system.name` are added. Spans are no
  longer set to `Ok`, a failed span's status carries no message, and its `exception` event holds
  only `exception.type`. Update trace queries and span-name matchers.
- **Trace context is stored as `traceparent`** (#211, TC-1). `TraceContext` is now
  `(string TraceParent, string? TraceState = null)`; a custom `ITraceContextProvider` must return
  the full W3C value. Old `_traceId`/`_spanId` metadata is still read.
- **Reactors are parented, not linked** (#211, TT-5). Set `TraceParenting = TraceParenting.Link`
  on a processor to keep the old shape.
- **Metric tags** (#211, MX-1). `alberto.processing.errors` tags `error.type` (full type name)
  instead of `exception.type`; `alberto.concurrency.conflicts` now also counts projection
  conflicts, so filter `kind="append"` for the old meaning; `alberto.owned_tenant_count` is one
  series per consumer and module (TT-6). `AlbertoMetrics.Version` is no longer a `const`, and
  `AlbertoMetrics.ProcessActivityName` is gone.
- **Dead letters are unique per processor and event** (#206). Migration 006 removes existing
  duplicates. A custom `IDeadLetterStore` must merge a repeat into the existing entry.
- **A failed outbox publish retries** (#206) up to `maxRetries` (default 5, `relayMaxRetries` on
  `WithOutbox`) before it is parked as `failed`, instead of parking at once. `RetryFailedAsync`
  resets the attempt count. `ExternalMessage` carries `MessageId`, `TenantId` and
  `SourceEventId`.
- `OutboxRelay`'s constructor gains optional `maxRetries` and `logger` parameters (#204, #206).
  Source-compatible; binaries that call it directly need a recompile.

### Fixed

- **`OutboxRelay` no longer stops the host on one store error** (#204). A failed poll is logged
  and retried with backoff from 100 ms to 30 s.
- **Messaging and eventing defects** (#206): checkpoint, lease, head, outbox and dead-letter
  issues found in review, including a `RetryOptions` delay overflow and `Map(...)` accepting a
  null mapper. One known gap: a single event trailing a position gap is picked up on the next
  append rather than on its own.
- `AlbertoMigrationHostedService.StopAsync` no longer throws `ObjectDisposedException` after
  `Dispose` (#181), which `WebApplicationFactory` triggers.
- Flaky EF integration tests on transient Npgsql failures (#190), and a mutation gate that scored
  the same tree differently between runs (#167).

---

## [0.5.0] - 2026-09-26

Stalled subscribers are now reported instead of looking caught up, and appends on Postgres
hold the append lock for less time. No existing public signature changes (#187).

### Added

- **Stable-head stall detection.** With `EnableStableHeadBarrier = true`, any write transaction
  left open on the same Postgres server (an idle-in-transaction session, a long batch, an
  orphaned prepared transaction, even against a different database) freezes the barrier. Every
  processor then stops receiving events while its lag still reads as normal. `EventStoreHead` now
  notices: once the barrier has held the head for 30 seconds without advancing, it logs one
  warning per incident, and when the barrier releases it logs at information level. Queries
  for finding the blocking transaction are in
  [configuration.md](docs/configuration.md).
- **`alberto.head.stalled` gauge**, tagged by `module`: seconds the head has been held by the
  barrier, `0` otherwise. Alert on it; lag alone cannot tell this state apart from being caught
  up. See [operations.md](docs/operations.md#telemetry).

### Changed

- **Postgres appends take one round trip instead of four.** The advisory append lock and the
  append now go out as a single batch in one implicit transaction, instead of `BEGIN` / lock /
  append / `COMMIT`. The lock is still transaction-scoped and still store-wide (per tenant on
  a multi-tenant store), but it is no longer held across network round trips. Measured on
  a laptop against Postgres in Docker: a single append went from 1.2 ms to 0.7 ms, and 32
  concurrent writers on one store went from 770 µs to 500 µs per append. The methodology is in
  [benchmarks/README.md](benchmarks/README.md#concurrency).

---

## [0.4.0] - 2026-09-26

Native AOT and trimming support. Alberto core, Commands, Postgres, Messaging,
Messaging.Postgres and Telemetry now build with `IsAotCompatible` and zero IL2xxx/IL3xxx
warnings, and an explicit event type registry lets an app use Alberto without reflection.
No existing public signature changes; the reflection APIs keep working and are now annotated
`[RequiresUnreferencedCode]`/`[RequiresDynamicCode]`, which only warns consumers that turn the
trim/AOT analyzers on (#178, #179).

### Added

- **Event type registry.** `IEventTypeRegistry` and `EventTypeDescriptor` (id, version,
  `UpcastingNotRequired`, CLR type, `JsonTypeInfo`, tag extractor). Build one by hand with
  `EventTypeRegistry.CreateBuilder().Add(MyJsonContext.Default.MyEvent, tags).Build()`, or by
  reflection with `EventTypeRegistry.FromAssemblies(...)`. Use it with
  `EventSerializer.FromRegistry(registry)` or `WithEvents(registry)` on a module builder.
  Serialization, the version guard, tags on append, upcasting, and reactor/projection/outbox
  reads all go through the registry.
- **Trim-safe overloads:** `PostgresStateStore<TState>(dataSource, JsonTypeInfo<TState>, ...)`,
  `Map(..., JsonTypeInfo<TMessage>)` for outbox message mappings, and
  `AlbertoOptionsOverlay.Overlay(..., bind)`.
- **AOT smoke app** (`tests/Alberto.AotSmoke`), published natively and run against Postgres in
  CI: migrate, tagged append, conditional-append conflict, upcast, reconstitute, async reactor
  and outbox relay.

### Changed

- When no serializer is configured, the fallback in reactors, projections and
  `Evolver.Evolve(envelope)` now reads with the serializer's default options
  (case-insensitive) instead of System.Text.Json's defaults (case-sensitive), so both paths
  agree. In a trimmed or AOT app that fallback throws a message pointing at
  `WithEvents(registry)`.
- Postgres event, dead-letter and outbox metadata is serialized through an internal
  source-generated JSON context. The stored JSON is byte-identical.

### Known gaps

- The registry is hand-written; a source generator and generated evolver tables follow in
  #183. Under AOT the reflection-path tag extractor and the evolver dispatch still use
  `Expression.Compile`, which runs interpreted.

---

## [0.3.0] - 2026-09-16

A named rebuild version, module identity frozen where it used to be mutable, and the decider
and projection specification chains rebuilt as type-level state machines. Three changes here
stop a consumer compiling; none of the rest change how a correct caller already using these
seams behaves.

### Breaking changes

**The rebuild version is a `ProjectionVersion`, not a bare `Func<int>`.** A rebuild version used
to arrive as an unnamed closure, which the docs then had to forbid callers from caching because
nothing about the type said whether it was safe to. `Alberto.Subscriptions.ProjectionVersion`
now carries that meaning itself — `ProjectionVersion.Current`, `.NeverRebuilt`, and
`.From(Func<int>)` for the rare case a caller still needs to adapt a live counter. Every
constructor that took `rebuildVersion` as `Func<int>?` — `EfStateStore`, `InMemoryStateStore`,
`PostgresStateStore` — now takes `ProjectionVersion`, defaulting to `default(ProjectionVersion)`
instead of `null` (#141):

```csharp
// Before
new PostgresStateStore<OrderSummary>(dataSource, rebuildVersion: () => currentVersion);
// After
new PostgresStateStore<OrderSummary>(dataSource, rebuildVersion: ProjectionVersion.From(() => currentVersion));
```

**`MessageMappingRegistry.ModuleKey` is set once, at construction, not after.** The mutable
setter and parameterless constructor let a module key be assigned — or reassigned — after
registration, which is exactly how a sharded module ended up with every shard resolving the
last shard's `EventSerializer`: nothing stopped two shards sharing one registry instance whose
key was overwritten out from under the first. Construct it with the key instead
(`new MessageMappingRegistry(moduleKey)`); `IMessageMappingRegistry.ModuleKey` is now
get-only (#154). `PostgresTenantProcessorLock` gained the matching `moduleKey` constructor
parameter so a lock can be scoped the same way.

**The decider and projection specification DSLs are rebuilt as type-level state machines.**
`Specification<TState>`, `SpecificationBase<TSelf>`, `StatelessSpecification`, and their
`Given`/`When`/`ThenState`/`ThenEmits*`/`ThenFails*`/`ThenProblems`/`ThenResult`/`ThenSucceeds`
methods are gone, along with the equivalent projection-side base types. Each stage of a
specification is now its own class under `src/Alberto.Testing/Deciders/` and
`src/Alberto.Testing/Projections/` (`DecisionAssertions`, `DecisionSpecification`,
`DecisionResultSpecification`, `HistorySpecification` and their projection counterparts), so a
verb is only callable at the stage it makes sense for — calling `ThenState` before `When`, which
used to throw `SpecificationException` at runtime, no longer compiles (#138, #131). `Spec.For`
and `ProjectionSpec.For` are unchanged as the entry points; only what happens after `Given`
moved. If your specs only chain the documented verbs in the documented order, nothing to change
beyond recompiling.

**Two telemetry knobs are removed because neither did anything.**
`TelemetryOptions.RecordEventPayloadSize` / `TelemetryOverrides.RecordEventPayloadSize` never
gated any recording, and `AlbertoMetrics.TenantCooldownCount` was a gauge nothing ever reported
to. Both are deleted rather than fixed in place — a knob that has never worked is not something
a consumer can be relying on. `AlbertoMetrics.RecordTenantOwnership` loses the `cooldownCount`
parameter that fed the deleted gauge (#146).

### Added

- **`ICheckpointInventory.CanEnumerate`.** Whether a checkpoint store can enumerate its
  checkpoints used to be answered by casting to Alberto's own concrete decorator type, which
  broke for any custom `ICheckpointStore` implementation. It's now a capability the store
  answers directly. A custom checkpoint store implementing `ICheckpointInventory` needs to add
  this member (#155).
- **`FencedCheckpointStoreSpecification` and `RebuildCoordinatorFacade`, in
  `Alberto.Testing.Xunit`.** The fencing seam and the rebuild coordinator each had exactly one
  adapter and no conformance suite, so neither could be verified against a third-party
  implementation. Both now have one, alongside the backend conformance specifications that
  already existed (#158, #153).
- **`DeadLetterStoreSpecification` gains coverage for the four `IStateStore`/`IDeadLetterStore`
  behaviours the suite wasn't asking about**, plus `SupportsStreamAll`. The gap wasn't only
  missing coverage: `InMemoryStateStore`'s batch write was not atomic against concurrent
  readers, and the new specification is what caught it (see Fixed) (#157).
- **`ProjectionDeclaration<TState>.Handles(IEvent)`** and **`ProcessorLeaseOptions.EffectiveReplicaId`**,
  two small additions that back the changes above: the former lets a projection answer whether
  it processes an event without folding it, the latter gives a lease its default replica id in
  one place instead of two (#145).

### Fixed

- **`InMemoryStateStore`'s batch write was not atomic against a concurrent reader.** The
  conformance work above (#157) specified atomicity for every `IStateStore`, and the in-memory
  adapter failed it: a reader could observe a batch partway applied. It now writes under a lock
  a reader also takes (#143).
- **A container that loses the rootless-Docker host-port race failed CI as a test failure**
  rather than a retried startup. Every container in the repo now starts through
  `ContainerStartup.StartNewAsync`, which retries the collision instead of surfacing it (#165).
- **The DCB conflict position was recovered by pattern-matching the constraint-violation text
  out of a Postgres error message.** It now comes from a structured field the write path sets
  itself, so a Postgres wording or locale change can no longer silently break conflict
  reporting (#151).

### Changed

Test and release infrastructure only; no effect on the shipped assemblies.

- `Microsoft.SourceLink.GitHub` bumped to 10.0.401, resolving the NU1902 advisory
  (GHSA-23fw-v26w-5fgq) against its transitive `Microsoft.Build.Tasks.Git` dependency. Dev-time
  only (`PrivateAssets="All"`); does not appear in a consumer's dependency graph (#175)
- A failing CI run now names the failing test on the run's summary page instead of requiring a
  log dive (#139)
- Mutation testing's `--since` mode no longer spends budget re-scoring packages the branch
  didn't touch, and the full sweep runs nightly rather than on every push to `main` — both were
  timing out the only public CI runner (#162, #130, #133)
- The command pipeline's conflict-retry loop, previously written once per call site, is now
  written once (#156)
- Telemetry's two activity-listener test classes no longer share OTel's process-wide
  `ActivityListener`, which was making both flaky under parallel runs (#147)
- Leftover projection example tests superseded by the new specifications are removed (#134)

---

## [0.2.0] - 2026-08-03

One deletion from the public surface, a specification DSL that lets a decider be tested as the
pure function it is, and a lost-write fix in zero-downtime projection rebuilds. The deletion is
the only change here that stops a consumer compiling.

### Breaking changes

**`Alberto.Commands.DeciderExtensions` is deleted, and both `DecideAndAppendAsync` overloads
with it.** It was a second, shallower path to what the command pipeline already does, and the
five-argument overload carried a documented footgun: it reconstituted state without the
upcaster chain, so a boundary that touched any event stored at an older schema version threw at
reconstitution rather than upcasting it. The two diagnostics that used to point at it now point
at the pipeline (#104).

Rewrite the call as a pipeline. It threads `EventSerializer.Deserialize` for you, so the
upcaster chain is no longer something a caller can skip:

```csharp
await store
    .Handle(input)
    .Load(boundary, evolver)
    .Decide((cmd, state) => Decider.Decide(state, cmd.OrderId))
    .Commit(ct);
```

### Added

- **`Spec`, a specification DSL for deciders, in `Alberto.Testing`.** A decision function is
  pure — past events in, events or problems out — but nothing in the package made it cheap to
  test as one, so every decider test rebuilt state by calling `Apply` event by event. That is
  not how the pipeline builds state, which meant a fold-order or dispatch bug in the evolver
  could not surface in a decider test at all.

  `Spec.For(evolver)` folds history through the real evolver, `When` runs the decision, and the
  `Then*` verbs assert on the decision rather than on a property of it — `ThenEmits`,
  `ThenEmitsOnly`, `ThenEmitsNothing`, `ThenSucceeds`, `ThenFails`, `ThenProblems`,
  `ThenResult`, and `ThenState`, which folds the emitted events on top of the given ones.
  `Spec.Stateless()` covers a decider with no state. It is framework-neutral: it throws
  `SpecificationException` and never calls an assertion library (#112).

  ```csharp
  Spec.For(new AuthorizePaymentEvolver())
      .Given(Initiated)
      .When(state => AuthorizePaymentDecider.Decide(state, "AUTH-1", Now))
      .ThenEmitsOnly<PaymentAuthorized>(e => e.AuthorizationCode == "AUTH-1")
      .ThenState(s => s.Status.Should().Be(PaymentStatus.Authorized));
  ```

- **`InMemoryProjectionRebuildStore` in `Alberto.InMemory`, and
  `ProjectionRebuildStoreSpecification` in `Alberto.Testing.Xunit`.** The rebuild seam had a
  single adapter, so every test of the most intricate behaviour in the store — shadow loop,
  pinned version, promote, abort, grace-period sweep — needed Testcontainers and a real clock.
  Both adapters now answer one conformance specification, alongside the five that already
  existed (#103).

- **`MaxAutoPrepare` and `AutoPrepareMinUsages` on `PostgresOptions` and `PostgresOverrides`.**
  Npgsql's automatic statement preparation is now configurable per module, from the work that
  took reflection and row-at-a-time SQL out of the per-event hot paths.

### Fixed

- **Projection rebuild promotion could lose events appended during the flip.** A promotion has
  two writers to the projection and `PromoteAsync` stopped only the shadow one: it read both
  checkpoints, guarded on the shadow having caught up, and then flipped — while the live loop
  kept consuming. An event that arrived in that window was consumed by the live loop against
  the version about to be superseded, so the promoted version never received it. That is a lost
  write, not a slow one, and it is why the end-to-end test failed roughly one run in five under
  parallel load. The live loop is now parked across the flip (#127).

### Changed

Test and release infrastructure only; no effect on the shipped assemblies.

- Test quality is measured and enforced on pull requests: mutation testing plus a coverage
  gate (#117)
- 22 private fakes across the test suite are replaced by the shipped `Alberto.Testing`
  adapters, which take a `TimeProvider` instead of reading the wall clock and are held to their
  contracts by the conformance specifications (#102)
- The CLI runs through the `IAdminReader`/`IAdminOperator` seam rather than past it, and its
  commands are reachable through an interface, so they can be tested without a process
  (#100, #101)
- Four tests that read shared process state or raced their own timing are fixed: console output
  captured from parallel siblings (#121, #113), a listener reconnect wait that could end before
  the pulse it waited for (#119), and a lease-expiry test racing its own 100 ms lease (#115)
- CI, benchmarks, and the release and policy workflows run on the organisation's isolated
  self-hosted runners (#86, #123, #125)
- The public API promotion in `apply-release.py` reads `*REMOVED*` markers rather than copying
  them into `PublicAPI.Shipped.txt`, where `RS0024` rejects them. This is the first release to
  delete public API, so it is the first one the omission could affect — it made the release pull
  request fail to build the package it was preparing

---

## [0.1.4] - 2026-08-02

One behavioural change, in a default. No public API moves, and nothing a consumer wrote stops
compiling.

### Changed

- **`Checkpoints:OrphanPolicy` now defaults to `Warn` in every environment, production
  included.** It previously resolved to `Warn` in `Development` and was escalated to `Strict`
  everywhere else, so a checkpoint that no declared processor claimed would stop the host from
  starting.

  An orphan has two causes and the check cannot tell them apart: a **renamed** processor, whose
  new id replays the log from position zero, and a **deleted** one, whose row is inert. The
  second is routine, which made the old default turn an ordinary processor deletion into a
  failed deploy — surfacing at container promotion as a health-check failure rather than as the
  configuration problem it was, and recoverable only by editing production configuration or
  deleting rows by hand on a live database.

  `Warn` still logs every orphan at startup by name, along with the
  `alberto ops checkpoint rename` command that carries the old position over, so the rename case
  is still reported. The only difference is that the report is no longer an outage.

  **To keep the old behaviour, set the policy explicitly.** It is honoured in every environment,
  and per-environment configuration now expresses "strict on my machine and in CI, warn in
  production" directly (#96):

  ```json
  { "Alberto": { "Modules": { "orders": { "Checkpoints": { "OrphanPolicy": "Strict" } } } } }
  ```

---

## [0.1.3] - 2026-08-02

No behavioural change to any package. One documentation correction reaches consumers through
IntelliSense; everything else is release process, recorded here because this file is the
project's release record.

### Fixed

- `Evolver.Reconstitute`'s documentation pointed at a serializer-threaded overload that is
  `internal`, so the call it suggested could not compile. It now names the two routes that are
  actually reachable. `CommandPipeline.Load` and `DeciderExtensions.DecideAndAppendAsync`,
  both of which thread `EventSerializer.Deserialize` for you.

### Changed

Release process only; no effect on the shipped assemblies.

- Every release now has a changelog section, and every pull request must link an issue whose
  milestone names the version it ships in. Versions are targeted rather than fixed forward:
  a patch for an older line is released from that line's `release/**` branch (#77)
- The version a release carries is the milestone's title, not something derived from commit
  history and labels. There were previously two sources for it and they could disagree
  silently (#83)
- The GitHub release is created from this file when a version tag is pushed, rather than
  written by hand afterwards (#81)
- The packable package set is read from `.github/packages.txt` everywhere it is enumerated, so
  the pack loops cannot drift apart. The publish workflow's allowlist stays deliberately
  separate as an independent second statement of what may reach nuget.org (#85)

---

## [0.1.2] - 2026-08-01

### Added

- A package icon, now shown on the nuget.org listing for all ten packages.

---

## [0.1.1] - 2026-08-01

### Fixed

- The package README was not declared in the `.nuspec`, so the nuget.org listing for every package
  rendered empty. Also sets expectations for an early release on the listing itself.

---

## [0.1.0] - 2026-08-01

First version published to nuget.org. Everything below is the delta from `0.1.0-beta`.

### Breaking changes

For full migration guidance see [docs/migrating-to-1.0.md](docs/migrating-to-1.0.md).

**net9.0 target removed.** All seven core libraries now ship `net10.0` only. Projects that
multi-target net9.0 must upgrade to net10.0 or pin to an earlier beta.

**Public surface narrowed.** `FencingContext`, `ConsistentHashRing`, `FunctionalReactor<T>`,
and `DeadLetterRetryLoop` are now `internal`. `AlbertoStore.FoldWithPosition<TState>` and
`ReconstituteWithPosition<TState>` are `internal`; use `AlbertoStore.Fold<TState>` and
`Reconstitute<TState>` instead. `IReact<TEvent>` and `AsyncReactor<TReactor>` are deleted;
use `ReactTo<TEvent, THandler>(h => h.Method)` on the module builder instead.

**`EventEnvelopeExtensions.ParseEvent<T>` removed.** The extension method bypassed registered
upcaster chains. It carried `[Obsolete]` for part of this cycle and is now deleted; with no
public members left, `EventEnvelopeExtensions` itself is `internal`. Inject `EventSerializer`
and call `serializer.Deserialize(envelope)` instead.

**`IStateStore<TState>.LoadManyAsync` return type changed.** Now returns
`Task<IReadOnlyDictionary<TKey, TState?>>` (was `Task<Dictionary<TKey, TState?>>`).

**`IEventProcessor.IsActive` and `IsRebuilding` are now getter-only.** Remove any code that
sets them directly; the framework sets them.

**Record positional constructors removed.** `DeadLetterEntry`, `ProcessorExecutionOptions`,
and `ProjectionStoreContext` no longer expose positional constructors. Switch to the
named-property form: `new DeadLetterEntry { ... }`.

**`ExternalMessage` and `OutboxEntry` gain routing fields.** `Destination` (required,
`string`) and `RoutingHint` (optional, `string?`) are new properties. Existing construction
sites that create these records without named properties will fail. **Run migration 027
before deploying the new binary.** It adds the two columns to `alberto_outbox_entries`.

**`IEventEnvelope.CreatedAt` and admin record timestamps changed to `DateTimeOffset`.**
`IEventEnvelope.CreatedAt`, `ProcessorInfo.UpdatedAt`, `CheckpointInfo.UpdatedAt`,
`DeadLetterInfo.FailedAt`, `ProjectionState.UpdatedAt`, `AdminTenantLease.ExpiresAt`, and
`ActiveProcessorLease.ExpiresAt` were `DateTime`/`DateTime?` and are now `DateTimeOffset`/
`DateTimeOffset?`.

**Leading-underscore tag concepts reserved.** `EventTag` and `[Tag]` now throw
`ArgumentException` for any concept starting with `_`. Alberto writes `_version:N` on every
event to record its schema version, and the whole prefix is reserved so later framework tags
cannot collide with application ones. Application tags using a leading underscore must be
renamed.

**Metric tag shapes for sharded modules.** The `module` dimension of `alberto.dead_letters`,
`alberto.retries`, and `alberto.processor.lag` no longer carries a combined
`"{moduleKey}#{shardId}"` string. It now splits into two dimensions: `module` and `shard`.
Custom dashboards built on the old combined value need updating.

**`tenant.id` removed from the tenant-lock counters.** `alberto.tenant_locks_acquired` and
`alberto.tenant_lock_failures` are now tagged by `consumer.id` only. A tenant id is unbounded, and
every distinct tag combination is a time series the SDK holds for the life of the process, so the
old shape cost one series per tenant per replica per counter. Queries that grouped or filtered by
`tenant.id` need rewriting: aggregate by `consumer.id`, or use traces for the per-tenant question.

**Command pipeline reshape.** `Persist`/`PersistUnconditionally` renamed to `Commit`/`CommitUnconditionally`.
`NoValidation()` removed (validation was always optional). `Decide` is now synchronous; use the new
`Enrich` stage for async work before the consistency boundary. `LoadUnder` added for the case where
the boundary is only discoverable during the load itself. `AlbertoStore` is now registered as a
keyed scoped service (`GetRequiredKeyedService<AlbertoStore>(moduleKey)`). Two new terminals:
`TryCommit` (returns a failed `Result` rather than throwing) and `RetryOnConflict(n)`.

**`AddAlbertoStore` removed.** Use `WithEventsFrom(assembly)` inside the `AddAlberto` callback
instead.

**Deprecated projection and decision APIs removed.** `DecisionResult<TEvent>`, the
`Projection<TState>` base class and all associated reflection-dispatch infrastructure
(`IProject<,>`, `ProjectionDispatcher<TState>`, `AsyncProjection`, `InlineProjection`,
`EfInlineProjection`) have been deleted. Use `DeclareProjection.For<TState>(...)` and
`Decision`/`Problem` instead.

**Declarative configuration pipeline (0.x → 1.0).** `DcbModuleBuilder.Services` removed.
`Action<TOptions>` mutators replaced by `Func<TOptions, TOptions>` (`with`-expression style).
`ControlLoopBuilder` deleted; use `WithControlLoop(o => o with { ... })`. `WithMiddleware` /
`WithBatchMiddleware` replaced by module-level `AddConsumeMiddleware` / `AddBatchConsumeMiddleware`.
`ReactTo<TEvent, THandler>` now derives its processor id from the handler type name when
`processorId` is omitted: audit existing checkpoint keys before deploying. `Checkpoints:OrphanPolicy`
defaults to `Strict` outside a `Development` environment.

**Projection rebuild cycle.** Projection state is now versioned. `AddProjection` takes a
`ProjectionStoreContext` (not `IServiceProvider`). EF projection entities require a
`(DocumentId, RebuildVersion)` composite key. `IProjectionStateClearer.ClearAsync` →
`ClearVersionAsync(int, ct)`. `alberto ops rebuild` gained `start|status|promote|abort`
subcommands.

**Outbox claim leases.** `IOutboxStore.GetPendingAsync` replaced by `ClaimPendingAsync`;
completion requires an `OutboxClaim` token. Migration 016 adds claim columns to the outbox table.

**Command decisions require an observed DCB position.** `DecidedPipeline.Persist(DcbQuery, ct)`
replaced by `Persist(DcbQuery, long expectedPosition, ct)`.

**Core and operator correctness hardening.** PostgreSQL schema names restricted to
`^[a-z_][a-z0-9_]*$` (fail `ALB1005` otherwise). `GetTenantLeasesAsync` replaced by
`GetTenantLeaseInventoryAsync`. `PostgresAdminDataAccess.SetCheckpointAsync`/
`ResetCheckpointAsync` replaced by atomic `RenameCheckpointAsync`.

**`ReactTo` arity-ladder overloads removed.** Six typed-dependency overloads deleted;
use the factory form `ReactTo<TEvent>(Func<IServiceProvider, Func<TEvent, ct, Task>>, ...)` instead.

**`IEventStoreBackend` method renames + `IEventStoreHeadBackend` split.** `Stream`/`StreamAll`/
`Append`/`GetLastPosition` renamed with the `Async` suffix. `GetPositionsAsync` and
`GetStableHeadAsync` moved to a new `IEventStoreHeadBackend` interface.

**`[Tag]` no longer valid on bare primary-constructor parameters.** Use `[property: Tag(...)]`.

**Outbox transport lifecycle ownership.** Once Alberto calls `IMessageTransport.StartAsync`, it
now calls `StopAsync` even if startup throws after partial initialization. Cleanup is bounded to
30 seconds, and one transport instance reused across `WithOutbox` registrations has one shared
lifecycle. Transport implementations must tolerate partial-start cleanup, finish promptly when
cancelled, and support concurrent publishing when an instance is shared. Polling-store failures
now fault the relay instead of being retried indefinitely.

**Telemetry no longer emits tag values or exception text by default.** The `event.appended`
span event carried `event.tags` as the full `order:8f21,customer:4471` list, and the append and
consume paths set `exception.message` / `exception.stacktrace` as plain span attributes. A DCB
tag value is a domain identifier, and an exception message carries whatever the thrower put in
it (Npgsql's include the failing SQL), so a trace exporter was receiving business data either
way. `event.tags` now lists the distinct *concepts* (`order,customer`), which is what identifies
the boundary the append was checked against; opt the ids back in with
`TelemetryOptions.RecordEventTagValues = true`. Exceptions go through `Activity.AddException`,
which puts them on an exception span event that a collector can drop or scrub as a unit.
Trace queries reading `event.tags` or the `exception.*` span attributes need updating.

**`BatchedEfProjection<TDbContext, THandler>` and `IEfBatchHandler<TDbContext>` removed.** A
public pair with no registration path (there was never an `AddBatchedEfProjection`), so reaching
them meant hand-registering into keyed DI, which produced no `RebuildableProjection`: a rebuild
would skip the processor entirely and leave it permanently diverged from every projection that
promoted. It also had no `LastProcessedPosition` guard, so a crash between its `SaveChanges` and
the checkpoint write replayed the whole batch into the handler. Use `AddEfProjection`, which is
idempotent per document, participates in rebuilds, and is itself an `IBatchableProcessor`:
a batch still becomes one `SaveChanges` per tenant run.

**`IDeadLetterStore` split: retry claims moved to `IClaimableDeadLetterStore`.**
`ClaimRetryRequestedAsync`, `CompleteRetryAsync` and `AbandonRetryAsync` are no longer members of
`IDeadLetterStore`. They required an atomic claim-and-fence that a store backed by a file, a log,
or an HTTP endpoint cannot honour, so every such store had to implement three methods it could
only throw from. They now live on the optional `IClaimableDeadLetterStore`, which both shipped
stores implement. A store that does not implement it still records, counts, reads and clears dead
letters; what it loses is the automatic retry loop, and the host now logs a warning naming the
store type at startup rather than leaving an operator watching a retry flag that never clears.
The conformance suite splits the same way: `DeadLetterStoreSpecification` keeps the core
requirements, `ClaimableDeadLetterStoreSpecification` adds the claim ones.

**`AddEfProjection` on a tenant-enabled module now requires a uniqueness declaration.** An EF
projection is keyed by `(DocumentId, RebuildVersion)`, the only two columns `IProjectionEntity`
has, so neither the async store nor the inline path can add a tenant predicate. On a module that
declared `.WithTenancy()` that is only correct if two tenants can never produce the same document
id. Registration now refuses the combination with `ALB0027` unless the call passes
`documentIds: EfDocumentIdUniqueness.AcrossTenants`. Single-tenant modules are unaffected.

**`EventSerializer.Deserialize` refuses an uncovered schema-version gap.** Reading an envelope
stored below the version its CLR type declares now throws `InvalidOperationException` instead of
deserializing the older payload straight into the current shape, where every member added since
would take its CLR default. `ALB0018` already caught this at startup, but only on the DI path; a
serializer built by hand never met the validator. Waive the gap at the declaration site with
`[EventType("slug", Version = N, UpcastingNotRequired = true)]` when the bump only added optional
members whose defaults are already right for older events. `ALB0018` honours the same flag.

**PostgreSQL append advisory-lock key widened to 64 bits.** The append lock moved from
`pg_advisory_xact_lock(1, hashtext(key))` to `pg_advisory_xact_lock(hashtextextended(key, 0))`.
No schema change, but **two application versions appending to the same database concurrently take
locks in different key spaces and do not serialize against each other**, so the DCB conflict check
is unprotected for the length of the overlap. Drain or stop the old version before starting the
new one; see [docs/migrating-to-1.0.md](docs/migrating-to-1.0.md) for the rollout note.

**The admin surface does not ship in 1.0.** `Alberto.Dcb.Admin` is no longer published to nuget.org,
and the PostgreSQL implementation of it moved out of the `Alberto.Dcb.Postgres` package into a new,
also-unpublished `Alberto.Dcb.Postgres.Admin`. `IAdminReader`/`IAdminOperator` are the contract the
admin front doors on `feature/admin-surface` are built on, and shipping them at 1.0 would freeze that
abstraction under semver before anything that consumes it exists. Both projects still build, are in
the solution, and are referenced by `tools/Alberto.Cli`. The operator CLI is unaffected, and so is
every consumer that only ever used the CLI.

The concrete break is for anyone referencing `PostgresAdminDataAccess`, `PostgresAdminOperator` or
`AddAlbertoPostgresAdmin` from the `Alberto.Dcb.Postgres` **package**: those 33 members are gone from
it. Their namespace is unchanged (`Alberto.Dcb.Postgres`), so no `using` needs editing, but the types
now live in an assembly you can only get by project reference. Build the CLI from source, or wait for
the admin surface to be unparked after 1.0.

**Delivered outbox entries are now deleted after 7 days by default.** `WithOutbox` registers an
`OutboxRetentionService` that sweeps hourly and deletes `delivered` entries older than
`deliveredRetention`. Nothing removed them before, so **the first sweep after upgrading faces every
delivered entry the table has ever held**; on a large table that one DELETE can be long. Purge it
once from the CLI during a quiet window first (`alberto ops outbox purge --before <timestamp>`), or
start with a wide `deliveredRetention` and walk it down. Pass `Timeout.InfiniteTimeSpan` to keep
delivered entries forever. Do that if the table is your integration audit trail. Only `delivered`
entries are ever eligible; `pending`, `processing` and `failed` are work, not history, and are never
removed by age. **Run migration 034 before deploying the new binary.** It adds the partial index on
`delivered_at` the sweep needs, without which the DELETE is a sequential scan.

### Changed

- **Breaking: everything renamed from `Alberto.Dcb.*` to `Alberto.*`.** Package IDs, assemblies,
  namespaces and directories all moved together. `Alberto.Dcb` is now `Alberto`,
  `Alberto.Dcb.Postgres` is now `Alberto.Postgres`, and so on for all ten packages. Types whose
  names contain `Dcb` (`DcbQuery`, `DcbModuleBuilder`) are unchanged.
- **Breaking: `Alberto.Dcb.Postgres.Messaging` is now `Alberto.Messaging.Postgres`.** Package
  segments now read feature-first, matching `Alberto.Testing` / `Alberto.Testing.Xunit` and .NET
  convention generally.
- **Breaking: the command pipeline moved out of the core namespace.** `AlbertoStore`,
  `CommandPipeline<T>`, `BoundPipeline<T,S>`, `UnboundPipeline<T,S>`, `BoundDecision`,
  `UnboundDecision`, `DeciderExtensions` and `AlbertoStoreBuilderExtensions` now live in
  `Alberto.Commands`. `Result`, `Decision` and `Problem` are core types and stay in `Alberto`.
  Call sites need `using Alberto.Commands;`.
- **Breaking: existing PostgreSQL stores cannot be upgraded across this rename.** DbUp records
  each executed migration in `schemaversions` by its embedded-resource name, and those names
  carry the assembly name. Every script's recorded name changed, so DbUp sees all 34 as pending
  and a replay against a migrated database fails. Drop and recreate any store created before
  this version. No bridging script is provided; there were no published packages and no external
  consumers at the time of the rename.
- **Breaking: the OpenTelemetry meter and ActivitySource are now named `Alberto`**, not
  `Alberto.Dcb`. Update any collector filter, dashboard or alert that matches on the old name.

### Added

- **A backup and recovery page.** [docs/backup-and-recovery.md](docs/backup-and-recovery.md) states
  which tables are truth and which are derived, and what restoring them from different points in
  time silently invalidates. The failure it exists to prevent: checkpoint writes are monotonic
  (`GREATEST`), so a checkpoint restored *ahead* of the log head never rewinds and never errors. The
  processor waits for a position the log has not reached again yet and skips everything in between,
  with nothing logged. `alberto ops checkpoint set` is the only way back. Alberto still ships no
  backup tool of its own; `pg_dump` and PITR are the whole mechanism, and this documents the part a
  generic database backup policy does not know about.
- **The outbox no longer grows forever, and its ordering guarantee is written down.**
  `WithOutbox` gains `deliveredRetention` (default 7 days, `Timeout.InfiniteTimeSpan` to disable)
  and `retentionSweepInterval` (default 1 hour), honoured by a new `OutboxRetentionService`. It is
  deliberately a separate hosted service rather than a step on the relay's loop: a purge that takes
  seconds would otherwise be seconds in which nothing is published. It waits out a full interval
  before its first sweep, several replicas sweeping at once is safe, and a failed sweep is logged
  and retried rather than faulting the host. `alberto ops outbox purge --before <timestamp>` does
  the same delete on demand and records an `admin-outbox-purged` audit event;
  `IAdminOperator.PurgeOutboxAsync` is the operation behind it. Migration 034 adds the partial index
  on `delivered_at` that keeps the sweep off a sequential scan.
  Separately, [docs/reactors-and-outbox.md](docs/reactors-and-outbox.md#ordering-there-isnt-any) now
  states plainly that outbox delivery is **unordered**. `created_at` is transaction-start time with
  no tiebreaker, retries re-deliver late, and `FOR UPDATE SKIP LOCKED` hands concurrent relays
  disjoint batches, and points at `ExternalMessage.RoutingHint` as the per-entity ordering hook for
  transports that have partition keys, message-group ids or routing keys. No behaviour changed
  there; it was true before and undocumented.
- **A conflict that outlives `Commit`'s retries now reaches the client as a coded error.**
  `Commit` retries a `DcbConflictException` up to its attempt limit and then rethrows; the example
  slices' `OrThrow` awaited that bare, so a boundary that stayed contended surfaced as an unhandled
  exception: a 500 with no code on it, which is the worst error on the documented happy path.
  `OrThrow` now catches it and raises the same `Problem` a `TryCommit` would have returned, so
  `Handle → Load → Decide → Commit → OrThrow` stays the shape a slice is written in and
  `TryCommit` stays what it was for: branching on the failure rather than reporting it.
  `DcbConflictException` gains `ProblemCode` (`"dcb.conflict"`) and `ToProblem()` so both paths
  render one shape and callers branch on a constant. `Problem.Details` now reach GraphQL as error
  extensions instead of being dropped, which is how `expectedPosition` and `conflictingPosition`
  get to a client deciding whether to retry.
- **Every destructive CLI command is now recorded.** Every mutation in `alberto ops` routes
  through `IAdminOperator`, which appends an admin event to `alberto_events` in the same
  transaction as the change. Previously `checkpoint set`, `checkpoint reset`, `checkpoint rename`,
  `dead-letters dismiss`, `dead-letters retry` and `tenants release` reached past it to the
  underlying stores and left no trace; only `retry-rewind` and the three rebuild verbs were
  audited. `IAdminOperator` gains `RenameCheckpointAsync` and `MarkDeadLettersForRetryAsync` (and
  two matching event types, `admin-checkpoint-renamed` and `admin-dead-letters-marked-for-retry`)
  so the two commands that had no operator-level equivalent now have one. The recorded operator id
  is the CLI's OS user name: attribution for a cooperating team, not authentication; database
  credentials remain the access control. See
  [docs/operations.md](docs/operations.md#what-a-mutation-records).
- `TelemetryOptions.RecordEventTagValues` (default `false`): opts append spans back into
  carrying tag values alongside tag keys, for a development environment or a collector inside
  the same trust boundary as the database.
- **Public API tracking on every shipped package.** Each project under `src/` now carries
  `PublicAPI.Shipped.txt` / `PublicAPI.Unshipped.txt`, and `Microsoft.CodeAnalysis.PublicApiAnalyzers`
  fails the build on a public symbol that is not declared in them. Adding or removing public API
  is now a reviewable diff rather than something that can slip out in a patch release.
- **Backend conformance suite additions** (`Alberto.Dcb.Testing.Xunit`): three new requirements
  for third-party `IEventStoreBackend` implementations: `EventType.Version` must be derived from
  the stored `_version` tag on read; malformed JSON must be rejected at append; and a payload
  containing a NUL byte must be rejected rather than silently truncated. Payload round-trip is
  asserted for semantic JSON equality, not byte equality, so a backend storing into `jsonb` is
  not required to preserve key order or insignificant whitespace.
- `ALB2001`: a Roslyn analyzer shipped inside `Alberto.Dcb.Commands` that warns when a command
  pipeline is built and then discarded, which appends nothing. Referencing the package is all that
  is needed. Assigning the pipeline to a variable, or writing `_ =`, is not reported. See
  [docs/configuration.md](docs/configuration.md#compile-time-codes-alb2xxx).
- `ALB0026`: `AddAlberto` now refuses a module key that was already registered, instead of
  overlaying the first module's options and starting a second set of control loops that race on
  its checkpoint. The rejected call registers nothing.
- `ALB0027`: `AddEfProjection` refuses a tenant-enabled module unless the call declares
  `EfDocumentIdUniqueness.AcrossTenants`. Raised from the deferred registration callback, so
  `.WithTenancy()` is seen whether it is chained before or after the projection.
- `IClaimableDeadLetterStore` and `ClaimableDeadLetterStoreSpecification`: the optional
  claim-and-fence capability split out of `IDeadLetterStore`, and its conformance suite.
- `EfDocumentIdUniqueness`: what a caller guarantees about the document ids an EF projection
  declaration produces on a tenant-enabled module.
- `EventTypeAttribute.UpcastingNotRequired`: states that events stored at an older version of
  this type deserialize correctly into the current shape without an upcaster. Honoured by both
  `ALB0018` and `EventSerializer.Deserialize`. Defaults to `false`, which is the safe answer.
- `DcbConflictException(string, long, long, DcbQuery, Exception)`: keeps the provider exception
  *and* the conflict details, for a backend that learns of a conflict from its database.
- `ILogger` parameter on `ConsumeMiddlewares.RetryAndDeadLetter` (optional, matching the batch
  overload): surfaces a dead-letter write that failed and was dropped.
- **Extension-point contract freeze.** `ExtensionPointContractTests` pins the abstract member set
  of every interface Alberto expects to be implemented outside this repository, so a member added
  after 1.0 must ship with a default implementation or move to its own optional interface. See
  [CONTRIBUTING.md](CONTRIBUTING.md).
- Event schema versioning: `[EventType("slug", Version = N)]`, the framework-managed `_version:N` tag,
  `UpcasterRegistry`, and the `DeclareUpcaster.For<T>(...).From<TOld>(...).Build()` fluent API.
  See [docs/events.md](docs/events.md) for the full guide and known limits.
- `ExternalMessage.Destination` and `ExternalMessage.RoutingHint` routing fields on outbox messages.
- `CachingCheckpointStore` now implements `ICheckpointInventory` (flushes in-memory state before listing).
- `[Experimental("ALB9001")]` on all public sharding types: makes the experimental status visible at compile time.
- EF projection processor ID validation: `AddEfProjection` rejects IDs containing `:` or `#` and reserved words.
- `ALB0017` validation code: shared in-memory backend combined with `.WithTenancy()` (singleton/scoped lifetime conflict).
- `WithEventsFrom(assembly)` replaces `AddAlbertoStore` (chained from the module builder).
- `TryCommit` and `RetryOnConflict(n)` terminals on the command pipeline.
- `Enrich` pipeline stage for async enrichment before the consistency boundary.
- `LoadUnder` for caller-controlled boundary + state loading in one step.
- Zero-downtime projection rebuilds via `WithRebuilds()` + `alberto ops rebuild start|status|promote|abort`.
- `InlineProjectionExhaustedException` wraps EF inline projection retry exhaustion.
- `IEventStoreHeadBackend` interface extracted from `IEventStoreBackend`.
- `IEventStoreConfigurator` extracted from `IEventStore` for setup-time registration methods.
- `IAlbertoBackendDescriptor` for backend-specific descriptor extensions.
- Multi-database tenant sharding (`WithTenancy(t => t.AcrossPostgresDatabases(...))`);
  shard management via `alberto shards list|where|assign`.
- `alberto ops checkpoint rename` for safe in-place checkpoint key migration.
- `ProcessorId.For<THandler>()` derives processor ids from type hierarchy + `[ProcessorId]` attribute.
- `Checkpoints:OrphanPolicy` configuration key (`Strict`, `Warn`, `Ignore`).
- `ProjectionVersions.LiveVersion` for reader-side version resolution.
- `TimeProvider` seam throughout the async machinery (control loop, dead-letter retry, caching checkpoint store, rebuild sweep).
- Rebuild version reclaim after a configurable grace period (`ReclaimGracePeriod`).
- Stable-head query index on PostgreSQL backend.
- Fenced checkpoint writes on lease generation.
- Projection wait in subscription helpers instead of fixed sleeps.
- CI code coverage collection.

### Removed

- The operator CLI is no longer published as a NuGet tool. It had not packed since the
  `IsPackable` default changed, and it is not part of the 1.0 surface. Run it from the repo with
  `dotnet run --project tools/Alberto.Cli`.
- `BatchedEfProjection<TState>` and `IEfBatchHandler<TState>`. See Breaking changes above.
- Wildcard concept-tag boundaries removed from the query DSL and the PostgreSQL backend.
  Use explicit per-concept tag boundaries instead.
- `TenantEventStoreDecorator.StreamAll` now throws `InvalidOperationException` in multi-tenant mode
  (was silently returning events for all tenants).
- `BufferedCheckpointStore` (was internal and never constructed; `CachingCheckpointStore` was
  always the live implementation).
- `PostgresEventStore` and `InMemoryEventStore` concrete types (merged into `EventStore`).

### Fixed

- A failed dead-letter write took the whole processor down with it. The store write at the end of
  the retry chain was unguarded on the single-event path, so a transient database blip threw out
  of the middleware chain, faulted the processor, and held the checkpoint: re-delivering every
  healthy event in that window on the next pass, and on every restart after it. The write is now
  retried three times and then dropped with an error log naming the event and processor: losing
  one dead-letter entry is strictly safer than re-delivering healthy events forever. Cancellation
  still propagates, because a shutdown is not a failed write. Both the single-event and batch
  middlewares route through the same helper.
- Every PostgreSQL DCB conflict reported `ConflictingPosition` and `ExpectedPosition` as `-1` and
  `Query` as `DcbQuery.Empty`, which renders as `*`, indistinguishable from a real conflict
  against an all-events query. The backend threw the two-argument `DcbConflictException(message,
  inner)` overload, discarding details it was holding. It now reports the expected position and
  query it was given, parses the conflicting position out of the server's `RAISE EXCEPTION`
  message, and keeps the server's own wording (which names *which* arm of the boundary matched)
  alongside them.
- The PostgreSQL append advisory lock hashed its key to 32 bits, so two unrelated tenants'
  appends could share one lock: by the birthday bound, ~0.6% chance of some colliding pair at 10k
  tenants, 50% at 77k. Never a correctness problem: a shared lock over-serializes and never
  under-serializes, but an invisible throughput cliff on the headline multi-tenant feature, with
  no error, no log line and nothing in telemetry to point at it. The key is now 64-bit
  (`hashtextextended`), which moves the same bound to under 1 in 10¹⁰ for a million tenants.
- Inline EF projections neither filtered nor stamped `RebuildVersion`. Register the same entity
  as both inline and async, start a rebuild of the async side, and the table holds `(docId, v1)`
  and `(docId, v2)` at once. The unfiltered load returned both and threw a duplicate-key
  `ArgumentException` out of the caller's `AppendAsync`, for the entire rebuild window. Reads are
  now filtered by the live version and writes stamp it, exactly as `EfStateStore` does, with the
  version resolved once per attempt so a promotion landing mid-write cannot split the load, the
  upserts and the deletes across two versions.
- The in-memory backend accepted payloads the PostgreSQL backend rejects and returned them
  unchanged, so a suite that passed in memory could fail against a real database. It now
  validates `EventData` as JSON, rejects a NUL byte in the payload or in metadata (`jsonb`
  accepts neither), and re-emits the payload in canonical form: duplicate keys collapsed,
  keys sorted, insignificant whitespace dropped, the way `jsonb` does.
- The in-memory backend aliased the caller's tag and metadata collections into the stored
  envelope, so mutating the collection after appending changed what the store returned.
  Both are now copied, matching PostgreSQL, which rebuilds them from the row it read.
- Dead-letter middleware now preserves tenant identity, tags, metadata, and the original event
  timestamp; PostgreSQL dead-letter and outbox adapters derive tenancy from the migrated schema
  instead of trusting an optional caller flag.
- `DcbQuery` and built projection declarations now snapshot their input collections, preventing
  caller or builder mutations from changing a live query/processor declaration.
- The CLI now rejects malformed, unknown, or partial shard configuration and applies one
  non-interactive-safe confirmation gate before destructive fan-out operations.
- Control loop faults and holds its checkpoint on a pipelined handler failure that coincides
  with shutdown (previously the checkpoint could advance past the failed event).
- Schema SQL injection vector via unquoted schema identifier interpolation (now validated against
  an allowlist and quoted at the DDL/DML call sites).
- Tenant context not scoped to the active request on multi-tenant `AlbertoStore`.
- Stale outbox relay no longer silently overwrites a newer claim on completion.
- `EfStateStore.ApplyChangesAsync` now commits atomically and surfaces `ConcurrencyConflictException`
  after bounded retries (previously could silently swallow write failures).
- Dead-letter reads were not scoped to the active tenant.

---

## [0.1.0-beta]

Initial beta release. Core DCB event store abstractions, PostgreSQL backend, in-memory
backend, command pipeline, EF Core projection support, transactional outbox, and
OpenTelemetry instrumentation.

[Unreleased]: https://github.com/codest-be/alberto/compare/v0.22.0...HEAD
[0.22.0]: https://github.com/codest-be/alberto/compare/v0.21.0...v0.22.0
[0.21.0]: https://github.com/codest-be/alberto/compare/v0.20.0...v0.21.0
[0.20.0]: https://github.com/codest-be/alberto/compare/v0.19.1...v0.20.0
[0.19.1]: https://github.com/codest-be/alberto/compare/v0.19.0...v0.19.1
[0.19.0]: https://github.com/codest-be/alberto/compare/v0.18.0...v0.19.0
[0.18.0]: https://github.com/codest-be/alberto/compare/v0.17.0...v0.18.0
[0.17.0]: https://github.com/codest-be/alberto/compare/v0.16.1...v0.17.0
[0.16.1]: https://github.com/codest-be/alberto/compare/v0.16.0...v0.16.1
[0.16.0]: https://github.com/codest-be/alberto/compare/v0.15.2...v0.16.0
[0.15.2]: https://github.com/codest-be/alberto/compare/v0.15.1...v0.15.2
[0.15.1]: https://github.com/codest-be/alberto/compare/v0.15.0...v0.15.1
[0.15.0]: https://github.com/codest-be/alberto/compare/v0.14.0...v0.15.0
[0.14.0]: https://github.com/codest-be/alberto/compare/v0.13.0...v0.14.0
[0.13.0]: https://github.com/codest-be/alberto/compare/v0.12.0...v0.13.0
[0.12.0]: https://github.com/codest-be/alberto/compare/v0.11.0...v0.12.0
[0.11.0]: https://github.com/codest-be/alberto/compare/v0.10.0...v0.11.0
[0.10.0]: https://github.com/codest-be/alberto/compare/v0.9.0...v0.10.0
[0.9.0]: https://github.com/codest-be/alberto/compare/v0.8.0...v0.9.0
[0.8.0]: https://github.com/codest-be/alberto/compare/v0.7.0...v0.8.0
[0.7.0]: https://github.com/codest-be/alberto/compare/v0.6.0...v0.7.0
[0.6.0]: https://github.com/codest-be/alberto/compare/v0.5.0...v0.6.0
[0.5.0]: https://github.com/codest-be/alberto/compare/v0.4.0...v0.5.0
[0.4.0]: https://github.com/codest-be/alberto/compare/v0.3.0...v0.4.0
[0.3.0]: https://github.com/codest-be/alberto/compare/v0.2.0...v0.3.0
[0.2.0]: https://github.com/codest-be/alberto/compare/v0.1.4...v0.2.0
[0.1.4]: https://github.com/codest-be/alberto/compare/v0.1.3...v0.1.4
[0.1.3]: https://github.com/codest-be/alberto/compare/v0.1.2...v0.1.3
[0.1.2]: https://github.com/codest-be/alberto/compare/v0.1.1...v0.1.2
[0.1.1]: https://github.com/codest-be/alberto/compare/v0.1.0...v0.1.1
[0.1.0]: https://github.com/codest-be/alberto/releases/tag/v0.1.0
