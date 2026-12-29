# Reactors and the outbox

Projections turn the log into state. **Reactors** turn it into *actions*: send an email, call a
payment provider, schedule a job. The **outbox** is the special case of "publish a message to
another system", handled properly.

Both are processors on the same control loop, with their own checkpoints, retries and dead-letter
behaviour.

## Reactors

The simplest form is a lambda per event type:

```csharp
.ReactTo<OrderPlaced>(
    sp => async (e, cancellationToken) =>
    {
        var email = sp.GetRequiredService<IEmailSender>();
        await email.SendOrderConfirmationAsync(e.CustomerId, e.OrderId, cancellationToken);
    },
    processorId: "order-confirmation-email")
```

The factory runs once at startup; the inner delegate runs per event. Resolve scoped services
*inside* the inner delegate, not in the factory.

For anything with real logic, point at a method on a class instead. The class is registered as
scoped for you and resolved per event:

```csharp
.ReactTo<OrderPlaced, OrderConfirmationHandler>(
    h => h.HandleAsync,
    processorId: "order-confirmation-email")
```

Both forms have an overload whose handler also takes a `ReactorContext`, carrying `EventId`,
`Position`, `Timestamp`, `TenantId` and `Metadata`:

```csharp
.ReactTo<OrderPlaced>(
    sp => async (e, ctx, cancellationToken) => await Notify(e, ctx.TenantId, cancellationToken),
    processorId: "order-notifications")
```

### One reactor for several event types

When one side effect is fed by several event types and the handlers must not race each other,
use `React<T>` instead of two `ReactTo`s. It is one processor id, one checkpoint and one lease,
and the events are handled in log order, like a projection:

```csharp
.React<ExtractActions>("documents-extract-actions", r => r
    .On<DocumentSigned>((h, e, ct) => h.Run(e.DocumentId, ct))
    .On<DocumentRevised>((h, e, ctx, ct) => h.Run(e.DocumentId, ct)))
```

Two `ReactTo`s are two processors with two leases, so a `DocumentSigned` and a `DocumentRevised`
for the same document can run at the same moment, on two replicas. With `React<T>` they never do.

- `THandler` is a class, registered as scoped for you and resolved from a fresh scope per event.
  The `On` overloads take `(h, e, ct)` or `(h, e, ctx, ct)` with a `ReactorContext`.
- Register at least one `On`, and each event type once: both throw when the module is built.
- Retries, dead-lettering, middleware and `StartFrom` apply as they do to any async reactor.
- **One reactor is one failure domain.** The event types share one checkpoint, so a failing event of one type holds back the later events of every type of this reactor until it is retried successfully or dead-lettered. Two `ReactTo`s kept a poison event of one type from blocking the other.
- **`MaxConcurrency` above 1 gives up the order.** Events of a batch then run in parallel,
  so use it only when the handlers do not depend on each other.
- To move existing `ReactTo` reactors onto one `React`, start it where they stopped:
  `configure: o => o with { StartFrom = ProcessorStart.CheckpointOf("old-id-1", "old-id-2") }`.
  See [Starting a new processor, renaming and merging](#starting-a-new-processor-renaming-and-merging).

### One handler for a union (.NET 11)

If the event types form a [union](events.md#union-types-net-11), one handler covers them with an
exhaustive `switch`. It is one reactor, with the ordering and the single failure domain of `React<T>`:

```csharp
.ReactTo<OrderEvent>(
    sp => async (e, cancellationToken) =>
    {
        var text = e switch { OrderPlaced => "placed", OrderCancelled => "cancelled" };
        await sp.GetRequiredService<INotifier>().SendAsync(text, cancellationToken);
    },
    processorId: "order-notifications")
```

`React<T>(...).On<OrderEvent>(...)` works the same way next to other event types.

### The processor id matters

It is the checkpoint key. Two things follow:

- **Reuse it and the two reactors share a position**: one will skip events the other consumed.
  One reactor, one id.
- **Change it and you get a brand-new processor starting at position 0**, which replays the entire
  log through your side effect. Renaming a reactor's id in a deployment is how people accidentally
  send ten thousand emails. Say where a new id starts instead (next section).

### Starting a new processor, renaming and merging

`StartFrom` decides where a processor with **no checkpoint yet** starts. Once it has a checkpoint,
the checkpoint wins and `StartFrom` is never read again.

```csharp
// A new reactor for future events only: none of the history.
.ReactTo<OrderPlaced>(handler, "order-sms", configure: o => o with { StartFrom = ProcessorStart.Head })

// A rename: carry on where the old id stopped, no gap, no repeat.
.ReactTo<OrderPlaced>(handler, "order-mails-v2",
    configure: o => o with { StartFrom = ProcessorStart.CheckpointOf("order-mails") })

// A merge: two reactors become one, starting at the lower of the two.
.ReactTo<OrderPlaced>(handler, "order-notifications",
    configure: o => o with { StartFrom = ProcessorStart.CheckpointOf("order-mails", "order-sms") })
```

| `StartFrom` | Starts at | Use it for |
|---|---|---|
| `ProcessorStart.Beginning` (default) | Position 0, the whole log | Projections, and reactors that must see history |
| `ProcessorStart.Head` | The head when it first starts | A new side effect that should only fire for new events |
| `ProcessorStart.CheckpointOf(ids)` | The lowest checkpoint of `ids` | Renaming or merging processors |

What to know:

- **The replica that takes the lease decides.** The start is written as the new id's checkpoint
  the first time it runs, so other replicas and later restarts read that checkpoint.
- **A merge starts at the lowest**, so the processor that was further ahead sees a stretch of
  events again. Reactors are at-least-once anyway; make sure the handler is idempotent.
- **An old id with no checkpoint counts as 0** and logs a warning: a typo in the old id replays
  the log. Check the warning on the first deploy.
- **The old checkpoint rows stay.** Roll the deploy back and the old processor resumes where it
  stopped. The ids named in `CheckpointOf` count as claimed, so the
  [orphan check](operations.md) does not flag them. Remove them with `ResetAsync` once you no
  longer need the rollback.
- **During a rolling deploy both run.** Old replicas keep handling events under the old id while
  new ones start from its checkpoint, so events in that window can be handled by both. Stop the
  old processor first if a double side effect is not acceptable.
- **Rebuilds always replay.** A projection rebuild ignores `StartFrom` and starts at 0.
- `StartFrom` is set in code only; it is not bound from configuration.

### Async vs sync

```csharp
.ReactTo<OrderPlaced>(handler, processorId: "…", mode: ReactorMode.Sync)
```

`Async` (the default) runs on the control loop with a checkpoint, retries and dead-lettering.
`Sync` runs during `AppendAsync`, after the events have committed and after inline projections.

Sync reactors have no checkpoint and no retry: if the process dies between the commit and the side
effect, the side effect never happens and nothing remembers that it should have. Use `Sync` only
for effects that are genuinely optional, and `Async` for everything that matters.

### At-least-once, so be idempotent

A reactor can see the same event twice: a crash between doing the work and saving the checkpoint
is enough, and an operator rewind will do it deliberately. Make handlers idempotent: key outgoing
requests on `ctx.EventId`, or check before you act. There is no exactly-once mode to switch on;
there is no such thing.

**Reactors are not replayed by a projection rebuild.** The rebuild coordinator drives projections
only, precisely because replaying side effects is not something it can make safe.

### Pushing changes to a GraphQL subscription

A plain reactor is too early for this: it and the projection are separate processors, so the read
model may not hold the event yet. Send the signal after the read model has it, send only the id, and
let the subscription's resolver read the existing read model. There is no second read model to keep
in step, and a subscriber gets the latest state through the same read and the same access check as
the query.

The examples use HotChocolate, but nothing here depends on it: `ITopicEventSender` can be any
publish/subscribe API.

**One EF projection handles the event:** send from its
[`afterCommit`](projections.md#reacting-after-the-commit). The row is committed by then, so there is
nothing to wait for:

```csharp
.AddEfProjection<OrderSummaryEntity, OrdersDbContext, OrderChanges>(
    OrderSummaryEfProjection.Declaration,
    afterCommit: on => on
        .On<OrderPlaced>((h, e, ct) => h.Tell(e.OrderId, ct))
        .On<OrderShipped>((h, e, ct) => h.Tell(e.OrderId, ct)))

public sealed class OrderChanges(ITopicEventSender sender)
{
    public Task Tell(Guid orderId, CancellationToken ct) =>
        sender.SendAsync($"order:{orderId}", new OrderChanged(orderId), ct).AsTask();
}
```

**The screen reads several projections, or a JSONB one, or a failing notifier must not hold the
projection back:** use a reactor that waits for the projections first:

```csharp
.React<OrderChanges>("order-changes", r => r
    .On<OrderPlaced>((h, e, ctx, ct) => h.Tell(e.OrderId, ctx, ct))
    .On<OrderShipped>((h, e, ctx, ct) => h.Tell(e.OrderId, ctx, ct)),
    configure: o => o with { StartFrom = ProcessorStart.Head })

public sealed class OrderChanges(
    [FromKeyedServices("orders")] ProjectionCatchUp projections, ITopicEventSender sender)
{
    public async Task Tell(Guid orderId, ReactorContext ctx, CancellationToken ct)
    {
        await projections.WaitForProjectionAsync("order-summary", ctx.Position, cancellationToken: ct);
        await sender.SendAsync($"order:{orderId}", new OrderChanged(orderId), ct);
    }
}
```

Let the `TimeoutException` of the wait escape. The reactor retries it; catching it and sending anyway
makes clients read the old state, with no later signal to correct them. `ProcessorStart.Head` keeps
the first deploy from announcing the whole log.

Either way the subscription reads when it delivers:

```csharp
[Subscribe]
[Topic("order:{orderId}")]
public Task<OrderSummary?> OrderChanged(
    Guid orderId, [EventMessage] OrderChanged _, [Service] OrderReads reads, CancellationToken ct)
    => reads.GetAsync(orderId, ct);   // the same read, with the same access check, as the query
```

What to know before relying on it:

- **A signal can be missed.** Delivery to the transport is at-least-once, but a client that is offline
  at that moment never gets it. Refetch when the connection opens and when it reconnects.
- **Send ids, not rows.** A row in the message skips the subscriber's access check, can arrive out of
  order, and can exceed the transport's limit (HotChocolate's Postgres provider refuses messages over
  8000 bytes by default).
- **Several replicas need a shared transport.** With leases on, the processor runs on one replica
  while the subscribers are spread over all of them, so in-memory topics are not enough.
- **Promoting a rebuild sends nothing.** It changes which version is read, not the rows. Clients see
  the new version on their next read.
- **A normalized client cache can skip the refetch** (urql Graphcache, for example): it updates every
  query showing the pushed object, as long as `__typename` and the key are selected and the
  subscription returns the same GraphQL type as the queries. Lists still need an update or a refetch
  when an item is added or removed. With a cache keyed by query, such as TanStack Query, send the
  signal and invalidate.

### Tuning one processor

```csharp
.ReactTo<OrderPlaced>(handler, "order-emails", configure: o => o with { MaxConcurrency = 8 })
```

The `configure` parameter is `Func<ProcessorExecutionOptions, ProcessorExecutionOptions>`: return
a modified record to change batching or concurrency. Batching mode values are
`ProcessorBatchingMode.IfSupported`, `ProcessorBatchingMode.Required` (the default), and
`ProcessorBatchingMode.Disabled`. For example: `o => o with { BatchingMode = ProcessorBatchingMode.IfSupported }`.
The setting is ignored for `Sync` reactors.

## The outbox

Calling a broker directly from a reactor has the classic failure: the broker call succeeds, the
checkpoint save fails, and the message is sent twice, or the reverse, and it is never sent at all.
The outbox breaks that into two durable steps.

```
event committed to the log
    ↓  OutboxHandler (a processor, with a checkpoint)
row in alberto_outbox_entries, status = pending
    ↓  OutboxRelay (a hosted service, woken by a local enqueue, else polls)
claimed FOR UPDATE SKIP LOCKED, status = processing
claim token + claim expiry stored on the row
    ↓  IMessageTransport.PublishAsync
status = delivered   (or back to pending, then failed after maxRetries; only if the claim token still matches)
```

Because the handler is a processor, an entry only ever exists for an event that is already durable.
Because the relay claims with `FOR UPDATE SKIP LOCKED`, several relay replicas can run without
holding the same live claim. Delivery remains at-least-once: if a publish succeeds but the relay
dies before recording success, the entry is published again after its claim expires. It is also
**unordered.** See [Ordering](#ordering-there-isnt-any) before you assume otherwise.

A batch costs one claim, one `PublishAsync` per message, and then one statement recording every
delivery and one recording every failure (a store that cannot batch failures gets one
`MarkAttemptFailedAsync` per failed entry instead). Both are flushed early once the batch has used
half its claim lease, so a slow broker cannot let the claims they belong to expire first.

The relay does not poll at a fixed rate while the table is empty. An entry written by the
`OutboxHandler` in the same process wakes it at once; otherwise it backs off from the polling
interval (default 1 s) by doubling, up to 5 seconds or the polling interval if that is longer.
That ceiling is the worst-case delay for an entry written by another process, such as another
replica's handler or an operator's `RetryFailedAsync`.

### Wiring it

Declare the external contract, the shape other systems depend on, which is *not* your event:

```csharp
[Message("order-placed", 1)]
public sealed record OrderPlacedMessage(Guid OrderId, Guid CustomerId, decimal Amount);
```

Then map events to it:

```csharp
.WithOutbox(
    map =>
    {
        map.Map<OrderPlaced, OrderPlacedMessage>(
            e => new OrderPlacedMessage(e.OrderId, e.CustomerId, e.Amount));

        map.Map<OrderCancelled, IClock, OrderCancelledMessage>(
            (clock, e) => new OrderCancelledMessage(e.OrderId, clock.UtcNow));
    },
    outboxStore: new PostgresOutboxStore(dataSource, schema: "orders"),
    transport: new InMemoryTransport(),
    relayBatchSize: 50,
    relayClaimLease: TimeSpan.FromMinutes(5))
```

- `Map<TEvent, TMessage>` takes the message type and version from the `[Message]` attribute. The
  three-generic overload resolves one dependency from DI at map time.
- For full control, `map.Map<TEvent>((envelope, sp, cancellationToken) => …)` returns an `ExternalMessage`
  directly, or `null` to publish nothing for that event, which is the supported way to filter.
- On .NET 11 both forms of `Map` accept a [union](events.md#union-types-net-11) as `TEvent` and map
  every case. As with any event type, a later `Map` for the same case replaces the earlier one.
- **`transport` is optional.** Omit it and entries accumulate in the table with no relay; drain
  them from your own process. Provide one and an `OutboxRelay` is registered as a hosted service.
- The outbox owns a provided transport's **start/stop lifecycle**, but not its disposal. Reusing
  the same transport instance across `WithOutbox` registrations in one service provider shares
  that lifecycle: the transport starts once before either relay claims a message and stops once
  after the last relay. The application that constructed the transport remains responsible for
  `IDisposable` or `IAsyncDisposable`. A shared transport must support concurrent `PublishAsync`
  calls; use a separate instance per registration if its broker client is single-threaded.
- A failure to claim (the store or database is unreachable) does not stop the relay. It logs a
  warning, backs off with a capped exponential delay (base: the polling interval, capped at 30
  seconds) and polls again; unclaimed entries stay `pending`. Host cancellation still exits
  cleanly. A failing transport `StartAsync` does fault the relay and closes the transport.

Keep the message record separate from the event even when they look identical today. The event is
your internal history and you will want to change it; the message is a published contract, which is
what `[Message("…", version)]` is for.

### Implementing a transport

```csharp
public interface IMessageTransport
{
    Task PublishAsync(ExternalMessage message, CancellationToken cancellationToken = default);
    Task StartAsync(CancellationToken cancellationToken = default);
    Task StopAsync(CancellationToken cancellationToken = default);
}
```

`ExternalMessage` is `(MessageType, Version, Payload, Metadata)`, a JSON string and headers, plus
optional routing and identity fields. The relay fills `MessageId` (the outbox entry's id, stable
across redeliveries, so it is the field to deduplicate on), `SourceEventId` (the event it was
derived from) and `TenantId`.

Throw from `PublishAsync` and the failure is recorded (`retry_count` incremented, exception message
in `last_error`). The entry goes back to `pending` and the relay backs off before its next batch,
until `retry_count` reaches the relay's `maxRetries` (default 5, `relayMaxRetries` on
`WithOutbox`); that failure parks it as `failed`. `RetryFailedAsync` (optionally filtered by
message type) puts `failed` entries back to `pending` with a fresh retry count.

The relay records deliveries and failures with its own short timeout, not the host's cancellation
token, and a failure to write either is logged, never turned into a delivery failure: the claim
lease expires and the entry is delivered again, which is the at-least-once contract. An entry whose
claim was lost before the mark is logged too.

`StartAsync` completes before the relay makes its first claim or publish call. Once Alberto invokes
it, Alberto makes exactly one `StopAsync` call after the last relay exits, including when startup
partially initializes the transport and then throws. A transport must therefore make `StopAsync`
safe after a failed `StartAsync`.

Transport cleanup gets an independent cancellation token and is bounded to 30 seconds, so a
transport that ignores cancellation cannot hold host shutdown open forever. A cleanup failure is
observable when the relay otherwise stopped normally. When startup or relay execution has already
failed, that causal exception keeps precedence; the cleanup exception is attached to its `Data`
dictionary under `Alberto.Messaging.TransportStopException`.

`InMemoryTransport` ships in `Alberto.Messaging` for tests. It is the only implementation in the
repository: Alberto ships no broker binding and will not ship one. See
[Message transports](architecture/message-transports.md) for why, and for the traps that apply
whichever bus you put behind the seam.

### A worked adapter

An adapter is about twenty lines. The complete version, with integration tests that drive it
through a real relay against PostgreSQL, is in
[tests/Alberto.Tests.Messaging.Rebus](https://github.com/codest-be/alberto/tree/main/tests/Alberto.Tests.Messaging.Rebus).
It is written against Rebus because it has to be written against something; nothing below is
specific to Rebus except the two client calls. Copy it. It is a recipe, not a package.

Buses dispatch handlers by .NET type and Alberto hands over a JSON string, so the string needs a
type to travel in:

```csharp
public sealed record AlbertoMessage(string MessageType, string Version, string Payload);
```

and that is the whole adapter:

```csharp
public sealed class RebusTransport(IBus bus) : IMessageTransport
{
    public Task PublishAsync(ExternalMessage message, CancellationToken cancellationToken = default)
    {
        var body = new AlbertoMessage(message.MessageType, message.Version, message.Payload);
        var headers = message.Metadata.Count > 0
            ? new Dictionary<string, string>(message.Metadata)
            : null;

        return message.Destination is not null
            ? bus.Advanced.Routing.Send(message.Destination, body, headers)
            : bus.Send(body, headers);
    }

    public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}
```

No custom serialization, no configuration beyond wiring the bus up as you already would.
`Payload` arrives at the consumer as a string field it parses itself, which is an ordinary
arrangement and not a problem to be solved.

Two things in there are worth spelling out.

**Both lifecycle methods are empty on purpose.** The host constructed the bus and the container
disposes it. Alberto calls `StartAsync` and `StopAsync` as part of the relay lifecycle, but an
adapter must not start or dispose a client it does not own.

**A null `Destination` is not an error.** It means "use the transport's default routing", and
honouring it is the `bus.Send` branch. That branch needs a mapping, because Rebus routes on the
static type of what you hand it:

```csharp
.Routing(r => r.TypeBased().Map<AlbertoMessage>("target-queue"))
```

The mapping is on the *envelope*, and every Alberto message shares one envelope, so the fallback
can only ever reach a single queue no matter how many event types flow through it. If different
messages need different queues, set `Destination` in the outbox mapping. Any bus that routes on
static type collapses the same way; it is not a Rebus quirk.

#### Optional: raw JSON on the wire

By default the wire body is the serialized envelope, with the payload inside it as an escaped
string. If you would rather the body *be* the domain JSON, register a serializer that writes
`Payload` through untouched. The adapter above does not change.

```csharp
public Task<TransportMessage> Serialize(Message message)
{
    var payload = (AlbertoMessage)message.Body;

    var headers = new Dictionary<string, string>(message.Headers)
    {
        [Headers.ContentType] = "application/json;charset=utf-8",
        [Headers.Type] = "alberto-outbox",          // a sentinel, not a CLR type name
        ["alberto-message-type"] = payload.MessageType,
        ["alberto-version"] = payload.Version,
    };

    // Exactly the bytes the outbox stored. No re-encoding.
    return Task.FromResult(
        new TransportMessage(headers, Encoding.UTF8.GetBytes(payload.Payload)));
}
```

`Deserialize` is the mirror. This costs about forty lines and both ends have to agree on it, and
it buys two things. A consumer on another stack sees `{"orderId":...}` rather than an envelope
wrapping an escaped string. And `rbs2-msg-type` carries a sentinel instead of a CLR type name, so
the receiver needs neither `AlbertoMessage` on its classpath nor a type-name mapping; it dispatches
on the `alberto-message-type` header, which is what a non-.NET consumer would want anyway.

Skip it if both ends are yours and both are .NET. Take it if the wire format is a contract with
somebody else.

One note for when you write the test rather than the adapter: if you assert on a payload that has
been through a `jsonb` column, compare it structurally with `JsonDocument` and never with string
equality. PostgreSQL normalizes `jsonb` on the way in, reordering keys and dropping insignificant
whitespace, so what comes back is not the string that went in even when nothing was lost.

### Claim leases and relay crashes

Every claim has a unique token and expiry. A relay completes an entry by presenting that token;
once another relay has recovered an expired claim, the old relay can no longer mark the row
`delivered` or `failed`.

`OutboxRelay.DefaultClaimLease` is five minutes. Set `relayClaimLease` longer than the transport's
worst-case publish time. If it is too short, another relay can recover an entry while the first
publish is still running, producing the duplicate delivery that at-least-once messaging permits.
If it is too long, recovery after a crash waits longer.

### Ordering: there isn't any

**The outbox is at-least-once and unordered.** Two messages that were appended in a known order can
be delivered in the opposite one, and neither Alberto nor the table gives you a total order to fall
back on. Three separate mechanisms cause it, and removing any one of them would not fix the others:

- **The claim query orders by `created_at`, which is not unique.** `created_at` is the writing
  process's `DateTimeOffset.UtcNow` when `OutboxHandler` builds the entry, not a database clock,
  so two entries can share a timestamp, clock skew between replicas can reorder them, and an entry
  whose handler ran slowly can carry an earlier timestamp than one committed before it. There is no
  tiebreaker column; `id` is a v4 UUID and sorts randomly.
- **A failed delivery is re-delivered later.** A failed publish returns to `pending` and is retried
  after the relay's back-off, `RetryFailedAsync` puts a parked entry back long after its neighbours
  went out, and an expired claim is recovered the same way.
- **Relays claim disjoint batches.** `FOR UPDATE SKIP LOCKED` is what lets several replicas run at
  once; it also means replica B can publish entry 2 while replica A is still publishing entry 1.

This is normal for integration messaging and usually fine: the messages go to *other* systems, which
have their own state and their own clocks, and a consumer that requires order across systems has a
design problem the transport cannot solve for it. Order *within* the event log is unaffected: the
log is strictly ordered, and `OutboxHandler` is a checkpointed processor that reads it in order. It
is only the delivery leg that reorders.

If you do need per-entity order, that is the transport's job, and `ExternalMessage.RoutingHint` is
the hook: set it to the entity id and a transport that supports partition keys (Kafka), message
group ids (SQS FIFO) or a routing key (RabbitMQ) will keep one entity's messages on one ordered
path. Alberto passes the hint through untouched and never interprets it.

```csharp
map.Map<OrderPlaced>((envelope, sp, cancellationToken) => new ExternalMessage(
    "order-placed", "1", Serialize(envelope.Event), [],
    RoutingHint: envelope.Event.OrderId.ToString()));
```

Otherwise, make consumers order-insensitive the same way you make them idempotent: carry a version
or a timestamp in the message and let the consumer discard what it has already superseded.

### Retention

Delivered entries stay in the table until something removes them, and nothing did before `0.1.0`.
The outbox was append-only in practice, and the partial indexes the relay depends on grew with it.
`WithOutbox` now registers an `OutboxRetentionService` that deletes delivered entries older than
`deliveredRetention` (**default 7 days**) every `retentionSweepInterval` (default 1 hour):

```csharp
.WithOutbox(
    map => { … },
    outboxStore: new PostgresOutboxStore(dataSource, schema: "orders"),
    deliveredRetention: TimeSpan.FromDays(30),
    retentionSweepInterval: TimeSpan.FromHours(6))
```

- **Only `delivered` entries are eligible.** `pending`, `processing` and `failed` are work, not
  history, and are never removed by age: a `failed` entry (one that exhausted its retries) sits
  there until you `RetryFailedAsync` it or delete it yourself.
- Pass `Timeout.InfiniteTimeSpan` as `deliveredRetention` to keep delivered entries forever. Do that
  if the table is your integration audit trail, and plan to archive it elsewhere.
- Retention is registered whether or not you supply a `transport`: entries reach `delivered` by
  being delivered, and a host that drains the table itself still accumulates them.
- The sweep runs on its own schedule, not on the relay's loop, so a slow purge delays only the next
  purge and never publishing. It waits out one full interval before its first sweep, because host
  startup is both the busiest moment and the one where the backlog is largest.
- Several replicas sweeping concurrently is safe. The deletes are idempotent and the losers delete
  nothing.

For a one-off cleanup, or to catch up a table that predates this, call
`IOutboxStore.PurgeDeliveredAsync(before)` yourself: it is the same delete.

> **Upgrading:** if your outbox predates `0.1.0`, the first sweep faces every delivered entry you
> have ever written. If that table is large, purge it once with `PurgeDeliveredAsync` during a quiet window before
> enabling the service, or set `deliveredRetention` wide and walk it down.

## Reactor, outbox, or inline projection?

| You want to | Use |
|---|---|
| Update something you will query later | An [async projection](projections.md) |
| Read your own write immediately after the mutation | An [inline projection](projections.md#inline-vs-async) |
| Tell another system something happened | The outbox |
| Do something to the outside world that is not a message | An async reactor |
| Fire-and-forget, and genuinely not care if it is lost | A sync reactor |
| Push the new state to open screens | [`afterCommit` or a reactor that waits](#pushing-changes-to-a-graphql-subscription) |
