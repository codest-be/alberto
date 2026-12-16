# Bi-temporal event sourcing

> **Status: implemented in `src/Alberto.Bitemporal`.** `IValidTime`, `IDecisionTime`, `KnownAt`
> (`Everything`, `Position`, `Time`, `Decided`), `Timeline<TState>` and `Timeline.Of`, `Timelines`,
> `.WithBitemporal(b => b.TieBreakByDecisionTime())`, `LoadAsOf`, timeline projections
> (`DeclareTimelineProjection`, `AddTimelineProjection`, `LoadTimelineAsync`) and
> `IsRetroactive`/`IsFutureDated`. Covered by the in-memory suite and the Native AOT smoke test on
> Postgres. "Later" and "Open questions" below are still open.

An event store already answers one temporal question: *what did we know, and when did we learn it?*
Every event has a `GlobalPosition` and a `CreatedAt`, and the log is append-only. That is
**transaction time** (Fowler calls it *record time*; Pierrain *created at*; planetgeek *application
time*).

Bi-temporal event sourcing adds a second axis: *when is this true in the world?* That is **valid
time** (*actual time*, *valid from*, *effective time*). A salary raise recorded on March 1st that
applies from January 1st has a transaction time of March 1st and a valid time of January 1st. So
does a price change recorded today that applies from next month, except its valid time is in the
future.

The whole design follows from one observation: **Alberto already has the transaction axis.** The
extension adds valid time, and a fold that respects it. It does not touch positions, the append
path, the DCB check or the schema.

## When it earns its keep

- Corrections to the past are routine, not exceptional. Payroll, insurance, contracts, finance
  reference data, anything fed late by an outside party.
- Changes are known before they take effect: a reorganisation, a price list, a new contract term.
- Someone must be able to answer *"what did the report say on June 1st about March 1st, and why?"*

If a correction is rare and "fix it with a new event dated today" is acceptable, stay uni-temporal.
Bi-temporal state is a timeline, not a value, and every read has to say which point on it it wants.

## The model: one question, two dates

Pierrain's DDD Europe talk names three ways to look back:

| Mode | Question | Valid time | Known at |
|---|---|---|---|
| *as at* | What did we think, back then, was true back then? | T | T |
| *as of* | What should we have known was true at T? (corrections applied) | T | now |
| *as of … until* | What did we think on K was true at T? | T | K |

The first two are special cases of the third, and the two dates go to two different places:
*known at* decides which part of the log is read, *valid at* which point of the result is asked for.

```csharp
var timeline = await timelines.ReadAsync(boundary, evolver, KnownAt.Position(juneRunPosition), ct);
var march1   = timeline.At(march1);   // as of until: March 1st, as we knew it at the June run
```

`KnownAt` cuts the log on the transaction axis. `KnownAt.Position(p)` is exact.
`KnownAt.Time(t)` filters on `CreatedAt`, which Postgres stamps at transaction *start*, so two
events can carry `CreatedAt` values in the opposite order to their positions. That doesn't matter
for business questions ("as we knew on June 1st"). It does for replaying exactly what a past read
saw, which is what `Position` is for.

## Opting in

```csharp
services.AddAlberto("payroll", m => m
    .WithPostgres(...)
    .WithEventsFrom(typeof(SalaryRaised).Assembly)
    .WithBitemporal());
```

Modelled on `.WithRebuilds()`: an extension method on `AlbertoModuleBuilder` that records intent on
the definition and registers its services in a deferred `Register` callback, keyed by module.
`.WithBitemporal()` registers:

- a `Timelines` reader under the module key, used for reports and by `LoadAsOf` (below);
- the module's `BitemporalOptions` (its tie-break), which timeline projections read too.

`AddTimelineProjection` works without `.WithBitemporal()` (it then folds with the default
tie-break), so a module can store timelines without exposing the reader.

A module that never opted in has no `Timelines` to resolve, so temporal reads against it fail at
resolution; no separate validator is needed. A module that does nothing temporal pays nothing.

**No schema change and no store imprint.** An event without a valid time is valid from its
`CreatedAt`. A module with years of data can switch bi-temporality on, and its history reads as
"effective when recorded". Switching it off again loses nothing either. Contrast `.WithTenancy()`,
which is fixed for the life of the store.

That default also covers mixed modules, which planetgeek found in practice: a rename is simply true
from now on; a contract change has an effective date. Only the second kind declares one.

## Declaring valid time

On the event, as data:

```csharp
public interface IValidTime
{
    DateTimeOffset ValidFrom { get; }
}

[EventType("salary-raised")]
public sealed record SalaryRaised(
    [property: Tag("employee")] Guid EmployeeId,
    decimal Amount,
    DateTimeOffset ValidFrom) : IEvent, IValidTime;
```

Why an interface and not an attribute or metadata:

- **It's domain data.** Arkency arrived at the same conclusion: *when* a fact applies is part of
  the fact. It belongs in the payload, in the language of the domain, visible to deciders and tests.
- **It's AOT-safe for free.** Reading it is a type check on an already-deserialized event. A
  `[ValidFrom]` attribute modelled on `[Tag]` would need a reflection path, a registry-builder
  overload and `EventTypeRegistryVerifier` parity (see *Native AOT and trimming* in AGENTS.md), all
  to save one interface.
- **No metadata stamping.** Every temporal fold deserializes the events it reads anyway, so it reads
  `ValidFrom` off the event. Metadata only becomes necessary if SQL must sort or filter by valid time
  without deserializing; see [Later](#later).

The effective-date granularity is the domain's business. Planetgeek uses dates and workdays (a day
that can cross midnight), not instants. An event with a `DateOnly EffectiveOn` implements
`ValidFrom` by converting at the domain's own boundary:
`EffectiveOn.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)`, or in the tenant's time zone. Alberto
compares instants and makes no guess about calendars.

## Folding: `Timeline<TState>`

The one real change is the order events are applied in. Today every consumer (`Load`, `Evolver`,
the control loop, inline projections) applies events in position order. A temporal fold:

1. reads the boundary as usual (`IEventStore.StreamAsync`);
2. drops events past the `KnownAt` cut;
3. sorts by **(`ValidFrom`, `GlobalPosition`)**;
4. folds with the **existing, unchanged `Evolver<TState>`**, emitting a phase each time the valid
   time advances.

The result is a timeline, not a state:

```csharp
public sealed class Timeline<TState>
{
    public IReadOnlyList<Phase<TState>> Phases { get; }   // ordered, non-overlapping
    public TState At(DateTimeOffset validAt);             // the phase covering validAt, or the initial state
    public TState Final { get; }                          // includes future-dated phases
}

public sealed record Phase<TState>(DateTimeOffset ValidFrom, DateTimeOffset? ValidTo, TState State);
```

Position as the tie-breaker means **the later-recorded correction wins** among events valid from the
same instant, without any domain code. Arkency first relied on implicit id ordering and had to make
it explicit; here it's structural.

Sorting by valid time also settles Pierrain's corner case on its own. Feb 1: the fund is renamed
*Official*, recorded the same day. June 2: we discover it should have been renamed *Patched* from
Jan 15. Sorted by valid time the fold sees *Patched* (Jan 15), then *Official* (Feb 1). The
correction fills the gap before the later fact and does not override it.

Everything here builds on public surface: `EventSerializer.Deserialize` (which runs upcasters) and
`Evolver<TState>.Evolve(TState, IEvent)`. Upcasting is unaffected: events are upcast before they
are sorted.

## Commands

A temporal load is an extension on `CommandPipeline`, built on the existing `LoadUnder` hook:

```csharp
var timelines = sp.GetRequiredKeyedService<Timelines>("payroll");

store.Handle(new RaiseSalary(employeeId, 10_300m, effective: jan1))
    .LoadAsOf(timelines, cmd => Employee.Boundary(cmd.EmployeeId), new EmployeeEvolver())
    .Decide((cmd, timeline) => Employee.Decide(cmd, timeline.At(cmd.Effective)))
    .Commit(ct);
```

**The DCB check stays positional, unchanged.** A correction dated last year, appended today, is a
new fact as far as concurrency is concerned: anything matching the boundary written after the
loaded position conflicts, whatever its valid time. This is why the extension needs nothing from
the append path.

**A command always loads everything known; `KnownAt` cuts are for reads only.** A decision
committed under a boundary must have seen every fact in it. A load that deliberately ignored newer
facts, then committed at the position it read, would have the DCB check bless exactly the stale
decision it exists to prevent. So `LoadAsOf` takes no `KnownAt`, and future-dated events are in the
timeline it hands over.

The decider gets the **timeline**, not a state. Should a retroactive command be decided on the
state at its valid date, or on today's state? Pierrain: most of their use cases decide on the state
at the valid date (which shares belonged to the fund *then*), and some are plain facts from the
outside world that should be recorded without running a decision at all. That's domain policy;
the timeline lets the decider choose with `At(...)` or `Final`.

## Projections

This is the part that changes most, and the reason the opt-in is per module.

**Applying one event at a time breaks.** An incremental projection folds each event onto the
stored state. A late-arriving correction valid from January has to land *before* everything valid
from February onwards, which the stored state has already absorbed. Folding it on top produces
a state that never existed on either axis.

**Future-dated events never fire.** If a projection stores "the current salary", nothing appends an
event on the morning the raise takes effect, so the column silently keeps the old value forever.

A timeline projection solves both by storing the timeline and choosing the point at read time:

```csharp
public static readonly TimelineProjectionDeclaration<SalaryState> Declaration =
    DeclareTimelineProjection.For<SalaryState>(nameof(SalaryTimelineProjection))
        .Evolver(new SalaryEvolver())
        .On<SalaryRaised>(e => e.EmployeeId.ToString())
        .On<EmployeeHired>(e => e.EmployeeId.ToString())
        .Build();

// registered like any projection (a store per tenant, as AddProjection takes):
m.AddTimelineProjection(SalaryTimelineProjection.Declaration,
    ctx => tenant => new PostgresStateStore<TimelineDocument<SalaryState>>(
        dataSource, MyJsonContext.Default.TimelineDocumentSalaryState,
        projectionType: nameof(SalaryTimelineProjection), // see below
        schema: schema, tenantId: tenant));

// read, through the reader factory AddProjection registers:
var store = sp.GetRequiredKeyedService<Func<string?, IStateStore<TimelineDocument<SalaryState>>>>(
    $"payroll:{nameof(SalaryTimelineProjection)}")(tenantId);
var timeline = await store.LoadTimelineAsync(employeeId, ct);
var today    = timeline.At(timeProvider.GetUtcNow());
```

Each key's document holds its **facts** (position, valid from, recorded at, event type, version,
payload) and the **phases** they fold to. Each arriving event is added to the facts and the key's
timeline re-folded with the module's evolver, through the same fold `Timelines` uses. So:

- A late correction lands in its place, and a future-dated fact is read with `At(now)` when its
  time comes, with nothing scheduled.
- Redelivery (a retry, a dead letter replayed) is a no-op: a fact already present at that position
  is not added again.
- It is an ordinary `ProjectionDeclaration<TimelineDocument<TState>>` registered through
  `AddProjection`, so tenancy, `.WithRebuilds()`, dead letters and the reader factory need nothing
  new. A rebuild replays the log and rebuilds every document from scratch.
- Facts are stored and re-read through the module's `EventSerializer`, so upcasters keep applying
  and nothing needs reflection under AOT. Put `TimelineDocument<TState>` in your
  `JsonSerializerContext`.
- Name the storage. `PostgresStateStore` defaults its projection type to `typeof(TState).Name`,
  which is the same (``TimelineDocument`1``) for every timeline projection, so two of them in one
  schema would overwrite each other's documents for the same key. Pass `projectionType`.

The first sketch re-read each key's boundary from the event store instead of storing facts. It was
dropped: a projection's `apply` is synchronous, the rebuild runtime that would need to give it the
right store version is internal, and a tenant-scoped `IEventStore` read has no tenant inside the
control loop. Storing facts costs a larger document; boundaries are short by design.

A timeline document stores *valid* history. *Known-at* questions ("what did we think on June 1st")
are answered by `Timelines.ReadAsync` against the log with a `KnownAt` cut, not by keeping old
projection versions.

Querying "every employee whose salary on March 1st exceeded X" across documents needs the phases
as rows (`key, valid_from, valid_to, state`) with an index, so SQL can do the range search. That's
an EF projection the application writes from the same timeline. The package doesn't ship a second
storage shape until someone needs it.

Plain incremental projections remain valid on a bi-temporal module for anything that is honestly
about transaction time: audit feeds, "corrections recorded this week", counters of what was
entered.

## Reactors

**Reactors run when we learn something, not when it becomes true.** A correction dated last year
triggers reactors today, in position order, as every event does. That's the correct default for
audit, messaging and the outbox: the message says *we now know*.

Two helpers on `IValidTime` let a reactor tell the cases apart, given when the event was recorded:

```csharp
.ReactTo<SalaryRaised>(sp => async (e, ctx, ct) =>
{
    if (e.IsRetroactive(ctx.Timestamp))      // ValidFrom < recorded
        await payroll.RecalculateFrom(e.EmployeeId, e.ValidFrom, ct);
}, processorId: "retro-pay")
```

`IsFutureDated` is the other side: `ValidFrom` after it was recorded.

**Acting on the day a future-dated event takes effect is scheduling, and it's out of scope.**
Pierrain modelled it as "command scheduled for D" events picked up by a scheduler. An application
that needs it runs a timer (Quartz, Hangfire, a hosted service) that issues a command on the
effective date. Alberto does not grow a clock-driven trigger.

## Testing

No new verbs: the existing DSLs already cover it.

A decider that takes a `Timeline<TState>` is specified with `Spec.Stateless()`, building the
timeline with `Timeline.Of`, which folds events in hand exactly as `Timelines` does (events listed
in recorded order, each without its own valid time valid from `recordedAt`):

```csharp
var history = Timeline.Of(new SalaryEvolver(), recordedAt: mar1, hired, raisedFromFeb1, correctedJan1);

Spec.Stateless()
    .When(() => RaiseSalary.Decide(history, new RaiseSalary(employee, 4500m, mar1)))
    .ThenEvents(events => ...);
```

A timeline projection is a `ProjectionDeclaration`, so `ProjectionSpec` runs it:

```csharp
ProjectionSpec.For(SalaryTimelineProjection.Declaration.ToProjection(serializer))
    .Given(raisedFromFeb1)
    .When(correctedJan1)                       // recorded late
    .ThenDocument(employeeId, d => Assert.Equal(5000m, d.ToTimeline().At(jan1).Amount));
```

Known-at cuts are tested against `Timelines` over the in-memory store (see
`tests/Alberto.Tests/Bitemporal`).

## Package shape

`Alberto.Bitemporal`, packable, AOT-compatible, depends on `Alberto` and `Alberto.Commands`.
It needs nothing from `Alberto.Testing`, and `Alberto.Testing` needs nothing from it.

What it needs from core: nothing new. Every seam already exists:

| Need | Existing seam |
|---|---|
| Per-module opt-in | `AlbertoModuleBuilder.Configure` / `Register` (as `WithRebuilds`) |
| Read a boundary | `IEventStore.StreamAsync(DcbQuery, ...)` |
| Deserialize with upcasting | `EventSerializer.Deserialize` |
| Fold with the user's evolver | `Evolver<TState>.Evolve(TState, IEvent)` |
| Temporal command load | `CommandPipeline.LoadUnder` |
| Store a timeline document | `AddProjection` with `IStateStore<TState>` |

If writing it turns up a seam that's missing, that's a finding for the review, not a licence to
reach into internals.

## Edges

- **State must be immutable.** Every phase keeps the state the fold reached at its valid time, so
  the evolver must return a new state rather than change the one it was given (records with
  `with`, as the `Evolver` example does). An evolver that mutates its input makes every phase
  hold the same object, and every past phase reads as the latest state. A plain `Load` only keeps
  the final state, so it never shows this; a timeline does. Alberto can't copy an arbitrary
  `TState`, and can't tell a mutation from an event the evolver ignores, so it doesn't check.
- **Sharded modules.** Positions are per database. A `KnownAt.Position` is only meaningful within
  one shard; cross-shard "known at" uses `KnownAt.Time`.
- **Cross-tenant aggregates** on a tenant-enabled module behave as any projection does:
  the timeline document lives under `TenantScope.CrossTenant`.
- **Deletes and rejections.** A timeline must be able to say *nonexistent* and *rejected* for a
  span (planetgeek's `NonExistent` / `Rejected` phases). The evolver models that in `TState`
  (`Status = Deleted`); the timeline doesn't invent lifecycle states of its own.
- **Corrections that invalidate later decisions.** A retroactive fact can make a decision taken
  afterwards illegal in hindsight: a raise backdated past a termination. Alberto doesn't re-run
  later decisions. Detecting the contradiction is a reactor (`IsRetroactive`) or a decider rule,
  and resolving it is a new event. Pierrain points at this as the open research problem.

## Tri-temporal: decision time

"Tri-temporal" names two different things, and only one of them is a third axis.

- **Evaluation time** (Giannoudis, *Tritemporal Event Sourcing*, the model behind Payroll Engine):
  "from which point in time do we observe". It is not stored on events; the caller supplies it,
  and the resolver keeps events with transaction time `<= E`. That is exactly the `KnownAt` cut
  above. The article's real lesson is about discipline, not data: the cut must be an explicit input
  that travels with every derived result, response and cache key, never an implicit "now".
  `KnownAt` already is that input.
- **Decision time** (Nascimento and Eich, 1995) *is* stored on events, and is the rest of this
  section.

The temporal-database literature has a third axis: **decision time**, when someone *decided* or
*observed* the fact, as distinct from when the store recorded it (Nascimento and Eich, 1995). Decision
time is never after transaction time, and it is not tied to valid time in either direction. On
March 3rd HR decides that a raise applies from January 1st, and the system records it on March 10th.

Where it shows up for real:

- **Offline-first clients.** A device decides at 09:00, syncs at 17:00. The decision time is the
  device's; the transaction time is the server's.
- **Late feeds.** A partner's file reports facts decided days before it arrives.
- **Approvals.** A decision taken in a meeting, typed in the next week.

It changes one thing in this design: which timestamp the "known at" cut and the tie-break use.

```csharp
public sealed record RaiseApproved(Guid EmployeeId, decimal Amount, DateTimeOffset ValidFrom, DateTimeOffset DecidedAt)
    : IEvent, IValidTime, IDecisionTime;

m.WithBitemporal(b => b.TieBreakByDecisionTime());
await timelines.ReadAsync(boundary, evolver, KnownAt.Decided(june1), ct);
```

- **Cut.** `KnownAt.Decided(t)` keeps events with `DecidedAt <= t` (falling back to `CreatedAt`).
  *"What had been decided by June 1st"*, as opposed to *"what had reached the system by June 1st"*.
- **Tie-break.** Two events valid from the same instant: today the later *position* wins. With
  decision time, should the later *decision* win, even when it was synced first? For an offline
  device that synced late, yes; for a corrected typo, position is right. That's a per-module
  choice (`.WithBitemporal(b => b.TieBreakByDecisionTime())`), defaulting to position.
- **The DCB check stays positional.** A decision made offline against stale state still conflicts
  if the boundary moved since the device last read it. Whether to re-decide against the new state
  (a rebase) is `RetryOnConflict` plus a decider that can tolerate it, not a temporal concern.

So tri-temporal costs one interface, one cut and one optional tie-break rule on top of the
bi-temporal fold, and that is what shipped. Two details:

- **One fold, one policy.** `Timelines`, `LoadAsOf`, `Timeline.Of` and timeline projections all go
  through the same fold, and the projection reads the policy from the module's keyed
  `BitemporalOptions`, so a stored timeline and a fresh read cannot disagree. Switching the policy
  on a module whose timeline projections already hold documents needs a rebuild: a key that gets no
  new events keeps the phases it was folded to.
- **The order is total.** An event without `IDecisionTime` is decided when recorded, for the
  tie-break and the cut alike. Comparing decision times only when both events had one would cycle
  (A before B by position, B before C by position, C before A by decision) and make the sort
  undefined.

## Later

Not built; each waits for a concrete need:

- **Valid time in metadata**, stamped in `AlbertoStore.AppendAsync` (the one place commands become
  `IEventToPersist`), plus a Postgres expression index. Only if SQL must sort or filter by valid time
  without deserializing.
- **A phase-rows storage shape** for timeline projections, for range queries across entities.
- **Valid-time ranges on events** (`ValidTo`) for facts that apply to a bounded period rather than
  until superseded.

## Open questions

1. *(Settled)* There is no `Timeline.Current`: the caller passes the instant to `At`, as an
   explicit input, never an implicit clock read.
2. *(Settled)* `LoadAsOf` hands the decider the timeline.
3. Should a module that opts in reject events lacking `IValidTime` for selected types (an explicit
   allow-list), or is "defaults to `CreatedAt`" always acceptable?

## Sources

- Thomas Pierrain, [As Time Goes By… (a Bi-temporal Event Sourcing story)](https://www.youtube.com/watch?v=xzekp1RuZbM), DDD Europe 2018. The three
  modes, the *viewpoint* date, scheduled commands, forward-only filtering.
- Urs Enzler, [Our experience with bi-temporal event sourcing](https://www.planetgeek.ch/2023/12/04/our-experience-with-bi-temporal-event-sourcing/), 2023. Eight years in production; timelines
  as phases; event kinds beyond CRUD; mixed uni- and bi-temporal events.
- Urs Enzler, [Event sourcing: the not-so-simple bi-temporal basics](https://www.planetgeek.ch/2026/06/02/event-sourcing-the-not-so-simple-bi-temporal-basics), 2026. Sort by effective then
  application time, then project; mixed granularity.
- Łukasz Reszke, [Fixing the past and dealing with the future using bi-temporal EventSourcing](https://blog.arkency.com/fixing-the-past-and-dealing-with-the-future-using-bi-temporal-eventsourcing/),
  Arkency, 2022. `valid_at` on the event, explicit tie-breaking on record time.
- Giannoudis, [Tritemporal Event Sourcing: The Missing Time Axis in Your Event Store](https://dev.to/giannoudis/tritemporal-event-sourcing-the-missing-time-axis-in-your-event-store-5e24)
  ([reference implementation](https://github.com/Giannoudis/tritemporal-event-sourcing-example)).
  Evaluation time as an explicit knowledge cut; payroll worked examples.
- Mathias Verraes, [Multi-temporal Events](https://verraes.net/2022/03/multi-temporal-events/).
  Domain-named timestamps in the payload; never insert an event at its occurrence point.
- Wikipedia, [Temporal database](https://en.wikipedia.org/wiki/Temporal_database) and
  [Decision time](https://wikipedia.com/wiki/Decision_time). Tri-temporal models; decision time
  precedes transaction time.
- Martin Fowler, [Bitemporal History](https://martinfowler.com/articles/bitemporal-history.html). The two axes; record history stays append-only
  while actual history is revised.
