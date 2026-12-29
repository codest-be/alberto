using Alberto.Benchmarks.Harness;
using Alberto.Checkpoints;
using Alberto.Postgres;
using Alberto.Projections;
using Alberto.Subscriptions;
using Alberto.Tenancy;
using BenchmarkDotNet.Attributes;
using Npgsql;

namespace Alberto.Benchmarks.Workloads;

/// <summary>How the events of a catch-up are spread over tenants.</summary>
public enum CatchUpTenancy
{
    /// <summary>A module without <c>.WithTenancy()</c>.</summary>
    Single,

    /// <summary>
    /// Twenty tenants taking turns, one event each: what a log looks like when many tenants are
    /// active at once, and the worst case for a processor that handles a batch per tenant.
    /// </summary>
    Interleaved,
}

/// <summary>
/// Cold catch-up of one JSONB projection through a real <see cref="ControlLoop"/>: read a page,
/// fold it, write the documents, save the checkpoint, until the head. The reported mean is the time
/// per event, so its reciprocal is catch-up (and rebuild replay) throughput.
/// </summary>
[Config(typeof(BenchmarkConfig))]
public class CatchUpBenchmarks
{
    private const int Events = 10_000;
    private const int Tenants = 20;
    private const int DocumentsPerTenant = 50;

    private NpgsqlDataSource _dataSource = null!;
    private IEventStoreBackend _backend = null!;
    private EventStoreHead _head = null!;
    private int _run;

    /// <summary>100 is the live default, 1000 the rebuild default.</summary>
    [Params(100, 1_000)]
    public int BatchSize { get; set; }

    [Params(CatchUpTenancy.Single, CatchUpTenancy.Interleaved)]
    public CatchUpTenancy Tenancy { get; set; }

    [GlobalSetup]
    public async Task Setup()
    {
        var singleTenant = Tenancy == CatchUpTenancy.Single;
        var database = await BenchmarkDatabase.Instance;
        var connectionString = await database.CreateFreshDatabaseAsync(
            $"{nameof(CatchUpBenchmarks)}{BatchSize}{Tenancy}", singleTenant);

        // The pool settings a module registered with .WithPostgres() gets.
        _dataSource = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(connectionString)
        {
            MaxPoolSize = 20,
            MaxAutoPrepare = 50,
            AutoPrepareMinUsages = 5,
        }.ConnectionString);

        IEventStoreHeadBackend headBackend;
        if (singleTenant)
        {
            var backend = new PostgresEventStoreBackend(_dataSource);
            foreach (var chunk in Enumerable.Range(0, Events).Chunk(1_000))
                await backend.AppendAsync(chunk.Select(i => Event(i % (Tenants * DocumentsPerTenant))).ToArray());
            (_backend, headBackend) = (backend, backend);
        }
        else
        {
            await SeedInterleavedAsync();
            var backend = new TenantEventStoreDecorator(
                new PostgresTenantEventStoreBackend(_dataSource), new TenantAccessor(new TenantContext()));
            (_backend, headBackend) = (backend, backend);
        }

        await using (var analyze = _dataSource.CreateCommand("VACUUM ANALYZE"))
            await analyze.ExecuteNonQueryAsync();

        _head = new EventStoreHead(headBackend);
        await _head.StartAsync(CancellationToken.None);
        while (_head.Current < Events)
            await Task.Delay(10);

        await CatchUp();
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        await _head.StopAsync(CancellationToken.None);
        await _dataSource.DisposeAsync();
    }

    [Benchmark(OperationsPerInvoke = Events), BenchmarkCategory(Categories.Processing, Categories.Smoke)]
    public async Task CatchUp()
    {
        // A new processor id per run is a new checkpoint and a new set of documents.
        var processorId = $"catch-up-{++_run}";
        var folded = 0;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var declaration = DeclareProjection.For<CatchUpDocument>(processorId)
            .On<CatchUpHappened>(e => e.Document, (state, e, _) =>
            {
                if (++folded == Events) done.TrySetResult();
                return state with { Count = state.Count + 1, Total = state.Total + e.Amount };
            })
            .Build();

        var projection = new DeclaredAsyncProjection<CatchUpDocument>(
            declaration,
            tenant => new PostgresStateStore<CatchUpDocument>(_dataSource, processorId, tenantId: tenant));

        await using var checkpoints = new CachingCheckpointStore(new PostgresCheckpointStore(_dataSource));
        await using var loop = new ControlLoop(
            projection, _head, _backend, checkpoints, TimeSpan.FromMilliseconds(250), BatchSize);

        await loop.StartAsync(CancellationToken.None);
        await done.Task.WaitAsync(TimeSpan.FromMinutes(2));
        await loop.StopAsync(CancellationToken.None);
    }

    private static EventToPersist Event(int document) => new()
    {
        EventType = new EventType("catch-up-happened"),
        Tags = [new EventTag("document", document.ToString())],
        EventData = $$"""{"Document":"doc-{{document}}","Amount":3}""",
    };

    // One append per event would take a minute per case; the log's shape is what matters here, not
    // how it was written.
    private async Task SeedInterleavedAsync()
    {
        await using var seed = _dataSource.CreateCommand($$"""
            WITH e AS (
                INSERT INTO alberto_events (tenant_id, event_id, event_type, event_tags, event_data, event_metadata)
                SELECT 'tenant-' || i % {{Tenants}}, gen_random_uuid(), 'catch-up-happened',
                       ARRAY['document:' || d],
                       jsonb_build_object('Document', 'doc-' || d, 'Amount', 3), '{}'::jsonb
                FROM (SELECT i, (i / {{Tenants}}) % {{DocumentsPerTenant}} AS d
                      FROM generate_series(0, {{Events - 1}}) i ORDER BY i) s
                RETURNING tenant_id, event_type, event_tags, global_position),
            t AS (
                INSERT INTO alberto_event_type_positions (tenant_id, event_type, global_position)
                SELECT tenant_id, event_type, global_position FROM e)
            INSERT INTO alberto_event_tag_positions (tenant_id, tag, global_position)
            SELECT tenant_id, unnest(event_tags), global_position FROM e
            """);
        await seed.ExecuteNonQueryAsync();
    }
}

/// <summary>
/// Loading a decision model: every event of one boundary, read from Postgres, deserialized and
/// folded, as a command handler does before it decides. The reported mean is the time per event.
/// </summary>
[Config(typeof(BenchmarkConfig))]
public class BoundaryLoadBenchmarks
{
    private const int Events = 10_000;

    private NpgsqlDataSource _dataSource = null!;
    private PostgresEventStoreBackend _backend = null!;
    private readonly EventSerializer _serializer = EventSerializer.FromAssembly(typeof(CatchUpHappened).Assembly);
    private readonly BoundaryEvolver _evolver = new();
    private static readonly DcbQuery Query = DcbQuery.ByTags(new EventTag("boundary", "1"));

    [GlobalSetup]
    public async Task Setup()
    {
        var database = await BenchmarkDatabase.Instance;
        var connectionString = await database.CreateFreshDatabaseAsync(nameof(BoundaryLoadBenchmarks), singleTenant: true);
        _dataSource = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(connectionString)
        {
            MaxPoolSize = 20,
            MaxAutoPrepare = 50,
            AutoPrepareMinUsages = 5,
        }.ConnectionString);
        _backend = new PostgresEventStoreBackend(_dataSource);

        foreach (var chunk in Enumerable.Range(0, Events).Chunk(1_000))
        {
            await _backend.AppendAsync(chunk.Select(i => new EventToPersist
            {
                EventType = new EventType("catch-up-happened"),
                Tags = [new EventTag("boundary", "1"), new EventTag("line", i.ToString())],
                EventData = $$"""{"Document":"doc-{{i}}","Amount":3}""",
            }).ToArray());
        }

        await using (var analyze = _dataSource.CreateCommand("VACUUM ANALYZE"))
            await analyze.ExecuteNonQueryAsync();

        for (var i = 0; i < 30; i++)
            await Load();
    }

    [GlobalCleanup]
    public async Task Cleanup() => await _dataSource.DisposeAsync();

    [Benchmark(OperationsPerInvoke = Events), BenchmarkCategory(Categories.Processing, Categories.Smoke)]
    public async Task<BoundaryState> Load()
    {
        var state = new BoundaryState();
        await foreach (var envelope in _backend.StreamAsync(Query))
            state = _evolver.Evolve(state, _serializer.Deserialize(envelope));
        return state;
    }

    /// <summary>The same load by a consumer that reads both parts of every tag.</summary>
    [Benchmark(OperationsPerInvoke = Events), BenchmarkCategory(Categories.Processing)]
    public async Task<int> LoadReadingTags()
    {
        var length = 0;
        await foreach (var envelope in _backend.StreamAsync(Query))
        {
            foreach (var tag in envelope.Tags)
                length += tag.Concept.Length + tag.Id.Length;
        }
        return length;
    }
}

[EventType("catch-up-happened")]
public sealed record CatchUpHappened(string Document, int Amount) : IEvent;

public sealed record CatchUpDocument
{
    public int Count { get; init; }
    public long Total { get; init; }
}

public sealed record BoundaryState(long Total = 0)
{
    public BoundaryState() : this(0) { }
}

public sealed partial class BoundaryEvolver : Evolver<BoundaryState>, IEvolve<BoundaryState, CatchUpHappened>
{
    public BoundaryState Apply(BoundaryState state, CatchUpHappened e) => new(state.Total + e.Amount);
}
