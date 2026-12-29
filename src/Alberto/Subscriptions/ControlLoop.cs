#pragma warning disable ALB9002 // ControlLoop is the (internal-ctor) writer side of the experimental health state.
using System.Diagnostics;
using System.Threading.Channels;
using Alberto.Telemetry;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Alberto.Checkpoints;

namespace Alberto.Subscriptions;

/// <summary>
/// Runs a single IEventProcessor as an independent hosted service.
/// Polls from its own checkpoint up to EventStoreHead.Current.
/// Each event is dispatched through a <see cref="ConsumeMiddleware"/> chain
/// (retry, dead-letter, telemetry, ...) before reaching the processor, so a
/// single bad event cannot halt the loop.
/// On unrecoverable failures (errors that escape the middleware chain): stops,
/// logs Critical, preserves checkpoint for retry on restart.
/// </summary>
public sealed class ControlLoop : IHostedService, IAsyncDisposable, IHaltObserver
{
    private readonly IEventProcessor _processor;
    private readonly EventStoreHead _head;
    private readonly IEventStoreBackend _backend;
    private readonly ICheckpointStore _checkpointStore;
    private readonly TimeSpan _pollingInterval;
    private readonly int _batchSize;
    private readonly string _moduleKey;
    private readonly IReadOnlyList<ConsumeMiddleware> _middlewares;
    private readonly IReadOnlyList<BatchConsumeMiddleware> _batchMiddlewares;
    private readonly bool _hasUnpairedPerEventMiddlewares;
    private readonly ProcessorExecutionOptions _executionOptions;
    private readonly TimeSpan _drainTimeout;
    private readonly ILogger<ControlLoop>? _logger;
    private readonly TimeProvider _timeProvider;
    private readonly ProcessorHealthState? _healthState;
    private readonly AlbertoInstruments _instruments;
    // Pre-composed middleware chains built once at construction time (PERF-6).
    private readonly Func<ConsumeEventContext, Func<Task>, Task> _composedMiddleware;
    private readonly Func<BatchConsumeContext, Func<Task>, Task> _composedBatchMiddleware;
    private readonly IProcessorFaultStore? _faultStore;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private int _disposed;

    /// <summary>
    /// Held around each sequential dispatch, so work run through
    /// <see cref="TryRunBetweenDispatchesAsync"/> never overlaps one.
    /// </summary>
    private readonly SemaphoreSlim _dispatchLock = new(1, 1);
    private bool _faultCleared;

    /// <summary>
    /// Budget for persisting a fault record. Deliberately short and separate from the loop's
    /// tokens: the store being written to may be the very thing that failed, and a hanging
    /// fault write must not stall shutdown.
    /// </summary>
    private static readonly TimeSpan FaultWriteTimeout = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan MaxInfrastructureBackoff = TimeSpan.FromSeconds(30);

    private bool _isFaulted;
    private int _haltedCount;

    /// <summary>
    /// True when the loop has stopped on an unrecoverable error, or while a projection event is
    /// halting it (see <see cref="Configuration.HaltOptions"/>). A halt clears when the event succeeds.
    /// </summary>
    public bool IsFaulted
    {
        get => _isFaulted || Volatile.Read(ref _haltedCount) > 0;
        private set => _isFaulted = value;
    }

    void IHaltObserver.Halted(long globalPosition)
    {
        Interlocked.Increment(ref _haltedCount);
        ReportFaulted();
    }

    void IHaltObserver.Resumed()
    {
        if (Interlocked.Decrement(ref _haltedCount) == 0 && !_isFaulted)
            _healthState?.Report(ProcessorId, isFaulted: false, lag: 0, _timeProvider.GetUtcNow());
    }
    public string ProcessorId => _processor.ProcessorId;

    internal ControlLoop(
        IEventProcessor processor,
        EventStoreHead head,
        IEventStoreBackend backend,
        ICheckpointStore checkpointStore,
        TimeSpan pollingInterval,
        int batchSize,
        string moduleKey = "",
        IReadOnlyList<ConsumeMiddleware>? middlewares = null,
        IReadOnlyList<BatchConsumeMiddleware>? batchMiddlewares = null,
        bool hasUnpairedPerEventMiddlewares = false,
        ProcessorExecutionOptions? executionOptions = null,
        ILogger<ControlLoop>? logger = null,
        TimeSpan? drainTimeout = null,
        TimeProvider? timeProvider = null,
        ProcessorHealthState? healthState = null,
        AlbertoInstruments? instruments = null)
    {
        _processor = processor;
        _head = head;
        _backend = backend;
        _checkpointStore = checkpointStore;
        _pollingInterval = pollingInterval;
        _batchSize = batchSize;
        _moduleKey = moduleKey;
        _middlewares = middlewares ?? [];
        _batchMiddlewares = batchMiddlewares ?? [];
        _hasUnpairedPerEventMiddlewares = hasUnpairedPerEventMiddlewares;
        _executionOptions = executionOptions ?? ProcessorExecutionOptions.Default;
        _drainTimeout = drainTimeout ?? Configuration.ControlLoopOptions.Default.DrainTimeout;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _healthState = healthState;
        _instruments = instruments ?? AlbertoMetrics.Shared;
        _faultStore = checkpointStore as IProcessorFaultStore;

        // Pre-build the composed middleware chains once so per-event dispatch does not
        // allocate a recursive Dispatch state-machine stack (PERF-6).
        _composedMiddleware = MiddlewareRunner.Build(_middlewares);
        _composedBatchMiddleware = MiddlewareRunner.Build(_batchMiddlewares);

        // Pipelined mode (MaxConcurrency > 1) uses per-event dispatch with N workers,
        // so it doesn't require IBatchableProcessor or batch middleware.
        if (_executionOptions.MaxConcurrency <= 1)
        {
            if (_executionOptions.BatchingMode == ProcessorBatchingMode.Required &&
                _processor is not IBatchableProcessor)
            {
                throw new InvalidOperationException(
                    $"Processor '{ProcessorId}' requires batching but does not implement {nameof(IBatchableProcessor)}.");
            }

            if (_executionOptions.BatchingMode == ProcessorBatchingMode.Required &&
                _hasUnpairedPerEventMiddlewares)
            {
                throw new InvalidOperationException(
                    $"Processor '{ProcessorId}' requires batching, but not all configured per-event middleware " +
                    "has a batch equivalent. Register matching batch middleware before enabling batching.");
            }
        }

    }

    /// <summary>
    /// Cancels this loop's internal <see cref="CancellationTokenSource"/>.
    /// Called by <see cref="ControlLoopAssembler"/> via a fence-violation subscription
    /// so that a fenced-out replica self-terminates immediately instead of continuing
    /// to dispatch under a stale checkpoint (P0.8).
    /// The <see cref="CancellationTokenSource"/> is read at invocation time so that
    /// subscriptions registered before <see cref="StartAsync"/> are harmless.
    /// </summary>
    internal void Cancel()
    {
        try { Volatile.Read(ref _cts)?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _loop = RunAsync(_cts.Token);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Cancels the loop and waits for it to drain, bounded by the configured drain timeout.
    /// <para>
    /// A handler that ignores its <see cref="CancellationToken"/> cannot stall shutdown
    /// indefinitely: once the timeout (or <paramref name="cancellationToken"/>) fires the
    /// wait is abandoned and a warning is logged. Abandoning the wait never advances the
    /// checkpoint past an unprocessed event — a worker that never returns also never calls
    /// <c>MarkCompleted</c>, so the safe checkpoint stays behind it and the event is
    /// re-delivered on the next start.
    /// </para>
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var cts = Volatile.Read(ref _cts);
        if (cts is not null)
        {
            try { await cts.CancelAsync(); }
            catch (ObjectDisposedException) { }
        }

        if (_loop is null) return;

        try
        {
            await _loop.WaitAsync(_drainTimeout, cancellationToken);
        }
        catch (OperationCanceledException) { }
        catch (TimeoutException)
        {
            _logger?.LogWarning(
                "ControlLoop {ProcessorId} did not drain within {DrainTimeout}; abandoning the wait. " +
                "In-flight handlers are still running and were not checkpointed; their events will be " +
                "re-delivered on the next start.",
                ProcessorId, _drainTimeout);
        }

        // Work run between dispatches was cancelled with the loop; wait for it to leave too, so a
        // stopped loop (a lost or released lease) has nothing of this processor still running here.
        try
        {
            if (await _dispatchLock.WaitAsync(_drainTimeout, cancellationToken))
                _dispatchLock.Release();
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// Runs <paramref name="work"/> for this processor while the loop runs, and never during one of
    /// its sequential dispatches. Returns false, without running it or after cancelling it, when the
    /// loop is not running or stops first. A pipelined loop (<see cref="ProcessorExecutionOptions.MaxConcurrency"/>
    /// above 1) dispatches concurrently by design, so there the work only waits for other such work.
    /// </summary>
    internal async Task<bool> TryRunBetweenDispatchesAsync(
        Func<CancellationToken, Task> work, CancellationToken cancellationToken)
    {
        var running = Volatile.Read(ref _cts);
        if (running is null)
            return false;

        CancellationTokenSource linked;
        try { linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, running.Token); }
        catch (ObjectDisposedException) { return false; }

        using (linked)
        {
            try { await _dispatchLock.WaitAsync(linked.Token); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }

            try
            {
                await work(linked.Token);
                return true;
            }
            catch (OperationCanceledException) when (running.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return false;
            }
            finally
            {
                _dispatchLock.Release();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        var loop = _loop;
        var abandoned = false;
        CancellationTokenSource? cts = null;

        try
        {
            await StopAsync(CancellationToken.None);
        }
        finally
        {
            abandoned = loop is not null && !loop.IsCompleted;
            cts = Interlocked.Exchange(ref _cts, null);

            // Disposed means gone, faulted or not: a shadow loop's id is unique to its rebuild,
            // so a faulted one disposed by an abort would otherwise leave its series forever.
            _instruments.ForgetProcessorLag(ProcessorId, _moduleKey);
        }

        if (abandoned)
        {
            // The loop is still running and its workers still hold tokens from _cts, so
            // neither the CTS nor the processor may be torn down yet. Hand both off to a
            // detached continuation that runs once the loop finally exits.
            _ = ReleaseWhenLoopExitsAsync(loop!, cts, _processor as IAsyncDisposable);
            return;
        }

        cts?.Dispose();
        if (_processor is IAsyncDisposable d) await d.DisposeAsync();
    }

    /// <summary>
    /// Deferred teardown for a loop that outlived its drain timeout: waits (unbounded, off
    /// the shutdown path) for the abandoned loop to exit, then releases the resources its
    /// workers were still using.
    /// </summary>
    private static async Task ReleaseWhenLoopExitsAsync(
        Task loop, CancellationTokenSource? cts, IAsyncDisposable? processor)
    {
        try { await loop.ConfigureAwait(false); }
        catch { /* the loop's own failure is logged where it happens */ }

        cts?.Dispose();

        if (processor is not null)
        {
            try { await processor.DisposeAsync().ConfigureAwait(false); }
            catch { /* best-effort teardown after an abandoned drain */ }
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        // StartAsync runs this inline, so without this the loop would inherit whatever span the host
        // started it under and parent every poll to it for the life of the process. See BackgroundSpans.
        Activity.Current = null;
        using var scope = _logger?.BeginScope(BackgroundSpans.Scope(ProcessorId, _moduleKey));
        try
        {
            await RunLoopAsync(cancellationToken);
        }
        finally
        {
            // A stopped loop's lag gauge would otherwise report its last value forever (and a
            // rebuild's shadow loop would leave one behind per rebuild). A faulted loop keeps its
            // last reading: it has stopped, but its processor has not gone anywhere.
            if (!IsFaulted)
                _instruments.ForgetProcessorLag(ProcessorId, _moduleKey);
        }
    }

    private async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        _logger?.LogInformation("ControlLoop {ProcessorId} starting", ProcessorId);

        if (_executionOptions.MaxConcurrency > 1)
        {
            await RunPipelinedAsync(cancellationToken);
            return;
        }

        var infrastructureFailures = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            // The event whose dispatch is in flight, for the fault record. Stays null under
            // batch dispatch, where the failing event is unknown.
            IEventEnvelope? dispatching = null;
            // Handler errors fault the loop; errors outside a handler (reading the checkpoint or
            // the log, saving a checkpoint) are infrastructure and are retried.
            var inHandler = false;
            try
            {
                // Taken before the head is read, so any advance after that read wakes the wait.
                var headAdvanced = _head.Advanced;
                var checkpoint = await ReadCheckpointAsync(cancellationToken);
                var head = _head.Current;

                if (checkpoint >= head)
                {
                    ReportProgress(0L);
                    infrastructureFailures = 0;
                    await WaitForHeadAsync(headAdvanced, cancellationToken);
                    continue;
                }

                // When the head has seen none of the handled types since the checkpoint, the read
                // would come back empty: skip it.
                var events = _head.HasNoneOf(_processor.HandledEventTypes, checkpoint)
                    ? []
                    : await PollAsync(checkpoint, cancellationToken);

                if (events.Count == 0)
                {
                    // No events between checkpoint and head — skip forward safely
                    await SaveSkipForwardAsync(head, cancellationToken);
                    await ClearFaultOnceAsync(cancellationToken);
                    ReportProgress(0L);
                    infrastructureFailures = 0;
                    await WaitForHeadAsync(headAdvanced, cancellationToken);
                    continue;
                }

                // Single-pass filter: collect visible events and relevant events together
                // to avoid iterating the batch twice (PERF-12).
                var visibleEvents = new List<IEventEnvelope>(events.Count);
                var relevantEvents = new List<IEventEnvelope>(events.Count);
                foreach (var e in events)
                {
                    if (e.GlobalPosition > head) continue;
                    visibleEvents.Add(e);
                    if (_processor.HandledEventTypes.Contains(e.EventType.Id))
                        relevantEvents.Add(e);
                }

                await _dispatchLock.WaitAsync(cancellationToken);
                inHandler = true;
                try
                {
                    if (ShouldUseBatchDispatch && relevantEvents.Count > 0)
                    {
                        await DispatchBatchAsync(relevantEvents, cancellationToken);
                    }
                    else
                    {
                        foreach (var evt in relevantEvents)
                        {
                            dispatching = evt;
                            await DispatchAsync(evt, cancellationToken);
                        }

                        dispatching = null;
                    }
                }
                finally
                {
                    _dispatchLock.Release();
                }

                inHandler = false;

                // The read is filtered to the handled types, so the last event returned says
                // nothing about the events skipped after it. A short batch means the read ran
                // out of matches, and the head is stable, so everything up to it is accounted
                // for. A full batch only vouches for what lies before its last event.
                var newCheckpoint = events.Count < _batchSize
                    ? head
                    : visibleEvents.Count > 0
                        ? visibleEvents[visibleEvents.Count - 1].GlobalPosition
                        : checkpoint;

                if (newCheckpoint > checkpoint)
                {
                    await SaveCheckpointAsync(newCheckpoint, cancellationToken);
                    await ClearFaultOnceAsync(cancellationToken);
                }

                ReportProgress(head - newCheckpoint);

                infrastructureFailures = 0;

                // No delay after a batch that made progress: a full one has more to fetch, and a
                // short one left the checkpoint at the head, where the next pass waits anyway. A
                // full batch with nothing at or below the head made none, and would spin.
                if (events.Count == _batchSize && visibleEvents.Count == 0)
                    await WaitForHeadAsync(headAdvanced, cancellationToken);
            }
            catch (OperationCanceledException ex) when (IsShutdownCancellation(ex, cancellationToken)) { break; }
            catch (Exception ex) when (!inHandler && !cancellationToken.IsCancellationRequested)
            {
                await BackOffAsync(ex, ++infrastructureFailures, cancellationToken);
            }
            catch (Exception ex)
            {
                IsFaulted = true;
                ReportFaulted();
                await RecordFaultAsync(ex, dispatching);
                _logger?.LogCritical(ex,
                    "ControlLoop {ProcessorId} faulted and stopped. " +
                    "Checkpoint NOT advanced. Restart the service to retry from the same position.",
                    ProcessorId);
                return;
            }
        }
        _logger?.LogInformation("ControlLoop {ProcessorId} stopped", ProcessorId);
    }

    /// <summary>
    /// Pipelined processing mode: N worker tasks read from a bounded channel concurrently.
    /// The producer keeps reading batches from the event store and feeding matching events
    /// into the channel. Backpressure kicks in when all worker slots are busy.
    /// Checkpoint advances to the highest contiguous completed position (watermark).
    /// </summary>
    private async Task RunPipelinedAsync(CancellationToken cancellationToken)
    {
        var maxConcurrency = _executionOptions.MaxConcurrency;
        var initialCheckpoint = await ReadCheckpointAsync(cancellationToken);
        var watermark = new PositionWatermark(initialCheckpoint);
        // Not `using`: when the worker drain times out the abandoned workers still hold this
        // token, so disposal is deferred until they actually exit (see the finally block).
        var pipelineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pipelineToken = pipelineCts.Token;
        PipelineFault? pipelineFailure = null;

        var channel = Channel.CreateBounded<IEventEnvelope>(
            new BoundedChannelOptions(maxConcurrency)
            {
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.Wait,
            });

        // Start worker tasks
        var workers = new Task[maxConcurrency];
        for (var i = 0; i < maxConcurrency; i++)
            workers[i] = RunWorkerAsync(channel.Reader, watermark, ReportFailure, pipelineToken);

        var infrastructureFailures = 0;
        try
        {
            while (!pipelineToken.IsCancellationRequested)
            {
                try
                {
                    var headAdvanced = _head.Advanced;
                    var head = _head.Current;
                    var readPosition = watermark.ReadPosition;

                    if (readPosition >= head)
                    {
                        // Caught up — flush and wait.
                        // Use SafeCheckpoint, not 0L: the producer may have finished reading, but
                        // workers can still be processing in-flight events; SafeCheckpoint is the
                        // last position all workers have confirmed handled, which is the true lag.
                        await SaveWatermarkCheckpointAsync(watermark, pipelineToken);
                        ReportProgress(head - watermark.SafeCheckpoint);
                        await WaitForHeadAsync(headAdvanced, pipelineToken);
                        continue;
                    }

                    var events = _head.HasNoneOf(_processor.HandledEventTypes, readPosition)
                        ? []
                        : await PollAsync(readPosition, pipelineToken);

                    if (events.Count == 0)
                    {
                        watermark.AdvanceReadPosition(head);
                        await SaveWatermarkCheckpointAsync(watermark, pipelineToken, skipForward: true);
                        ReportProgress(head - watermark.SafeCheckpoint);
                        await WaitForHeadAsync(headAdvanced, pipelineToken);
                        continue;
                    }

                    var visibleEvents = events
                        .Where(e => e.GlobalPosition <= head)
                        .ToList();

                    foreach (var evt in visibleEvents)
                    {
                        watermark.AdvanceReadPosition(evt.GlobalPosition);

                        if (_processor.HandledEventTypes.Contains(evt.EventType.Id))
                        {
                            watermark.MarkDispatched(evt.GlobalPosition);
                            // Blocks when all worker slots are busy (backpressure)
                            await channel.Writer.WriteAsync(evt, pipelineToken);
                        }
                    }

                    // A short batch ran out of matches: everything up to the head is read.
                    if (events.Count < _batchSize)
                        watermark.AdvanceReadPosition(head);

                    // Save checkpoint after each batch of reads
                    await SaveWatermarkCheckpointAsync(watermark, pipelineToken);

                    ReportProgress(head - watermark.SafeCheckpoint);
                    infrastructureFailures = 0;

                    // A full batch with nothing at or below the head made no progress; don't spin.
                    // A short one left the read position at the head, where the next pass waits.
                    if (events.Count == _batchSize && visibleEvents.Count == 0)
                        await WaitForHeadAsync(headAdvanced, pipelineToken);
                }
                catch (Exception ex) when (!pipelineToken.IsCancellationRequested)
                {
                    await BackOffAsync(ex, ++infrastructureFailures, pipelineToken);
                }
            }
        }
        catch (OperationCanceledException ex) when (IsShutdownCancellation(ex, pipelineToken))
        {
            // Host shutdown or a worker fault cancelled the complete pipeline.
        }
        catch (Exception ex)
        {
            ReportFailure(ex, null);
        }
        finally
        {
            channel.Writer.TryComplete();

            var drain = Task.WhenAll(workers);
            var drained = true;

            try
            {
                await drain.WaitAsync(_drainTimeout);
            }
            catch (TimeoutException)
            {
                drained = false;
            }

            // Final flush. Safe even when the drain timed out: a worker that never returned
            // never called MarkCompleted, so SafeCheckpoint is still behind its position.
            await SaveWatermarkCheckpointAsync(watermark, CancellationToken.None);

            if (drained)
            {
                pipelineCts.Dispose();
            }
            else
            {
                _logger?.LogWarning(
                    "ControlLoop {ProcessorId} abandoned {WorkerCount} worker(s) that did not drain within " +
                    "{DrainTimeout}. Checkpoint flushed at {SafeCheckpoint}; events in flight above that " +
                    "position will be re-delivered on the next start.",
                    ProcessorId, workers.Count(w => !w.IsCompleted), _drainTimeout, watermark.SafeCheckpoint);

                // The abandoned workers still observe pipelineCts.Token — dispose only once
                // they have actually exited.
                _ = DisposeWhenDrainedAsync(drain, pipelineCts);
            }

            if (pipelineFailure is not null)
            {
                IsFaulted = true;
                ReportFaulted();
                await RecordFaultAsync(pipelineFailure.Exception, pipelineFailure.Envelope);
                _logger?.LogCritical(
                    pipelineFailure.Exception,
                    "ControlLoop {ProcessorId} pipelined execution faulted and stopped. " +
                    "The failed position remains in flight and will be retried after restart.",
                    ProcessorId);
            }

            _logger?.LogInformation("ControlLoop {ProcessorId} stopped", ProcessorId);
        }

        void ReportFailure(Exception failure, IEventEnvelope? envelope)
        {
            if (Interlocked.CompareExchange(ref pipelineFailure, new PipelineFault(failure, envelope), null) is not null)
                return;

            try { pipelineCts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    /// <summary>
    /// Waits out a transient infrastructure failure (checkpoint store or event log unreachable)
    /// with exponential back-off from the polling interval, capped at <see cref="MaxInfrastructureBackoff"/>.
    /// The loop keeps its place and tries again rather than faulting until restart.
    /// </summary>
    private async Task BackOffAsync(Exception failure, int consecutiveFailures, CancellationToken cancellationToken)
    {
        var ticks = _pollingInterval.Ticks * (1L << Math.Min(consecutiveFailures - 1, 10));
        var delay = TimeSpan.FromTicks(Math.Min(ticks, MaxInfrastructureBackoff.Ticks));
        _logger?.LogWarning(failure,
            "ControlLoop {ProcessorId} hit an infrastructure error ({Failures} in a row); retrying in {Delay}.",
            ProcessorId, consecutiveFailures, delay);
        // Shutdown during the wait is not a failure: the caller's loop condition exits cleanly.
        try { await Task.Delay(delay, cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    /// <summary>The first failure that stopped a pipelined run, with the event it happened on when known.</summary>
    private sealed record PipelineFault(Exception Exception, IEventEnvelope? Envelope);

    /// <summary>
    /// Disposes the pipeline's <see cref="CancellationTokenSource"/> once workers abandoned by
    /// a drain timeout have finally exited, so their token registrations stay valid meanwhile.
    /// </summary>
    private static async Task DisposeWhenDrainedAsync(Task drain, CancellationTokenSource cts)
    {
        try { await drain.ConfigureAwait(false); }
        catch { /* worker failures are already reported through ReportFailure */ }

        cts.Dispose();
    }

    private async Task RunWorkerAsync(
        ChannelReader<IEventEnvelope> reader,
        PositionWatermark watermark,
        Action<Exception, IEventEnvelope?> reportFailure,
        CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var evt in reader.ReadAllAsync(cancellationToken))
            {
                try
                {
                    await DispatchAsync(evt, cancellationToken);
                }
                catch (OperationCanceledException ex) when (IsShutdownCancellation(ex, cancellationToken))
                {
                    // Shutdown cancellation: leave this position in-flight so the
                    // watermark checkpoint does not advance past an unprocessed event.
                    // The event will be re-processed after restart (at-least-once).
                    break;
                }
                catch (Exception ex)
                {
                    // Middleware (retry + dead-letter) owns policy-handled failures. Anything
                    // escaping that interface is unrecoverable: leave the position in flight
                    // and stop the whole pipeline so restart redelivers it.
                    _logger?.LogError(ex,
                        "ControlLoop {ProcessorId} worker: unhandled error at position {Position}",
                        ProcessorId, evt.GlobalPosition);
                    reportFailure(ex, evt);
                    break;
                }
                // Only mark completed when dispatch actually finished (success or handled
                // failure). Cancelled events must NOT be marked — the position stays
                // in-flight so SaveWatermarkCheckpointAsync won't advance past it (COR-1).
                watermark.MarkCompleted(evt.GlobalPosition);
            }
        }
        // Deliberately not IsShutdownCancellation: this arm only ever sees cancellation from
        // ReadAllAsync, never processor code. Narrowing it would let an OCE escape into the
        // Task.WhenAll(workers) inside RunPipelinedAsync's finally, throwing from the block
        // that records the fault instead of being recorded by it.
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { /* shutting down */ }
    }

    /// <summary>
    /// Tells a genuine shutdown apart from an <see cref="OperationCanceledException"/> that
    /// merely coincided with one.
    /// </summary>
    /// <remarks>
    /// Cooperative cancellation always carries the token that caused it. An OCE that carries
    /// no cancelled token — a processor throwing <c>new OperationCanceledException()</c>, a
    /// <c>TaskCompletionSource</c> cancelled without a token — is an escaped failure, not a
    /// clean stop. Testing only <c>cancellationToken.IsCancellationRequested</c> conflates the two, so any
    /// handler that failed at the same moment the host shut down was reported as a graceful
    /// stop and <see cref="IsFaulted"/> silently stayed <c>false</c>.
    /// </remarks>
    private static bool IsShutdownCancellation(OperationCanceledException exception, CancellationToken cancellationToken)
        => cancellationToken.IsCancellationRequested && exception.CancellationToken.IsCancellationRequested;

    /// <summary>
    /// Reads the next batch under an <c>alberto.poll</c> span, so the read span beneath it carries
    /// which processor asked. Only the read: dispatch has its own consume spans, parented by
    /// <see cref="TraceParenting"/>, and an idle poll that never reads records nothing.
    /// </summary>
    private async Task<IReadOnlyCollection<IEventEnvelope>> PollAsync(long afterPosition, CancellationToken cancellationToken)
    {
        using var activity = BackgroundSpans.StartRoot("alberto.poll");
        BackgroundSpans.TagProcessor(activity, ProcessorId, _moduleKey);
        activity?.SetTag("alberto.poll.after_position", afterPosition);
        try
        {
            var events = await _backend.ReadAllOfTypesAsync(
                _processor.HandledEventTypes, afterPosition, _batchSize, cancellationToken);
            activity?.SetTag("alberto.poll.events", events.Count);
            return events;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            BackgroundSpans.Fail(activity, ex);
            throw;
        }
    }

    /// <summary>
    /// The processor's checkpoint, seeded from <see cref="ProcessorExecutionOptions.StartFrom"/> when
    /// it has none. Runs under the processor's lease, so the first replica to hold it decides the
    /// start and every later one reads the saved checkpoint. A rebuild's shadow loop shares the
    /// declared processor's options but must always replay, so it never seeds.
    /// </summary>
    private async Task<long> ReadCheckpointAsync(CancellationToken cancellationToken)
    {
        if (await _checkpointStore.GetAsync(ProcessorId, cancellationToken) is { } checkpoint)
            return checkpoint;

        var start = _executionOptions.StartFrom;
        if (start.IsBeginning || Projections.RebuildableProjection.IsShadowProcessorId(ProcessorId))
            return 0L;

        var position = start.AtHead
            ? await ReadHeadAsync(cancellationToken)
            : await LowestCheckpointOfAsync(start.TakesOverFrom, cancellationToken);

        await SaveCheckpointAsync(position, cancellationToken);
        _logger?.LogInformation(
            "ControlLoop {ProcessorId} had no checkpoint and starts at position {Position} ({Start})",
            ProcessorId, position, start.AtHead ? "head" : $"checkpoint of {string.Join(", ", start.TakesOverFrom)}");
        return position;
    }

    /// <summary>
    /// The stable head, once the head has actually read the log: a cold head reports 0, and
    /// seeding from that would replay everything.
    /// </summary>
    private async Task<long> ReadHeadAsync(CancellationToken cancellationToken)
    {
        while (!_head.HasRead)
            await WaitForHeadAsync(_head.Advanced, cancellationToken);
        return _head.Current;
    }

    private async Task<long> LowestCheckpointOfAsync(IReadOnlyList<string> processorIds, CancellationToken cancellationToken)
    {
        var lowest = long.MaxValue;
        foreach (var id in processorIds)
        {
            var position = await _checkpointStore.GetAsync(id, cancellationToken);
            if (position is null)
                _logger?.LogWarning(
                    "ControlLoop {ProcessorId} takes over from {OldProcessorId}, which has no checkpoint: " +
                    "starting from position 0", ProcessorId, id);
            lowest = Math.Min(lowest, position ?? 0L);
        }

        return lowest;
    }

    private async Task SaveCheckpointAsync(long position, CancellationToken cancellationToken)
    {
        using var activity = BackgroundSpans.StartRoot("alberto.checkpoint.save");
        BackgroundSpans.TagProcessor(activity, ProcessorId, _moduleKey);
        activity?.SetTag("alberto.checkpoint.position", position);
        try
        {
            await _checkpointStore.SaveAsync(ProcessorId, position, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            BackgroundSpans.Fail(activity, ex);
            throw;
        }
    }

    /// <summary>
    /// Saves a checkpoint that only passes events this processor does not handle. The caching store
    /// batches it (a lagging write replays, never skips); any other store gets a plain save.
    /// </summary>
    private Task SaveSkipForwardAsync(long position, CancellationToken cancellationToken) =>
        _checkpointStore is CachingCheckpointStore caching
            ? caching.SaveSkipForwardAsync(ProcessorId, position)
            : SaveCheckpointAsync(position, cancellationToken);

    /// <summary>
    /// Waits for the head to advance past what this pass saw, bounded by the polling interval so a
    /// loop still re-reads its checkpoint (an operator rewind, a lease hand-over) at the old cadence.
    /// </summary>
    private async Task WaitForHeadAsync(Task headAdvanced, CancellationToken cancellationToken)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await Task.WhenAny(headAdvanced, Task.Delay(_pollingInterval, _timeProvider, timer.Token));
        await timer.CancelAsync();
        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>Records lag telemetry and, when a health state is wired, a liveness heartbeat.</summary>
    private void ReportProgress(long lag)
    {
        _instruments.RecordProcessorLag(ProcessorId, _moduleKey, lag);
        _healthState?.Report(ProcessorId, isFaulted: false, lag, _timeProvider.GetUtcNow());
    }

    private void ReportFaulted() =>
        _healthState?.Report(ProcessorId, isFaulted: true, lag: 0, _timeProvider.GetUtcNow());

    private async Task SaveWatermarkCheckpointAsync(
        PositionWatermark watermark, CancellationToken cancellationToken, bool skipForward = false)
    {
        var safeCheckpoint = watermark.SafeCheckpoint;
        var current = await _checkpointStore.GetAsync(ProcessorId, cancellationToken) ?? 0L;
        if (safeCheckpoint > current)
        {
            if (skipForward)
                await SaveSkipForwardAsync(safeCheckpoint, cancellationToken);
            else
                await SaveCheckpointAsync(safeCheckpoint, cancellationToken);
            await ClearFaultOnceAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Clears a fault record left by a previous run, once per loop lifetime, after the first
    /// successful checkpoint save — the durable proof that the processor is making progress
    /// again. Never called on the fault path itself: in the pipelined finally the final
    /// watermark flush runs before the fault is recorded, so a clear there cannot erase it.
    /// </summary>
    private async Task ClearFaultOnceAsync(CancellationToken cancellationToken)
    {
        if (_faultCleared || _faultStore is null)
            return;

        _faultCleared = true;
        await _faultStore.ClearFaultAsync(ProcessorId, cancellationToken);
    }

    /// <summary>
    /// Best-effort durable record of the failure that faulted this loop. Runs under its own
    /// <see cref="FaultWriteTimeout"/> rather than the loop's token — the store may be the
    /// very thing that failed, and by the time this runs the loop's token is often already
    /// cancelled. A failed write only logs: the Critical log that follows is the fallback.
    /// </summary>
    private async Task RecordFaultAsync(Exception failure, IEventEnvelope? envelope)
    {
        if (_faultStore is null)
            return;

        using var cts = new CancellationTokenSource(FaultWriteTimeout, _timeProvider);
        try
        {
            await _faultStore.RecordFaultAsync(
                ProcessorId,
                new ProcessorFaultRecord(
                    _timeProvider.GetUtcNow(),
                    failure.Message,
                    failure.StackTrace,
                    envelope?.GlobalPosition,
                    envelope?.EventType.Id,
                    envelope?.TenantId),
                cts.Token);
        }
        catch (Exception writeFailure)
        {
            _logger?.LogWarning(writeFailure,
                "ControlLoop {ProcessorId}: fault record could not be persisted; the log entry below is the only record.",
                ProcessorId);
        }
    }

    private Task DispatchAsync(IEventEnvelope evt, CancellationToken cancellationToken)
    {
        if (_middlewares.Count == 0)
            return _processor.ProcessEventAsync(evt, cancellationToken);

        var context = new ConsumeEventContext
        {
            ProcessorId = _processor.ProcessorId,
            ModuleKey = _moduleKey,
            Envelope = evt,
            IsRebuild = _processor.IsRebuilding,
            TraceParenting = _executionOptions.TraceParenting,
            HaltObserver = this,
            CancellationToken = cancellationToken,
        };

        return _composedMiddleware(context, () => _processor.ProcessEventAsync(evt, cancellationToken));
    }

    private Task DispatchBatchAsync(IReadOnlyList<IEventEnvelope> events, CancellationToken cancellationToken)
        => DispatchBatchAsync(events, cancellationToken, allowSplit: true);

    private async Task DispatchBatchAsync(
        IReadOnlyList<IEventEnvelope> events,
        CancellationToken cancellationToken,
        bool allowSplit)
    {
        if (_processor is not IBatchableProcessor batchableProcessor)
        {
            throw new InvalidOperationException(
                $"Processor '{ProcessorId}' was configured for batching but does not implement {nameof(IBatchableProcessor)}.");
        }

        var context = new BatchConsumeContext
        {
            ProcessorId = _processor.ProcessorId,
            ModuleKey = _moduleKey,
            Envelopes = events,
            IsRebuild = _processor.IsRebuilding,
            HaltObserver = this,
            CancellationToken = cancellationToken,
        };

        try
        {
            await _composedBatchMiddleware(context, () => batchableProcessor.ProcessBatchAsync(events, cancellationToken));
        }
        catch (Exception ex) when (allowSplit && events.Count > 1 && ex is not OperationCanceledException)
        {
            var midpoint = events.Count / 2;
            await DispatchBatchAsync(events.Take(midpoint).ToArray(), cancellationToken, allowSplit: true);
            await DispatchBatchAsync(events.Skip(midpoint).ToArray(), cancellationToken, allowSplit: true);
        }
    }

    private bool ShouldUseBatchDispatch =>
        _executionOptions.BatchingMode != ProcessorBatchingMode.Disabled &&
        !_hasUnpairedPerEventMiddlewares &&
        _processor is IBatchableProcessor;
}
