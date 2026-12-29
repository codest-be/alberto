#pragma warning disable ALB9002 // DI registration layer for the experimental processor health check.
using Alberto.Configuration;
using Alberto.Checkpoints;
using Alberto.DeadLetters;
using Alberto.Leases;
using Alberto.Projections;
using Alberto.Subscriptions;
using Alberto.Telemetry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Alberto;

/// <summary>
/// Registers the per-processor control loops, the event store head, and the dead letter retry
/// loop for one module. Every setting is read from the validated
/// <see cref="AlbertoModuleDefinition"/> at resolution time, so values supplied through
/// configuration reach the running loop.
/// </summary>
internal static class ControlLoopRegistration
{
    internal static void Register(AlbertoModuleContext context)
    {
        var services = context.Services;
        var moduleKey = context.ModuleKey;

        static ControlLoopOptions Options(IServiceProvider sp, string moduleKey) =>
            sp.GetRequiredService<IOptionsMonitor<AlbertoModuleDefinition>>().Get(moduleKey).ControlLoop;

        static IErrorClassifier Classifier(IServiceProvider sp, string moduleKey) =>
            sp.GetKeyedService<IErrorClassifier>(moduleKey) ?? DefaultErrorClassifier.Instance;

        static IEventStoreBackend Backend(IServiceProvider sp, string moduleKey) =>
            sp.GetKeyedService<IEventStoreBackend>($"{moduleKey}:consumer")
            ?? sp.GetKeyedService<IEventStoreBackend>(moduleKey)
            ?? throw new InvalidOperationException(
                $"No event store backend is registered for Alberto module '{moduleKey}'. " +
                "Call .WithPostgres(...) or .WithInMemory() on the module builder.");

        services.AddKeyedSingleton<EventStoreHead>(moduleKey, (sp, _) =>
        {
            var options = Options(sp, moduleKey);
            var headBackend = Backend(sp, moduleKey) as IEventStoreHeadBackend
                ?? throw new InvalidOperationException(
                    $"The event store backend registered for Alberto module '{moduleKey}' does not " +
                    "implement IEventStoreHeadBackend. All built-in backends implement this interface. " +
                    "If you are using a custom backend, implement IEventStoreHeadBackend alongside " +
                    "IEventStoreBackend to enable subscriber head tracking.");

            // Optional push-wakeup — present only when a backend registers it (e.g. Postgres LISTEN/NOTIFY).
            var signal = sp.GetKeyedService<IEventAppendedSignal>(moduleKey);

            return new EventStoreHead(
                headBackend,
                options.HeadRefreshInterval,
                options.HeadWindowSize,
                sp.GetService<ILogger<EventStoreHead>>(),
                signal,
                options.DrainTimeout,
                sp.GetService<TimeProvider>(),
                moduleKey,
                instruments: AlbertoInstruments.For(sp));
        });

        services.AddSingleton<IHostedService>(sp =>
            sp.GetRequiredKeyedService<EventStoreHead>(moduleKey));

        // Liveness observation board: every live loop reports its heartbeat and fault state
        // here; the health check below reads it. Shadow rebuild loops do not report (see
        // ProcessorHealthState remarks).
        services.AddKeyedSingleton<ProcessorHealthState>(moduleKey);

        // Adds the check to the host's health-check pipeline if it has one. Configuring the
        // options is inert on its own — an app that never calls AddHealthChecks() has no
        // HealthCheckService to read them, so this costs nothing and needs no opt-in.
        services.Configure<HealthCheckServiceOptions>(options => options.Registrations.Add(
            new HealthCheckRegistration(
                $"alberto-processors-{moduleKey}",
                sp =>
                {
                    var loopOptions = Options(sp, moduleKey);

                    // 5× the polling interval with a 5-second floor: one slow poll cycle must
                    // not read as a wedge, and slow-polling modules get proportional slack.
                    // Neither says how long a handler may take, which is what StaleAfter is for.
                    var stalenessThreshold = loopOptions.StaleAfter ?? Max(
                        TimeSpan.FromSeconds(5), loopOptions.PollingInterval * 5);

                    return new ProcessorHealthCheck(
                        moduleKey,
                        sp.GetRequiredKeyedService<ProcessorHealthState>(moduleKey),
                        stalenessThreshold,
                        // Lag is too noisy standalone (a restarting host catches up
                        // legitimately), so the Degraded verdict is disabled by default.
                        degradedLagThreshold: long.MaxValue,
                        sp.GetService<TimeProvider>());
                },
                failureStatus: HealthStatus.Unhealthy,
                tags: ["alberto", "processors"])));

        // Read-your-writes: wait for a processor instead of sleeping for a guess.
        services.AddKeyedSingleton<ProjectionCatchUp>(moduleKey, (sp, _) =>
        {
            var options = Options(sp, moduleKey);

            // A wait that expires before the loop has had a chance to poll would report a
            // healthy processor as stuck, so the default floor is a few polls rather than a
            // flat five seconds a slow-polling module would trip over.
            var defaultTimeout = Max(TimeSpan.FromSeconds(5), options.PollingInterval * 3);

            return new ProjectionCatchUp(
                Backend(sp, moduleKey),
                sp.GetRequiredKeyedService<ICheckpointStore>(moduleKey),
                defaultTimeout,
                // With leases a processor runs on one replica; the others only see it in the store.
                readStore: options.Leases.Enabled);
        });

        static TimeSpan Max(TimeSpan left, TimeSpan right) => left > right ? left : right;

        // One ControlLoop per registered IEventProcessor.
        //
        // Registered keyed rather than straight as IHostedService because the group is also the
        // module's ILiveLoopSuspender: RebuildCoordinator parks a processor's live loop for the
        // length of a promotion, and it has to park the same instance the host is running. The
        // IHostedService registration below resolves this one.
        services.AddKeyedSingleton<ILiveLoopSuspender>(moduleKey, (sp, _) =>
        {
            var options = Options(sp, moduleKey);
            var processors = sp.GetKeyedServices<IEventProcessor>(moduleKey).ToList();

            var head = sp.GetRequiredKeyedService<EventStoreHead>(moduleKey);
            var backend = Backend(sp, moduleKey);
            var checkpoints = sp.GetRequiredKeyedService<ICheckpointStore>(moduleKey);
            var logger = sp.GetService<ILogger<ControlLoop>>();

            // ControlLoopAssembler composes the middleware chain once and derives
            // hasUnpairedPerEventMiddlewares internally, so both this path and the
            // shadow-rebuild path (AlbertoModuleBuilderExtensions) share a single assembly seam.
            var assembler = new ControlLoopAssembler(
                sp.GetKeyedServices<ConsumeMiddleware>(moduleKey).ToList(),
                sp.GetKeyedServices<BatchConsumeMiddleware>(moduleKey).ToList(),
                options.Retry,
                Classifier(sp, moduleKey),
                sp.GetKeyedService<IDeadLetterStore>(moduleKey),
                sp.GetService<TimeProvider>(),
                sp.GetService<ILoggerFactory>()?.CreateLogger($"Alberto.DeadLetter.{moduleKey}"),
                AlbertoInstruments.For(sp),
                ProcessorPolicies.For(sp, moduleKey));

            var healthState = sp.GetRequiredKeyedService<ProcessorHealthState>(moduleKey);

            var loops = processors
                .Select(p => assembler.Create(p, head, backend, checkpoints,
                    options.PollingInterval, options.BatchSize, moduleKey,
                    logger: logger,
                    drainTimeout: options.DrainTimeout,
                    healthState: healthState))
                .ToList();

            if (!options.Leases.Enabled)
                return new ControlLoopGroup(loops);

            var replicaId = options.Leases.EffectiveReplicaId;

            // Backstop for a backend that permits leases but registers no manager. The built-in
            // backends are already covered: both in-memory and Postgres register one. What reaches here
            // is a custom IAlbertoBackendDescriptor whose Validate does not object — resolve with
            // GetKeyedService so that becomes a diagnostic rather than a raw DI exception.
            var leaseManager = sp.GetKeyedService<IProcessorLeaseManager>(moduleKey)
                ?? throw new InvalidOperationException(
                    $"ALB0025: Alberto module '{moduleKey}' has Leases.Enabled = true but no " +
                    "IProcessorLeaseManager is registered under that module key, so leases " +
                    "cannot be acquired, renewed or fenced." + Environment.NewLine +
                    "  → Register an IProcessorLeaseManager for this module, switch to " +
                    ".WithPostgres(...), which provides one, or disable leases via " +
                    ".WithControlLoop(o => o with { Leases = o.Leases with { Enabled = false } }) " +
                    $"or by setting 'Alberto:Modules:{moduleKey}:ControlLoop:Leases:Enabled' to false.");

            // Enable fenced checkpoint writes and wire the group-stop handler through
            // IFencableCheckpointStore.SubscribeFenceViolation so that it coexists with
            // the per-loop cancellation handlers already subscribed by ControlLoopAssembler.
            // Any wrapper that also implements IFencableCheckpointStore is reached correctly;
            // wrapping without implementing it skips the fencing block — visible to the
            // integrator rather than a silent no-op.
            LeaseAwareControlLoopGroup? leaseGroup = null;
            if (checkpoints is IFencableCheckpointStore fencable)
            {
                // The token provider is resolved per flush rather than captured once: a replica
                // that loses a lease and takes it back is issued a new generation, and the old
                // one must stop being presented the moment the lease is gone. leaseGroup is
                // assigned just below and is captured by reference, as with OnFenceViolation.
                fencable.SetFencingContext(
                    new FencingContext(
                        moduleKey, replicaId,
                        FenceTokenProvider: processorId => leaseGroup?.GetFenceToken(processorId) ?? 0));

                // Subscribed BEFORE the group is constructed so the variable is captured by
                // reference and is assigned by the time the lambda first runs.
                // Fire-and-forget: stop only the fenced-out processor so it stops dispatching
                // duplicate side effects; its siblings keep their leases and a later scan can
                // take this one back. The callback is synchronous; discarding the Task is
                // intentional.
                fencable.SubscribeFenceViolation(violatingProcessorId =>
                {
                    if (leaseGroup is { } group)
                        _ = group.StopProcessorAsync(violatingProcessorId);
                });
            }

            leaseGroup = new LeaseAwareControlLoopGroup(
                loops, leaseManager, moduleKey, replicaId,
                sp.GetService<ILogger<LeaseAwareControlLoopGroup>>(),
                checkpoints is CachingCheckpointStore caching ? caching.FlushAsync : null,
                rebalance: options.Leases.Rebalance,
                forgetCheckpoint: checkpoints is CachingCheckpointStore forgetting ? forgetting.ForgetAsync : null);

            return leaseGroup;
        });

        services.AddSingleton<IHostedService>(sp =>
            (IHostedService)sp.GetRequiredKeyedService<ILiveLoopSuspender>(moduleKey));

        // Dead letter retry loop — dedicated polling for operator-requested retries.
        services.AddSingleton<IHostedService>(sp =>
        {
            var options = Options(sp, moduleKey);
            var processors = sp.GetKeyedServices<IEventProcessor>(moduleKey).ToList();
            var deadLetterStore = sp.GetKeyedService<IDeadLetterStore>(moduleKey)
                ?? throw new InvalidOperationException(
                    $"No IDeadLetterStore registered for module '{moduleKey}'. " +
                    "The dead letter retry loop requires a dead letter store.");

            var classifier = Classifier(sp, moduleKey);
            var logger = sp.GetService<ILogger<DeadLetterRetryLoop>>();
            var timeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System;

            var middlewares = new List<ConsumeMiddleware>(sp.GetKeyedServices<ConsumeMiddleware>(moduleKey))
            {
                ConsumeMiddlewares.RetryAndDeadLetterOn(
                    AlbertoInstruments.For(sp), options.Retry, classifier, deadLetterStore, timeProvider, logger,
                    ProcessorPolicies.For(sp, moduleKey, retryLoop: true)),
            };

            var replicaId = options.Leases.EffectiveReplicaId;

            // With leases on, a processor's retries run only where its lease is held, and between
            // its live dispatches there.
            var heldLoop = options.Leases.Enabled
                ? ((LeaseAwareControlLoopGroup)sp.GetRequiredKeyedService<ILiveLoopSuspender>(moduleKey)).HeldLoop
                : (Func<string, ControlLoop?>?)null;

            // Automatic retry needs an atomic claim-and-fence, which is the optional
            // IClaimableDeadLetterStore capability rather than part of every store's contract.
            // A store without it can still record and clear dead letters and can still be
            // marked for retry by an operator — nothing will act on the mark, so say so once at
            // startup instead of letting the operator watch a flag that never clears.
            if (deadLetterStore is not IClaimableDeadLetterStore claimableStore)
            {
                logger?.LogWarning(
                    "The dead letter store registered for module '{ModuleKey}' ({StoreType}) does not " +
                    "implement IClaimableDeadLetterStore, so no dead-letter retry loop was started. " +
                    "IDeadLetterStore.MarkForRetryAsync will flag entries and nothing will dispatch them.",
                    moduleKey,
                    deadLetterStore.GetType().FullName);

                return new DeadLetterRetryLoopGroup([]);
            }

            // One "which processors have due dead letters" read per interval for the whole
            // module, instead of one claim per processor, when the store can answer it.
            var gate = claimableStore is IDeadLetterDueProbe probe && processors.Count > 0
                ? new DeadLetterDueGate(
                    probe,
                    processors.Select(p => p.ProcessorId),
                    options.DeadLetterRetry.PollingInterval,
                    timeProvider,
                    logger)
                : null;

            var retryLoops = processors
                .Select(p => new DeadLetterRetryLoop(
                    p,
                    claimableStore,
                    options.DeadLetterRetry.PollingInterval,
                    options.DeadLetterRetry.BatchSize,
                    middlewares,
                    logger,
                    options.DeadLetterRetry.ClaimLease,
                    replicaId,
                    timeProvider: timeProvider,
                    drainTimeout: options.DrainTimeout,
                    gate: gate,
                    heldLoop: heldLoop))
                .ToList();

            return new DeadLetterRetryLoopGroup(retryLoops, gate);
        });
    }
}
