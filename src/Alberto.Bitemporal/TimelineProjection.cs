using System.Diagnostics.CodeAnalysis;
using Alberto.Projections;
using Microsoft.Extensions.DependencyInjection;

namespace Alberto.Bitemporal;

/// <summary>Entry point for declaring a timeline projection.</summary>
/// <example>
/// <code>
/// public static readonly TimelineProjectionDeclaration&lt;SalaryState&gt; Declaration =
///     DeclareTimelineProjection.For&lt;SalaryState&gt;(nameof(SalaryTimelineProjection))
///         .Evolver(new SalaryEvolver())
///         .On&lt;EmployeeHired&gt;(e =&gt; e.EmployeeId.ToString())
///         .On&lt;SalaryRaised&gt;(e =&gt; e.EmployeeId.ToString())
///         .Build();
/// </code>
/// </example>
public static class DeclareTimelineProjection
{
    /// <summary>Starts a timeline projection whose processor id is <paramref name="processorId"/>.</summary>
    public static TimelineProjectionBuilder<TState> For<TState>(string processorId)
        where TState : new()
        => new(processorId);
}

/// <summary>Builds a <see cref="TimelineProjectionDeclaration{TState}"/>.</summary>
public sealed class TimelineProjectionBuilder<TState> where TState : new()
{
    private readonly string _processorId;
    private string? _collection;
    private Evolver<TState>? _evolver;
    private readonly List<Action<ProjectionDeclarationBuilder<TimelineDocument<TState>>, TimelineFolder<TState>>> _handlers = [];

    internal TimelineProjectionBuilder(string processorId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(processorId);
        _processorId = processorId;
    }

    /// <summary>Overrides the storage collection name (defaults to the processor id).</summary>
    public TimelineProjectionBuilder<TState> Collection(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _collection = name;
        return this;
    }

    /// <summary>The evolver that folds a key's facts, in valid-time order, into each phase.</summary>
    public TimelineProjectionBuilder<TState> Evolver(Evolver<TState> evolver)
    {
        ArgumentNullException.ThrowIfNull(evolver);
        _evolver = evolver;
        return this;
    }

    /// <summary>
    /// Adds <typeparamref name="TEvent"/> to the timeline of the key <paramref name="key"/> returns.
    /// Return <see langword="null"/> to leave an event out.
    /// </summary>
    public TimelineProjectionBuilder<TState> On<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TEvent>(
        Func<TEvent, string?> key)
        where TEvent : IEvent
    {
        ArgumentNullException.ThrowIfNull(key);
        _handlers.Add((builder, folder) => builder.On<TEvent>(
            id: key,
            apply: (document, @event, context) => folder.Add(document, @event, context)));
        return this;
    }

    /// <summary>Builds the declaration.</summary>
    /// <exception cref="InvalidOperationException">No evolver, or no event, was declared.</exception>
    public TimelineProjectionDeclaration<TState> Build()
    {
        if (_evolver is null)
            throw new InvalidOperationException(
                $"Timeline projection '{_processorId}': no evolver. Call .Evolver(...) before .Build().");
        if (_handlers.Count == 0)
            throw new InvalidOperationException(
                $"Timeline projection '{_processorId}': no events. Call .On<TEvent>(...) at least once before .Build().");

        return new TimelineProjectionDeclaration<TState>(_processorId, _collection, _evolver, [.. _handlers]);
    }
}

/// <summary>
/// A projection that stores, per key, the <see cref="Timeline{TState}"/> of its facts, re-folded in
/// valid-time order whenever a fact arrives: a correction recorded late lands where it belongs, and
/// a future-dated fact is stored now and read with <c>At(now)</c> when its time comes, with nothing
/// scheduled. Register it with <see cref="TimelineProjectionModuleBuilderExtensions.AddTimelineProjection{TState}"/>.
/// </summary>
public sealed class TimelineProjectionDeclaration<TState> where TState : new()
{
    private readonly string? _collection;
    private readonly Evolver<TState> _evolver;
    private readonly IReadOnlyList<Action<ProjectionDeclarationBuilder<TimelineDocument<TState>>, TimelineFolder<TState>>> _handlers;

    internal TimelineProjectionDeclaration(
        string processorId,
        string? collection,
        Evolver<TState> evolver,
        IReadOnlyList<Action<ProjectionDeclarationBuilder<TimelineDocument<TState>>, TimelineFolder<TState>>> handlers)
    {
        ProcessorId = processorId;
        _collection = collection;
        _evolver = evolver;
        _handlers = handlers;
    }

    /// <summary>The processor id: checkpoint key, and half of the reader factory's DI key.</summary>
    public string ProcessorId { get; }

    /// <summary>
    /// The ordinary projection this timeline projection runs as, folding through
    /// <paramref name="serializer"/>. <c>AddTimelineProjection</c> calls this with the module's own
    /// serializer; call it directly only to unit-test the projection with <c>ProjectionSpec</c>.
    /// </summary>
    /// <param name="serializer">A serializer over the module's event registry.</param>
    /// <param name="options">The module's settings, for its tie-break. Defaults to position.</param>
    public ProjectionDeclaration<TimelineDocument<TState>> ToProjection(
        EventSerializer serializer,
        BitemporalOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(serializer);
        return ToProjection(new TimelineFolder<TState>(_evolver)
        {
            Serializer = serializer,
            ByDecisionTime = options?.TieBreaksByDecisionTime ?? false,
        });
    }

    internal ProjectionDeclaration<TimelineDocument<TState>> ToProjection(TimelineFolder<TState> folder)
    {
        var builder = DeclareProjection.For<TimelineDocument<TState>>(ProcessorId);
        if (_collection is not null)
            builder.Collection(_collection);
        foreach (var handler in _handlers)
            handler(builder, folder);
        return builder.Build();
    }

    internal TimelineFolder<TState> NewFolder() => new(_evolver);
}

/// <summary>Registers timeline projections on a module.</summary>
public static class TimelineProjectionModuleBuilderExtensions
{
    /// <summary>
    /// Registers <paramref name="declaration"/> as an ordinary projection of
    /// <see cref="TimelineDocument{TState}"/>s, so everything <c>AddProjection</c> provides applies:
    /// a store per tenant, <c>.WithRebuilds()</c>, dead letters, and the reader factory keyed
    /// <c>"{moduleKey}:{processorId}"</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Requires the module's events to be declared (<c>WithEventsFrom</c> or <c>WithEvents</c>):
    /// facts are stored and re-read through the module's serializer, so upcasters keep applying.
    /// </para>
    /// <para>
    /// Name each projection's storage: <c>PostgresStateStore</c> defaults its projection type to
    /// <c>typeof(TState).Name</c>, which is <c>TimelineDocument`1</c> for every timeline projection,
    /// so two of them in one schema would overwrite each other's documents for the same key.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// m.AddTimelineProjection(SalaryTimelineProjection.Declaration,
    ///     ctx =&gt; tenant =&gt; new PostgresStateStore&lt;TimelineDocument&lt;SalaryState&gt;&gt;(
    ///         dataSource, MyJsonContext.Default.TimelineDocumentSalaryState,
    ///         projectionType: nameof(SalaryTimelineProjection), schema: schema, tenantId: tenant));
    ///
    /// // read:
    /// var store = sp.GetRequiredKeyedService&lt;Func&lt;string?, IStateStore&lt;TimelineDocument&lt;SalaryState&gt;&gt;&gt;&gt;(
    ///     $"payroll:{nameof(SalaryTimelineProjection)}")(tenantId);
    /// var salary = (await store.LoadTimelineAsync(employeeId, ct)).At(timeProvider.GetUtcNow());
    /// </code>
    /// </example>
    public static AlbertoModuleBuilder AddTimelineProjection<TState>(
        this AlbertoModuleBuilder builder,
        TimelineProjectionDeclaration<TState> declaration,
        Func<ProjectionStoreContext, Func<string?, IStateStore<TimelineDocument<TState>>>> stateStoreFactory)
        where TState : new()
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(stateStoreFactory);

        // The declaration is static and built before DI exists, but folding needs the module's
        // serializer. Each registration gets its own folder, filled in from the service provider
        // the first time the projection's store factory runs, which is before its first event.
        // The keys come from Register callbacks so a sharded module finds its shards' serializers
        // (registered under "module#shard"); every shard's is built from the same registry.
        var folder = declaration.NewFolder();
        var serviceKeys = new List<string>();
        builder.Register(context => serviceKeys.Add(context.ModuleKey));

        return builder.AddProjection(declaration.ToProjection(folder), context =>
        {
            if (folder.Serializer is null)
            {
                // Same tie-break as the module's Timelines, or the stored timeline and a fresh read
                // would disagree. No WithBitemporal means the default: position.
                folder.ByDecisionTime = serviceKeys
                    .Select(key => context.Services.GetKeyedService<BitemporalOptions>(key))
                    .FirstOrDefault(options => options is not null)?.TieBreaksByDecisionTime ?? false;
                folder.Serializer = serviceKeys
                    .Select(key => context.Services.GetKeyedService<EventSerializer>(key))
                    .FirstOrDefault(serializer => serializer is not null)
                    ?? throw new InvalidOperationException(
                        $"Alberto module '{builder.ModuleKey}' registers timeline projection " +
                        $"'{declaration.ProcessorId}' but declares no events. Call .WithEventsFrom(...) " +
                        "or .WithEvents(registry) on the module.");
            }

            return stateStoreFactory(context);
        });
    }
}

/// <summary>Adds one event to a key's timeline document and re-folds it.</summary>
internal sealed class TimelineFolder<TState> where TState : new()
{
    private readonly Evolver<TState> _evolver;

    internal TimelineFolder(Evolver<TState> evolver) => _evolver = evolver;

    internal EventSerializer? Serializer { get; set; }

    internal bool ByDecisionTime { get; set; }

    internal ProjectionResult<TimelineDocument<TState>> Add(
        TimelineDocument<TState> document,
        IEvent @event,
        ProjectionContext context)
    {
        var serializer = Serializer ?? throw new InvalidOperationException(
            "A timeline projection ran before its module's serializer was resolved.");

        // Redelivery (a retry, a dead letter replayed) must not add the fact twice.
        if (document.Facts.Exists(fact => fact.Position == context.Position))
            return ProjectionResults.Unchanged<TimelineDocument<TState>>();

        var type = serializer.Registry.TryGetByType(@event.GetType(), out var descriptor)
            ? descriptor.EventType
            : EventType.FromType(@event.GetType());
        var validFrom = @event is IValidTime valid ? valid.ValidFrom : context.Timestamp;
        List<TimelineFact> facts =
        [
            .. document.Facts,
            new TimelineFact(context.Position, validFrom, context.Timestamp, type.Id, type.Version, serializer.Serialize(@event)),
        ];

        // ponytail: re-deserializes the key's every fact per event; boundaries are short. Cache
        // deserialized facts per key if a key ever grows into the thousands.
        var timeline = Timelines.Fold(
            facts.Select(fact =>
            {
                // Times come from the payload as read now, not as stored: an upcaster added since may
                // have changed them, and a fresh read through Timelines would see the upcast value.
                var payload = serializer.Deserialize(ToEnvelope(fact, context.TenantId));
                var validFrom = payload is IValidTime valid ? valid.ValidFrom : fact.RecordedAt;
                return new Timelines.Fact(
                    validFrom, BitemporalOptions.DecidedAt(payload, fact.RecordedAt), fact.Position, payload);
            }).ToList(),
            _evolver,
            ByDecisionTime);

        return new TimelineDocument<TState> { Facts = facts, Phases = [.. timeline.Phases] };
    }

    private static EventEnvelope ToEnvelope(TimelineFact fact, string? tenantId) => new()
    {
        Id = Guid.Empty,
        TenantId = tenantId,
        GlobalPosition = fact.Position,
        EventType = new EventType(fact.EventType, fact.Version),
        Tags = [],
        EventData = fact.Data,
        Metadata = new Dictionary<string, string>(),
        CreatedAt = fact.RecordedAt,
    };
}
