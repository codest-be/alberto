using Alberto.Postgres;
using Alberto.Tenancy;
using Xunit;

namespace Alberto.Tests.Postgres;

/// <summary>
/// A caller that supplies its own expected position takes it from
/// <see cref="IEventStore.GetLastPositionAsync"/> before reading the boundary. Tenants append in
/// parallel and share one position sequence, so another tenant can commit a higher position while
/// this tenant still has a lower one in flight. That position must not hide the in-flight event
/// from the conflict check.
/// </summary>
[Trait("Category", "Integration")]
public sealed class TenantLastPositionBoundaryTests(MultiTenantDbFixture fixture)
    : IClassFixture<MultiTenantDbFixture>
{
    [Fact]
    public async Task Last_position_does_not_hide_an_in_flight_append_of_the_same_tenant()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenant = $"seat-{Guid.NewGuid():N}";
        var seat = new EventTag("seat", Guid.NewGuid().ToString("D"));
        var boundary = DcbQuery.ByTags(seat);

        var backend = new PostgresTenantEventStoreBackend(fixture.DataSource);
        var store = new TenantEventStoreDecorator(backend, new FixedTenant(tenant));

        var drawn = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstClaim = store.AppendAsync(
            [Claim(seat)], boundary, 0,
            async (events, _, token) =>
            {
                drawn.TrySetResult(events.Single().GlobalPosition);
                await release.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
            }, ct);

        long expected;
        try
        {
            var inFlight = await drawn.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            var other = await backend.AppendForTenant($"other-{Guid.NewGuid():N}", [Claim(seat)], cancellationToken: ct);
            Assert.True(other.Single().GlobalPosition > inFlight);

            expected = await store.GetLastPositionAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Empty(await store.ReadAsync(boundary, 0, 10, ct));
        }
        finally
        {
            release.TrySetResult();
        }

        await firstClaim;

        await Assert.ThrowsAsync<DcbConflictException>(
            () => store.AppendAsync([Claim(seat)], boundary, expected, ct));
    }

    private static IEventToPersist Claim(EventTag seat) => new EventToPersist
    {
        EventType = new EventType("seat-claimed"),
        Tags = [seat],
        EventData = "{}",
    };

    private sealed class FixedTenant(string tenantId) : ITenantAccessor
    {
        public string TenantId => tenantId;
        public string? TenantIdOrDefault => tenantId;
        public bool HasTenant => true;
    }
}
