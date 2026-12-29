using Alberto.Configuration;
using Alberto.DeadLetters;
using Alberto.InMemory;
using Alberto.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Alberto.Tests.Subscriptions;

public sealed class DeadLetterRetryHostShutdownTests
{
    private const string ModuleKey = "orders";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_host_stopped_twice_at_once_right_after_start_stops_cleanly(bool leases)
    {
        var ct = TestContext.Current.CancellationToken;
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new DeadLetterDueGateTests.ProbingStore { HoldProbe = hold };
        using var host = BuildHost(store, leases);

        await host.StartAsync(ct);
        await store.ProbeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var app = host.WaitForShutdownAsync(CancellationToken.None);
        var factory = host.StopAsync(CancellationToken.None);
        await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
        hold.SetResult();

        await Task.WhenAll(app, factory).WaitAsync(TimeSpan.FromSeconds(10), ct);
        await ((IAsyncDisposable)host).DisposeAsync();
    }

    [Fact]
    public async Task A_host_stopped_without_being_started_stops_cleanly()
    {
        var store = new DeadLetterDueGateTests.ProbingStore();
        using var host = BuildHost(store);

        await host.StopAsync(TestContext.Current.CancellationToken);
        await host.StopAsync(TestContext.Current.CancellationToken);
        await ((IAsyncDisposable)host).DisposeAsync();

        Assert.False(store.Probes.Reader.TryRead(out _));
    }

    private static IHost BuildHost(DeadLetterDueGateTests.ProbingStore store, bool leases = false)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddAlberto(ModuleKey, module => module
            .WithInMemory()
            .WithControlLoop(o => o with { Leases = o.Leases with { Enabled = leases } }));
        builder.Services.AddKeyedSingleton<IDeadLetterStore>(ModuleKey, store);
        builder.Services.AddKeyedSingleton<IEventProcessor>(ModuleKey, new IdleProcessor());
        return builder.Build();
    }

    private sealed class IdleProcessor : IBatchableProcessor
    {
        public string ProcessorId => "idle";
        public bool IsActive { get; set; } = true;
        public bool IsRebuilding { get; set; }
        public IReadOnlySet<string> HandledEventTypes { get; } = new HashSet<string>(StringComparer.Ordinal);

        public Task ProcessEventAsync(IEventEnvelope @event, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task ProcessBatchAsync(IReadOnlyList<IEventEnvelope> events, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
