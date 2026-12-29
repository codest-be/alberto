using System.Text.Json;
using Alberto.EntityFramework;
using Alberto.InMemory;
using Alberto.Projections;
using Alberto.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Alberto.Tests.EntityFramework;

/// <summary>
/// The typed <c>afterCommit</c>: a handler class called with the deserialized event once the
/// projection has committed it.
/// </summary>
[Trait("Category", "Integration")]
public sealed class EfProjectionTypedAfterCommitTests(EfProjectionTestFixture fixture)
    : IClassFixture<EfProjectionTestFixture>
{
    private const string ModuleKey = "typed_after_commit";

    [EventType("typed-after-commit-reset")]
    public sealed record CounterReset(string EntityId) : IEvent;

    public sealed class Seen
    {
        public List<(string EntityId, int Amount, long Position, int? CommittedCounter)> Calls { get; } = [];
        public bool FailNext { get; set; }
    }

    public sealed class CounterChanges(Seen seen, IDbContextFactory<EfTestDbContext> contexts)
    {
        public async Task Tell(CounterIncremented e, ReactorContext context, CancellationToken cancellationToken)
        {
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            var row = await db.Counters.AsNoTracking().FirstOrDefaultAsync(c => c.DocumentId == e.EntityId, cancellationToken);

            if (seen.FailNext)
            {
                seen.FailNext = false;
                throw new InvalidOperationException("The notifier is down.");
            }

            seen.Calls.Add((e.EntityId, e.Amount, context.Position, row?.Counter));
        }
    }

    [Fact]
    public async Task Handler_gets_the_typed_event_and_can_read_the_committed_row()
    {
        await using var provider = Build();
        var id = Guid.NewGuid().ToString();

        await ProcessAsync(provider,
            EfTestEnvelopes.ForCounterIncremented(id, amount: 3, position: 1),
            EfTestEnvelopes.ForCounterIncremented(id, amount: 4, position: 2));

        // both calls see 7: the whole batch is committed before the first of them
        Assert.Equal([(id, 3, 1L, 7), (id, 4, 2L, 7)], provider.GetRequiredService<Seen>().Calls);
    }

    [Fact]
    public async Task Handler_that_failed_is_called_again_on_redelivery()
    {
        await using var provider = Build();
        var seen = provider.GetRequiredService<Seen>();
        var id = Guid.NewGuid().ToString();
        var evt = EfTestEnvelopes.ForCounterIncremented(id, amount: 3, position: 1);

        seen.FailNext = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => ProcessAsync(provider, evt));
        await ProcessAsync(provider, evt);

        Assert.Equal([(id, 3, 1L, 3)], seen.Calls);
    }

    [Fact]
    public async Task An_event_the_projection_handles_but_afterCommit_does_not_name_is_ignored()
    {
        await using var provider = Build(DeclareProjection.For<CounterEntity>("counter-projection")
            .On<CounterIncremented>(e => e.EntityId, (state, e, _) => new CounterEntity { Counter = state.Counter + e.Amount })
            .On<CounterReset>(e => e.EntityId, (_, _, _) => new CounterEntity())
            .Build());
        var id = Guid.NewGuid().ToString();

        await ProcessAsync(provider,
            EfTestEnvelopes.ForCounterIncremented(id, amount: 3, position: 1),
            new EventEnvelope
            {
                Id = Guid.NewGuid(),
                TenantId = "test-tenant",
                GlobalPosition = 2,
                EventType = new EventType("typed-after-commit-reset"),
                Tags = [],
                EventData = JsonSerializer.Serialize(new CounterReset(id)),
                Metadata = new Dictionary<string, string>(),
                CreatedAt = DateTime.UtcNow,
            });

        Assert.Equal([(id, 3, 1L, 0)], provider.GetRequiredService<Seen>().Calls);
    }

    private ServiceProvider Build(ProjectionDeclaration<CounterEntity>? declaration = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<Seen>();
        services.AddAlberto(ModuleKey, m => m
            .WithInMemory()
            .WithEntityFramework<EfTestDbContext>(o => o.UseNpgsql(fixture.ConnectionString))
            .AddEfProjection<CounterEntity, EfTestDbContext, CounterChanges>(
                declaration ?? EfProjectionTestFixture.BuildDeclaration(),
                on => on.On<CounterIncremented>((h, e, ctx, ct) => h.Tell(e, ctx, ct))));
        return services.BuildServiceProvider();
    }

    private static Task ProcessAsync(IServiceProvider provider, params IEventEnvelope[] events) =>
        ((IBatchableProcessor)provider.GetRequiredKeyedService<IEventProcessor>(ModuleKey))
            .ProcessBatchAsync(events, TestContext.Current.CancellationToken);
}

public sealed class EfProjectionTypedAfterCommitRegistrationTests
{
    [EventType("typed-after-commit-other")]
    public sealed record Other(string Id) : IEvent;

    public sealed class Handler;

    [Fact]
    public void An_event_the_projection_does_not_handle_is_refused()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => Register(on => on
            .On<CounterIncremented>((_, _, _) => Task.CompletedTask)
            .On<Other>((_, _, _) => Task.CompletedTask)));

        Assert.Contains("typed-after-commit-other", exception.Message);
        Assert.DoesNotContain("counter-incremented", exception.Message);
    }

    [Fact]
    public void An_empty_registration_is_refused() =>
        Assert.Contains("no event types", Assert.Throws<InvalidOperationException>(() => Register(_ => { })).Message);

    private static void Register(Action<ReactorBuilder<Handler>> afterCommit) =>
        new ServiceCollection().AddAlberto("typed_after_commit", m => m
            .WithInMemory()
            .WithEntityFramework<EfTestDbContext>(o => o.UseNpgsql("Host=nowhere"))
            .AddEfProjection<CounterEntity, EfTestDbContext, Handler>(EfProjectionTestFixture.BuildDeclaration(), afterCommit));
}
