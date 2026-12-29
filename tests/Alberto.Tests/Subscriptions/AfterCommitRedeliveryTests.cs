using Alberto.InMemory;
using Alberto.Projections;
using Alberto.Tests.EntityFramework;
using Xunit;

namespace Alberto.Tests.Subscriptions;

/// <summary>
/// <c>afterCommit</c> is at-least-once. The state commits before the callback runs, so when the
/// callback fails, the redelivery finds the documents already past the event and writes nothing;
/// it must still run the callback, or the notice is lost for good.
/// </summary>
public sealed class AfterCommitRedeliveryTests
{
    private readonly InMemoryStateStore<CounterEntity> _store = new();
    private readonly List<long[]> _seen = [];
    private bool _failNext;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Redelivery_after_a_failed_callback_runs_it_again_without_applying_the_events_twice()
    {
        var projection = Projection(EfProjectionTestFixture.BuildDeclaration());
        IEventEnvelope[] events =
        [
            EfTestEnvelopes.ForCounterIncremented("a", amount: 3, position: 1),
            EfTestEnvelopes.ForCounterIncremented("b", amount: 4, position: 2),
        ];

        _failNext = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => projection.ProcessBatchAsync(events, Ct));
        await projection.ProcessBatchAsync(events, Ct);

        Assert.Equal([1L, 2L], Assert.Single(_seen));
        var states = await _store.LoadManyAsync(["a", "b"], Ct);
        Assert.Equal(3, states["a"].Counter);
        Assert.Equal(4, states["b"].Counter);
    }

    [Fact]
    public async Task An_event_that_changes_nothing_does_not_run_the_callback()
    {
        var projection = Projection(DeclareProjection.For<CounterEntity>("changes-nothing")
            .On<CounterIncremented>(
                id: e => e.EntityId,
                apply: (_, _, _) => ProjectionResults.Unchanged<CounterEntity>())
            .Build());

        await projection.ProcessBatchAsync([EfTestEnvelopes.ForCounterIncremented("a", amount: 3, position: 1)], Ct);

        Assert.Empty(_seen);
    }

    private DeclaredAsyncProjection<CounterEntity> Projection(ProjectionDeclaration<CounterEntity> declaration) =>
        new(declaration, _ => _store, afterCommit: (events, _) =>
        {
            if (_failNext)
            {
                _failNext = false;
                throw new InvalidOperationException("The notifier is down.");
            }

            _seen.Add([.. events.Select(e => e.GlobalPosition)]);
            return Task.CompletedTask;
        });
}
