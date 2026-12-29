using Alberto.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Alberto.Subscriptions;

namespace Alberto.DeadLetters;

/// <summary>
/// Runs a dedicated loop for reprocessing dead-lettered events marked for retry by an operator.
/// Separate from the main ControlLoop to ensure fast retry turnaround (default 1 minute interval).
/// Each entry is claimed with a time-bounded lease before dispatch — if the worker dies mid-dispatch
/// the lease expires and another worker re-claims the entry, instead of the row being deleted up-front
/// and the event lost.
/// </summary>
/// <param name="processor">The event processor to dispatch retried events to.</param>
/// <param name="deadLetterStore">The store holding dead-lettered events.</param>
/// <param name="pollingInterval">How often to poll for retry-requested entries. Defaults to 1 minute.</param>
/// <param name="batchSize">Maximum number of entries to claim and dispatch per poll. Defaults to 10.</param>
/// <param name="middlewares">Optional middleware chain to run around each dispatched event.</param>
/// <param name="logger">Optional logger.</param>
/// <param name="claimLeaseDuration">How long a claimed entry is locked to this worker. Defaults to <see cref="DefaultClaimLeaseDuration"/>.</param>
/// <param name="claimedBy">Identity string stamped on each claim. Defaults to <c>MachineName:ProcessId</c>.</param>
/// <param name="scopeFactory">Optional DI scope factory used to create a per-event tenant scope.</param>
/// <param name="timeProvider">Clock used to drive poll delays. Defaults to <see cref="TimeProvider.System"/>.</param>
/// <param name="drainTimeout">How long <see cref="StopAsync"/> waits for the loop to drain before abandoning it. Defaults to <see cref="Configuration.ControlLoopOptions.DrainTimeout"/>.</param>
/// <param name="gate">
/// When set, the loop does not poll on its own: it claims only once the module's shared
/// <see cref="DeadLetterDueGate"/> reports a due entry for its processor, then drains as usual.
/// </param>
/// <param name="heldLoop">
/// With leases on: the processor's live loop when this replica holds its lease, else null. The
/// loop then claims and dispatches only on the lease holder, between the live loop's dispatches.
/// Null (leases off) claims and dispatches unconditionally.
/// </param>
internal sealed class DeadLetterRetryLoop(
    IEventProcessor processor,
    IClaimableDeadLetterStore deadLetterStore,
    TimeSpan? pollingInterval = null,
    int batchSize = 10,
    IReadOnlyList<ConsumeMiddleware>? middlewares = null,
    ILogger<DeadLetterRetryLoop>? logger = null,
    TimeSpan? claimLeaseDuration = null,
    string? claimedBy = null,
    IServiceScopeFactory? scopeFactory = null,
    TimeProvider? timeProvider = null,
    TimeSpan? drainTimeout = null,
    DeadLetterDueGate? gate = null,
    Func<string, ControlLoop?>? heldLoop = null) : IHostedService, IAsyncDisposable
{
    private readonly IEventProcessor _processor = processor ?? throw new ArgumentNullException(nameof(processor));
    private readonly IClaimableDeadLetterStore _deadLetterStore = deadLetterStore ?? throw new ArgumentNullException(nameof(deadLetterStore));
    private readonly TimeSpan _pollingInterval = pollingInterval ?? TimeSpan.FromMinutes(1);
    private readonly int _batchSize = batchSize;
    private readonly IReadOnlyList<ConsumeMiddleware> _middlewares = middlewares ?? [];
    private readonly ILogger<DeadLetterRetryLoop>? _logger = logger;
    private readonly TimeSpan _claimLeaseDuration = claimLeaseDuration is { } d && d > TimeSpan.Zero
        ? d
        : DefaultClaimLeaseDuration;
    private readonly string _claimedBy = string.IsNullOrWhiteSpace(claimedBy)
        ? $"{Environment.MachineName}:{Environment.ProcessId}"
        : claimedBy!;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly TimeSpan _drainTimeout = drainTimeout ?? Configuration.ControlLoopOptions.Default.DrainTimeout;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    /// <summary>
    /// Default lease duration for a claimed dead-letter entry. Picked to be longer than the slowest
    /// realistic handler (e.g. transcribing a long-form podcast) so a healthy worker won't lose its
    /// claim mid-dispatch, but short enough that a crashed worker's claims become available again
    /// within an operationally acceptable window.
    /// </summary>
    public static readonly TimeSpan DefaultClaimLeaseDuration = TimeSpan.FromMinutes(15);

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _loop = RunAsync(_cts.Token);
        _logger?.LogInformation(
            "DeadLetterRetryLoop for processor '{ProcessorId}' started (polling interval: {Interval}, claim lease: {Lease}, claimed by: {ClaimedBy})",
            _processor.ProcessorId,
            _pollingInterval,
            _claimLeaseDuration,
            _claimedBy);
        await Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var cts = Volatile.Read(ref _cts);
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException) { }

            try
            {
                // Bounded: a retry handler that ignores cancellation must not stall shutdown.
                // Abandoning the wait is safe — claimed entries stay claimed only until their
                // lease expires, after which another worker picks them up.
                if (_loop is not null)
                    await _loop.WaitAsync(_drainTimeout, cancellationToken);
            }
            catch (OperationCanceledException) { }
            catch (TimeoutException)
            {
                _logger?.LogWarning(
                    "DeadLetterRetryLoop for processor '{ProcessorId}' did not drain within {DrainTimeout}; abandoning the wait",
                    _processor.ProcessorId,
                    _drainTimeout);
            }
        }
        _logger?.LogInformation("DeadLetterRetryLoop for processor '{ProcessorId}' stopped", _processor.ProcessorId);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopAsync(CancellationToken.None);
        }
        finally
        {
            var cts = Interlocked.Exchange(ref _cts, null);
            var loop = _loop;

            if (cts is not null)
            {
                // An abandoned loop still observes cts.Token, so defer disposal until it exits.
                if (loop is not null && !loop.IsCompleted)
                    _ = DisposeWhenLoopExitsAsync(loop, cts);
                else
                    cts.Dispose();
            }
        }
    }

    private static async Task DisposeWhenLoopExitsAsync(Task loop, CancellationTokenSource cts)
    {
        try { await loop.ConfigureAwait(false); }
        catch { /* loop failures are logged where they happen */ }

        cts.Dispose();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        // With a gate even the first claim waits for the gate's first probe, which runs at start.
        var idle = gate is not null;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (idle)
                    await IdleAsync(cancellationToken);
                idle = false;

                // Atomically claim a batch with a time-bounded lease. Until the lease expires
                // (or we explicitly delete/release the row) no other worker will pick it up.
                // Rows come back when an operator asked for them or their next_retry_at has
                // arrived on the application clock (never the database's, so tests can drive it).
                IReadOnlyList<DeadLetterClaim> retries = [];
                await BesideLiveLoopAsync(async token => retries = await _deadLetterStore.ClaimDueAsync(
                    _processor.ProcessorId,
                    _batchSize,
                    _claimLeaseDuration,
                    _claimedBy,
                    _timeProvider.GetUtcNow(),
                    token), cancellationToken);

                foreach (var claim in retries)
                {
                    var entry = claim.Entry;
                    var dispatchSucceeded = false;
                    var failedAgain = false;
                    try
                    {
                        // Reconstruct the event envelope from dead letter data
                        var envelope = entry.ToEnvelope(_timeProvider);

                        // Dispatch through full middleware chain (retry policy applies). The
                        // built-in RetryAndDeadLetter middleware swallows non-cancellation failures
                        // and dead-letters the event again on exhaustion, so a normal return here
                        // covers both "handler succeeded" and "handler failed again".
                        ConsumeEventContext? context = null;
                        if (!await BesideLiveLoopAsync(
                                async token => context = await DispatchWithTenantScopeAsync(envelope, entry, token),
                                cancellationToken))
                        {
                            // The lease moved on. The claims stay until they expire, so the new
                            // holder does not run them while this replica might still be.
                            _logger?.LogInformation(
                                "DeadLetterRetryLoop for processor '{ProcessorId}' no longer holds its lease; " +
                                "leaving {Count} claimed entries to expire",
                                _processor.ProcessorId,
                                retries.Count);
                            break;
                        }

                        if (context is not { DeadLettered: true })
                        {
                            dispatchSucceeded = true;
                            _logger?.LogInformation(
                                "DeadLetterRetryLoop successfully reprocessed event {EventId} for processor '{ProcessorId}'",
                                entry.EventId,
                                _processor.ProcessorId);
                        }
                        else if (context.DeadLetterStored)
                        {
                            // Failed again. The store keeps one row per (processor, event), so the
                            // new failure was written onto the claimed row itself, claim intact.
                            // Completing would delete it; release it instead, unscheduled.
                            failedAgain = true;
                            _logger?.LogWarning(context.LastError,
                                "DeadLetterRetryLoop retry of event {EventId} for processor '{ProcessorId}' failed again; " +
                                "its dead-letter entry was updated with the new failure.",
                                entry.EventId,
                                _processor.ProcessorId);
                        }
                        else
                        {
                            // Failed and no replacement row exists: the claimed original is the
                            // only record of the event, so it must survive (abandon below).
                            throw new InvalidOperationException(
                                "Retry failed and the replacement dead-letter entry was not stored.",
                                context.LastError);
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        // Shutdown: leave the claim in place. The lease will expire and another
                        // worker (or this one on restart) will re-claim and dispatch.
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // Custom middleware that re-throws despite RetryAndDeadLetter, or an error
                        // outside the middleware chain. The handler is still failing, so retrying on
                        // the next poll would just busy-loop. Abandon the retry: clear retry_requested
                        // and the claim columns. The row stays in the dead letter table for inspection
                        // and must be explicitly re-marked via MarkForRetryAsync to be tried again.
                        _logger?.LogWarning(ex,
                            "DeadLetterRetryLoop failed to reprocess event {EventId} for processor '{ProcessorId}'. " +
                            "Abandoning retry; entry must be re-marked manually to retry again.",
                            entry.EventId,
                            _processor.ProcessorId);
                        try
                        {
                            if (!await _deadLetterStore.AbandonRetryAsync(claim, cancellationToken))
                            {
                                _logger?.LogWarning(
                                    "DeadLetterRetryLoop no longer owns claim {ClaimId} for entry {EntryId}; " +
                                    "a newer worker has reclaimed it.",
                                    claim.Token,
                                    entry.Id);
                            }
                        }
                        catch (Exception abandonEx)
                        {
                            _logger?.LogWarning(abandonEx,
                                "DeadLetterRetryLoop failed to abandon retry on entry {EntryId}; " +
                                "lease will expire and entry may be re-dispatched.",
                                entry.Id);
                        }
                    }

                    if (failedAgain)
                    {
                        try
                        {
                            if (!await _deadLetterStore.AbandonRetryAsync(claim, cancellationToken))
                            {
                                _logger?.LogWarning(
                                    "DeadLetterRetryLoop no longer owns claim {ClaimId} for entry {EntryId}; " +
                                    "a newer worker has reclaimed it.",
                                    claim.Token,
                                    entry.Id);
                            }
                        }
                        catch (Exception releaseEx) when (!cancellationToken.IsCancellationRequested)
                        {
                            // The new failure is already on the row; only the release was lost.
                            // Once the lease expires the row is re-dispatched.
                            _logger?.LogWarning(releaseEx,
                                "DeadLetterRetryLoop failed to release entry {EntryId} after a failed retry; " +
                                "lease will expire and the entry will be re-dispatched.",
                                entry.Id);
                        }
                    }

                    if (dispatchSucceeded)
                    {
                        try
                        {
                            if (!await _deadLetterStore.CompleteRetryAsync(claim, cancellationToken))
                            {
                                _logger?.LogWarning(
                                    "DeadLetterRetryLoop no longer owns claim {ClaimId} for completed entry " +
                                    "{EntryId}; the current owner was left unchanged.",
                                    claim.Token,
                                    entry.Id);
                            }
                        }
                        catch (Exception removeEx) when (!cancellationToken.IsCancellationRequested)
                        {
                            // The dispatch itself succeeded; a transient delete failure isn't
                            // catastrophic. The lease prevents anyone else from picking the row up,
                            // and once the lease expires the row will be re-dispatched (the handler
                            // is expected to be idempotent — it's a re-run of an already-failed event).
                            _logger?.LogWarning(removeEx,
                                "DeadLetterRetryLoop failed to remove entry {EntryId} after successful dispatch; " +
                                "lease will expire and the entry will be re-dispatched (handler must be idempotent).",
                                entry.Id);
                        }
                    }
                }

                // Delay before next poll if no entries were processed
                idle = retries.Count == 0;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger?.LogError(ex,
                    "DeadLetterRetryLoop for processor '{ProcessorId}' encountered an unexpected error. " +
                    "Will retry after delay.",
                    _processor.ProcessorId);
                idle = true;
            }
        }
    }

    private async Task<bool> BesideLiveLoopAsync(Func<CancellationToken, Task> work, CancellationToken cancellationToken)
    {
        if (heldLoop is null)
        {
            await work(cancellationToken);
            return true;
        }

        return heldLoop(_processor.ProcessorId) is { } loop
            && await loop.TryRunBetweenDispatchesAsync(work, cancellationToken);
    }

    // Without a gate, the per-processor poll it always was.
    private Task IdleAsync(CancellationToken cancellationToken) =>
        gate is null
            ? Task.Delay(_pollingInterval, _timeProvider, cancellationToken)
            : gate.WaitAsync(_processor.ProcessorId, cancellationToken);

    // P0.6 (TEN-5): Create a DI scope per retry entry and set the tenant context so any
    // scoped service resolved within the dispatch (e.g. ITenantAccessor, scoped handler classes)
    // sees the correct tenant for this event.
    //
    // NOTE: _processor is a singleton — its constructor-injected ITenantAccessor was captured at
    // build time from its own construction scope and will NOT be updated by the scope created here.
    // The scope benefits code paths that explicitly resolve scoped services per-call (e.g. scoped
    // reactor handler classes wired via ReactTo<TEvent, THandler>). A complete fix would resolve
    // the processor itself from the scope using the module key — that requires DeadLetterRetryLoop
    // to know the module key, tracked as a follow-up in the breaking-changes phase.
    private async Task<ConsumeEventContext?> DispatchWithTenantScopeAsync(IEventEnvelope envelope, DeadLetterEntry entry, CancellationToken cancellationToken)
    {
        if (scopeFactory is not null && !string.IsNullOrEmpty(entry.TenantId))
        {
            await using var scope = EventProcessingScope.Create(scopeFactory, entry.TenantId);
            return await DispatchAsync(envelope, entry, cancellationToken);
        }

        return await DispatchAsync(envelope, entry, cancellationToken);
    }

    private async Task<ConsumeEventContext?> DispatchAsync(IEventEnvelope evt, DeadLetterEntry entry, CancellationToken cancellationToken)
    {
        if (_middlewares.Count == 0)
        {
            await _processor.ProcessEventAsync(evt, cancellationToken);
            return null;
        }

        var context = new ConsumeEventContext
        {
            ProcessorId = _processor.ProcessorId,
            ModuleKey = "",
            Envelope = evt,
            IsRebuild = _processor.IsRebuilding,
            PriorRedeliveries = entry.RedeliveryCount,
            CancellationToken = cancellationToken,
        };

        await MiddlewareRunner.RunAsync(
            context,
            _middlewares,
            () => _processor.ProcessEventAsync(evt, cancellationToken));
        return context;
    }
}

/// <summary>
/// Options for configuring the dead letter retry loop.
/// </summary>
internal sealed record DeadLetterRetryLoopOptions(
    TimeSpan PollingInterval = default,
    int BatchSize = 10)
{
    /// <summary>
    /// Default polling interval: 1 minute.
    /// </summary>
    public static readonly TimeSpan DefaultPollingInterval = TimeSpan.FromMinutes(1);

    internal TimeSpan ResolvedPollingInterval => PollingInterval == default ? DefaultPollingInterval : PollingInterval;
}

/// <summary>
/// Extension methods for <see cref="DeadLetterEntry"/> to support retry operations.
/// </summary>
internal static class DeadLetterEntryExtensions
{
    /// <summary>
    /// Reconstructs an <see cref="EventEnvelope"/> from a dead letter entry for reprocessing.
    /// </summary>
    /// <param name="entry">The dead letter entry to reconstruct.</param>
    /// <param name="timeProvider">Clock used to fill <see cref="EventEnvelope.CreatedAt"/> when the entry's <see cref="DeadLetterEntry.CreatedAt"/> is null. Defaults to <see cref="TimeProvider.System"/>.</param>
    internal static EventEnvelope ToEnvelope(this DeadLetterEntry entry, TimeProvider? timeProvider = null)
    {
        var clock = timeProvider ?? TimeProvider.System;
        // Parse tags from "concept:id" format
        var tags = new List<EventTag>();
        if (entry.Tags != null)
        {
            foreach (var tagStr in entry.Tags)
            {
                try
                {
                    tags.Add(EventTag.Parse(tagStr));
                }
                catch
                {
                    // Skip malformed tags
                }
            }
        }

        return new EventEnvelope
        {
            Id = entry.EventId,
            TenantId = entry.TenantId,
            GlobalPosition = entry.GlobalPosition,
            EventType = new EventType(entry.EventType),
            Tags = tags,
            EventData = entry.EventData,
            Metadata = entry.Metadata ?? new Dictionary<string, string>(),
            CreatedAt = entry.CreatedAt ?? clock.GetUtcNow().UtcDateTime,
        };
    }
}
