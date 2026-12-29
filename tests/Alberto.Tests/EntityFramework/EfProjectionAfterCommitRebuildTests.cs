using Alberto.EntityFramework;
using Alberto.InMemory;
using Alberto.Projections;
using Alberto.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Alberto.Tests.EntityFramework;

/// <summary>
/// EF-5: the <c>afterCommit</c> callback fires on the live processor and deliberately does
/// <b>not</b> fire on a rebuild's shadow processor.
/// </summary>
/// <remarks>
/// <para>
/// The asymmetry is the point, and it is pinned here because it reads like an oversight at the
/// registration site. A shadow processor replays the whole log from position 0 into a version no
/// reader can see. <c>afterCommit</c> is a side effect on the outside world — notifications, cache
/// invalidation, downstream messages — so firing it per replayed event would re-emit every one of
/// those for the whole of history, once per rebuild, for state that is not live. A webhook that
/// has already fired cannot be unfired; a derived thing that was not refreshed can be refreshed
/// after promotion.
/// </para>
/// <para>
/// If someone later decides a rebuild should fire it, this test is what they have to change
/// deliberately, together with the documented contract on the overload.
/// </para>
/// </remarks>
[Trait("Category", "Integration")]
public sealed class EfProjectionAfterCommitRebuildTests(EfProjectionTestFixture fixture)
    : IClassFixture<EfProjectionTestFixture>
{
    private const string ProcessorId = "after-commit-projection";
    private const string ModuleKey = "orders";

    [Fact]
    public async Task Live_processor_fires_afterCommit_for_the_events_it_handled()
    {
        var entityId = Guid.NewGuid().ToString();
        var (provider, seen) = BuildProvider();

        var live = provider.GetRequiredKeyedService<IEventProcessor>(ModuleKey);
        await ProcessAsync(live, EfTestEnvelopes.ForCounterIncremented(entityId, amount: 3, position: 1));

        // the live path is what afterCommit exists for
        Assert.Equal(1, Assert.Single(Assert.Single(seen)).GlobalPosition);
    }

    [Fact]
    public async Task Shadow_rebuild_processor_does_not_fire_afterCommit()
    {
        var entityId = Guid.NewGuid().ToString();
        var (provider, seen) = BuildProvider();

        var rebuildable = provider.GetRequiredKeyedService<RebuildableProjection>(ModuleKey);
        var shadow = rebuildable.CreateProcessor(ProjectionVersion.From(() => 2));

        await ProcessAsync(shadow, EfTestEnvelopes.ForCounterIncremented(entityId, amount: 3, position: 1));

        // The write itself must still happen — this is a rebuild doing its job, minus the
        // side effect. Asserting only "no callback" would also pass if the processor did nothing.
        var versions = await fixture.ReadVersionsAsync(entityId);
        Assert.Equal(3, Assert.Contains(2, versions).Counter);

        // a rebuild replays history into a version nothing reads yet; re-emitting every notification the
        // system has ever sent is not a rebuild, it is a second delivery
        Assert.Empty(seen);
    }

    [Fact]
    public async Task Redelivery_after_a_failed_callback_runs_it_again()
    {
        var entityId = Guid.NewGuid().ToString();
        var (provider, seen) = BuildProvider(failFirst: true);
        var live = provider.GetRequiredKeyedService<IEventProcessor>(ModuleKey);
        var evt = EfTestEnvelopes.ForCounterIncremented(entityId, amount: 3, position: 1);

        await Assert.ThrowsAsync<InvalidOperationException>(() => ProcessAsync(live, evt));
        await ProcessAsync(live, evt);

        // the first attempt already committed the row, so the retry writes nothing; it must still notify
        Assert.Single(seen);
        Assert.Equal(3, (await fixture.ReadEntityAsync(entityId))!.Counter);
    }

    /// <summary>
    /// Registers the module through the real <c>AddEfProjection</c> afterCommit overload — the
    /// point is to exercise the registration both processors are built by, not a hand-rolled
    /// processor — and returns the provider plus the list the callback appends to.
    /// </summary>
    private (ServiceProvider Provider, List<IReadOnlyList<IEventEnvelope>> Seen) BuildProvider(bool failFirst = false)
    {
        var seen = new List<IReadOnlyList<IEventEnvelope>>();

        var services = new ServiceCollection();
        services.AddAlberto(ModuleKey, m =>
        {
            m.WithInMemory();
            m.WithEntityFramework<EfTestDbContext>(o => o.UseNpgsql(fixture.ConnectionString));
            m.AddEfProjection<CounterEntity, EfTestDbContext>(
                EfProjectionTestFixture.BuildDeclaration(ProcessorId),
                afterCommit: _ => (events, _) =>
                {
                    if (failFirst)
                    {
                        failFirst = false;
                        throw new InvalidOperationException("The notifier is down.");
                    }

                    lock (seen) seen.Add(events);
                    return Task.CompletedTask;
                });
        });

        return (services.BuildServiceProvider(), seen);
    }

    private static Task ProcessAsync(IEventProcessor processor, IEventEnvelope envelope) =>
        processor is IBatchableProcessor batchable
            ? batchable.ProcessBatchAsync([envelope], TestContext.Current.CancellationToken)
            : processor.ProcessEventAsync(envelope, TestContext.Current.CancellationToken);
}
