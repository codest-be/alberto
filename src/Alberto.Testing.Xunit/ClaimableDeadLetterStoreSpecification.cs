using Alberto.DeadLetters;
using Xunit;

namespace Alberto.Testing.Xunit;

/// <summary>
/// Conformance specification for <see cref="IClaimableDeadLetterStore"/> implementations —
/// every fact from <see cref="DeadLetterStoreSpecification"/> plus the claim-lease protocol
/// that automatic retry depends on.
///
/// Derive from this class and implement <see cref="CreateClaimableStore"/> to run Alberto's
/// own suite against your implementation. A store that cannot offer an atomic
/// claim-and-fence should derive from <see cref="DeadLetterStoreSpecification"/> instead and
/// not implement <see cref="IClaimableDeadLetterStore"/> at all — a claim that is not atomic
/// hands the same failed event to two workers, which is worse than not retrying it.
/// </summary>
public abstract class ClaimableDeadLetterStoreSpecification : DeadLetterStoreSpecification
{
    /// <summary>
    /// Factory method called once per fact to create the store under test.
    /// </summary>
    protected abstract Task<IClaimableDeadLetterStore> CreateClaimableStore();

    /// <inheritdoc />
    protected override async Task<IDeadLetterStore> CreateStore() => await CreateClaimableStore();

    // ── MarkForRetry + ClaimRetryRequested ────────────────────────────────────

    /// <summary>
    /// Entries marked for retry must become available for claiming via
    /// <c>ClaimRetryRequestedAsync</c>.
    /// </summary>
    [Fact]
    public async Task MarkForRetryAsync_ThenClaimRetryRequested_ReturnsClaim()
    {
        var store = await CreateClaimableStore();
        var entry = NewEntry(ProcessorId);
        await store.StoreAsync(entry, Ct);
        await store.MarkForRetryAsync(ProcessorId, Ct);

        var claims = await store.ClaimRetryRequestedAsync(
            ProcessorId, batchSize: 10, leaseDuration: TimeSpan.FromMinutes(5),
            claimedBy: "worker", cancellationToken: Ct);

        var claim = Assert.Single(claims);
        Assert.Equal(entry.Id, claim.Entry.Id);
    }

    /// <summary>
    /// Entries that are not marked for retry must not be returned by
    /// <c>ClaimRetryRequestedAsync</c>.
    /// </summary>
    [Fact]
    public async Task ClaimRetryRequestedAsync_IgnoresEntriesNotMarkedForRetry()
    {
        var store = await CreateClaimableStore();
        await store.StoreAsync(NewEntry(ProcessorId), Ct);
        // Intentionally NOT calling MarkForRetryAsync

        var claims = await store.ClaimRetryRequestedAsync(
            ProcessorId, batchSize: 10, leaseDuration: TimeSpan.FromMinutes(5),
            claimedBy: "worker", cancellationToken: Ct);

        Assert.Empty(claims);
    }

    /// <summary>
    /// A currently-claimed entry must not be returned by a second
    /// <c>ClaimRetryRequestedAsync</c> call while the first lease is still held.
    /// </summary>
    [Fact]
    public async Task ClaimRetryRequestedAsync_HeldLease_IsNotReclaimable()
    {
        var store = await CreateClaimableStore();
        await store.StoreAsync(NewEntry(ProcessorId), Ct);
        await store.MarkForRetryAsync(ProcessorId, Ct);

        // First worker claims the entry with a generous lease.
        var first = await store.ClaimRetryRequestedAsync(
            ProcessorId, batchSize: 10, leaseDuration: TimeSpan.FromHours(1),
            claimedBy: "worker-1", cancellationToken: Ct);
        Assert.Single(first);

        // Second worker must get nothing while the lease is still valid.
        var second = await store.ClaimRetryRequestedAsync(
            ProcessorId, batchSize: 10, leaseDuration: TimeSpan.FromHours(1),
            claimedBy: "worker-2", cancellationToken: Ct);
        Assert.Empty(second);
    }

    /// <summary>
    /// An event dead-lettered twice before an operator retry must be claimed, and so
    /// dispatched, once.
    /// </summary>
    [Fact]
    public async Task ClaimRetryRequestedAsync_EventStoredTwice_ClaimsItOnce()
    {
        var store = await CreateClaimableStore();
        var entry = NewEntry(ProcessorId);
        await store.StoreAsync(entry, Ct);
        await store.StoreAsync(entry with { Id = Guid.NewGuid(), FailedAt = DateTimeOffset.UtcNow }, Ct);
        await store.MarkForRetryAsync(ProcessorId, Ct);

        var claims = await store.ClaimRetryRequestedAsync(
            ProcessorId, batchSize: 10, leaseDuration: TimeSpan.FromMinutes(5),
            claimedBy: "worker", cancellationToken: Ct);

        Assert.Single(claims);
    }

    /// <summary>
    /// A retry that fails again re-dead-letters the event it was retrying. That write lands
    /// on the claimed entry and must leave the claim in place, so the worker still owns the
    /// row: no other worker can claim it, and <c>AbandonRetryAsync</c> with the worker's
    /// token succeeds and leaves the refreshed failure behind, no longer scheduled for retry.
    /// A store that dropped the claim would make every failed retry look like a lost claim;
    /// one that inserted a new row would leave a duplicate.
    /// </summary>
    [Fact]
    public async Task StoreAsync_SameEventWhileClaimed_KeepsClaimAndRecordsNewFailure()
    {
        var store = await CreateClaimableStore();
        var entry = NewEntry(ProcessorId);
        await store.StoreAsync(entry, Ct);
        await store.MarkForRetryAsync(ProcessorId, Ct);
        var claim = Assert.Single(await store.ClaimRetryRequestedAsync(
            ProcessorId, batchSize: 10, leaseDuration: TimeSpan.FromHours(1),
            claimedBy: "worker-1", cancellationToken: Ct));

        await store.StoreAsync(entry with
        {
            Id = Guid.NewGuid(),
            ErrorMessage = "Retry failed",
            FailedAt = DateTimeOffset.UtcNow,
        }, Ct);

        Assert.Empty(await store.ClaimRetryRequestedAsync(
            ProcessorId, batchSize: 10, leaseDuration: TimeSpan.FromHours(1),
            claimedBy: "worker-2", cancellationToken: Ct));
        Assert.True(await store.AbandonRetryAsync(claim, Ct));

        var stored = Assert.Single(await store.GetAsync(ProcessorId, null, 100, Ct));
        Assert.Equal(entry.Id, stored.Id);
        Assert.Equal("Retry failed", stored.ErrorMessage);
        Assert.False(stored.RetryRequested);
    }

    // ── ClaimDueAsync (automatic redelivery) ──────────────────────────────────

    /// <summary>
    /// <c>ClaimDueAsync</c> claims rows whose <c>NextRetryAt</c> is at or before the supplied
    /// <c>now</c> (inclusive boundary) and ignores later and unscheduled (NULL) rows.
    /// </summary>
    [Fact]
    public async Task ClaimDueAsync_ClaimsOnlyRowsDueAtNow()
    {
        var store = await CreateClaimableStore();
        var now = new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var due = NewEntry(ProcessorId) with { NextRetryAt = now };
        await store.StoreAsync(due, Ct);
        await store.StoreAsync(NewEntry(ProcessorId) with { NextRetryAt = now.AddSeconds(1) }, Ct);
        await store.StoreAsync(NewEntry(ProcessorId), Ct);

        var claims = await store.ClaimDueAsync(
            ProcessorId, batchSize: 10, leaseDuration: TimeSpan.FromHours(1),
            claimedBy: "worker-1", now: now, cancellationToken: Ct);

        Assert.Equal(due.EventId, Assert.Single(claims).Entry.EventId);
    }

    /// <summary>A manual retry still claims an exhausted row (NULL <c>NextRetryAt</c>).</summary>
    [Fact]
    public async Task ClaimDueAsync_ManualRetryClaimsExhaustedRow()
    {
        var store = await CreateClaimableStore();
        await store.StoreAsync(NewEntry(ProcessorId), Ct);
        await store.MarkForRetryAsync(ProcessorId, Ct);

        var claims = await store.ClaimDueAsync(
            ProcessorId, batchSize: 10, leaseDuration: TimeSpan.FromHours(1),
            claimedBy: "worker-1", now: DateTimeOffset.UtcNow, cancellationToken: Ct);

        Assert.Single(claims);
    }

    /// <summary>A repeat failure of the same event overwrites the schedule on the same row.</summary>
    [Fact]
    public async Task StoreAsync_SameEvent_OverwritesScheduleOnSameRow()
    {
        var store = await CreateClaimableStore();
        var first = DateTimeOffset.UtcNow.AddMinutes(1);
        var second = first.AddMinutes(4);
        var entry = NewEntry(ProcessorId) with { NextRetryAt = first, RedeliveryCount = 0 };
        await store.StoreAsync(entry, Ct);

        await store.StoreAsync(entry with
        {
            Id = Guid.NewGuid(),
            NextRetryAt = second,
            RedeliveryCount = 1,
        }, Ct);

        var stored = Assert.Single(await store.GetAsync(ProcessorId, null, 100, Ct));
        Assert.Equal(entry.Id, stored.Id);
        Assert.Equal(1, stored.RedeliveryCount);
        Assert.Equal(second, stored.NextRetryAt!.Value, TimeSpan.FromMilliseconds(1));

        await store.StoreAsync(entry with { Id = Guid.NewGuid(), NextRetryAt = null, RedeliveryCount = 2 }, Ct);
        stored = Assert.Single(await store.GetAsync(ProcessorId, null, 100, Ct));
        Assert.Null(stored.NextRetryAt);
        Assert.Equal(2, stored.RedeliveryCount);
    }

    // ── CompleteRetryAsync ────────────────────────────────────────────────────

    /// <summary>
    /// <c>CompleteRetryAsync</c> with a valid claim must return <see langword="true"/>
    /// and remove the entry from the store.
    /// </summary>
    [Fact]
    public async Task CompleteRetryAsync_WithValidClaim_RemovesEntry()
    {
        var store = await CreateClaimableStore();
        await store.StoreAsync(NewEntry(ProcessorId), Ct);
        await store.MarkForRetryAsync(ProcessorId, Ct);
        var claims = await store.ClaimRetryRequestedAsync(
            ProcessorId, batchSize: 10, leaseDuration: TimeSpan.FromMinutes(5),
            claimedBy: "worker", cancellationToken: Ct);
        var claim = Assert.Single(claims);

        var result = await store.CompleteRetryAsync(claim, Ct);

        Assert.True(result);
        Assert.Equal(0, await store.CountAsync(ProcessorId, Ct));
    }

    /// <summary>
    /// <c>CompleteRetryAsync</c> with a stale or fabricated token must return
    /// <see langword="false"/> and leave the entry intact.
    /// </summary>
    [Fact]
    public async Task CompleteRetryAsync_WithInvalidToken_ReturnsFalse()
    {
        var store = await CreateClaimableStore();
        var entry = NewEntry(ProcessorId);
        await store.StoreAsync(entry, Ct);
        await store.MarkForRetryAsync(ProcessorId, Ct);
        var claims = await store.ClaimRetryRequestedAsync(
            ProcessorId, batchSize: 10, leaseDuration: TimeSpan.FromMinutes(5),
            claimedBy: "worker", cancellationToken: Ct);
        var realClaim = Assert.Single(claims);

        // Construct a claim with a wrong token.
        var fabricated = new DeadLetterClaim(realClaim.Entry, Guid.NewGuid(), realClaim.ExpiresAt);
        var result = await store.CompleteRetryAsync(fabricated, Ct);

        Assert.False(result);
        Assert.Equal(1, await store.CountAsync(ProcessorId, Ct));
    }

    /// <summary>
    /// <c>CompleteRetryAsync</c> must return <see langword="false"/> when the entry
    /// has already been removed — for example, when a previous call already completed
    /// the retry. The interface contract is "returns true when the claimed row was
    /// removed"; if there is no row, the outcome is false.
    /// </summary>
    [Fact]
    public async Task CompleteRetryAsync_WhenEntryAlreadyGone_ReturnsFalse()
    {
        var store = await CreateClaimableStore();
        await store.StoreAsync(NewEntry(ProcessorId), Ct);
        await store.MarkForRetryAsync(ProcessorId, Ct);
        var claims = await store.ClaimRetryRequestedAsync(
            ProcessorId, batchSize: 10, leaseDuration: TimeSpan.FromMinutes(5),
            claimedBy: "worker", cancellationToken: Ct);
        var claim = Assert.Single(claims);

        // First call removes the entry.
        Assert.True(await store.CompleteRetryAsync(claim, Ct));

        // Second call: entry is gone — must return false, not throw.
        var result = await store.CompleteRetryAsync(claim, Ct);

        Assert.False(result);
    }

    // ── AbandonRetryAsync ─────────────────────────────────────────────────────

    /// <summary>
    /// <c>AbandonRetryAsync</c> with a valid claim must return <see langword="true"/>
    /// and leave the entry in the store (the entry is not deleted, just unclaimed).
    /// </summary>
    [Fact]
    public async Task AbandonRetryAsync_WithValidClaim_ReturnsTrueAndKeepsEntry()
    {
        var store = await CreateClaimableStore();
        await store.StoreAsync(NewEntry(ProcessorId), Ct);
        await store.MarkForRetryAsync(ProcessorId, Ct);
        var claims = await store.ClaimRetryRequestedAsync(
            ProcessorId, batchSize: 10, leaseDuration: TimeSpan.FromMinutes(5),
            claimedBy: "worker", cancellationToken: Ct);
        var claim = Assert.Single(claims);

        var result = await store.AbandonRetryAsync(claim, Ct);

        Assert.True(result);
        // The entry must still be in the store.
        Assert.Equal(1, await store.CountAsync(ProcessorId, Ct));
    }

    /// <summary>
    /// Abandoning a claim made on a due <c>NextRetryAt</c> must unschedule the entry, or the next
    /// poll claims it again and the abandon achieved nothing. A schedule written while the claim
    /// was held (the retry failed and was re-recorded) is a new decision and must survive.
    /// </summary>
    [Fact]
    public async Task AbandonRetryAsync_UnschedulesADueEntry_ButKeepsANewSchedule()
    {
        var store = await CreateClaimableStore();
        var now = new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var entry = NewEntry(ProcessorId) with { NextRetryAt = now };
        await store.StoreAsync(entry, Ct);

        var claim = Assert.Single(await store.ClaimDueAsync(
            ProcessorId, 10, TimeSpan.FromMinutes(5), "worker", now, Ct));
        Assert.True(await store.AbandonRetryAsync(claim, Ct));
        Assert.Empty(await store.ClaimDueAsync(
            ProcessorId, 10, TimeSpan.FromMinutes(5), "worker", now.AddHours(1), Ct));

        // Rescheduled while claimed: the new schedule outlives the abandon.
        await store.StoreAsync(entry with { Id = Guid.NewGuid(), NextRetryAt = now.AddMinutes(1) }, Ct);
        claim = Assert.Single(await store.ClaimDueAsync(
            ProcessorId, 10, TimeSpan.FromMinutes(5), "worker", now.AddMinutes(1), Ct));
        await store.StoreAsync(entry with { Id = Guid.NewGuid(), NextRetryAt = now.AddMinutes(2) }, Ct);
        Assert.True(await store.AbandonRetryAsync(claim, Ct));
        Assert.Single(await store.ClaimDueAsync(
            ProcessorId, 10, TimeSpan.FromMinutes(5), "worker", now.AddMinutes(2), Ct));
    }

    /// <summary>
    /// After <c>AbandonRetryAsync</c>, the entry is unclaimed but is no longer marked for
    /// retry. A subsequent <c>MarkForRetryAsync</c> must be able to re-mark it, after which
    /// a new claim must succeed.
    /// </summary>
    [Fact]
    public async Task AbandonRetryAsync_AfterReMarkForRetry_EntryIsReclaimable()
    {
        var store = await CreateClaimableStore();
        await store.StoreAsync(NewEntry(ProcessorId), Ct);
        await store.MarkForRetryAsync(ProcessorId, Ct);
        var first = await store.ClaimRetryRequestedAsync(
            ProcessorId, batchSize: 10, leaseDuration: TimeSpan.FromMinutes(5),
            claimedBy: "worker-1", cancellationToken: Ct);
        await store.AbandonRetryAsync(Assert.Single(first), Ct);

        // Re-mark and re-claim.
        await store.MarkForRetryAsync(ProcessorId, Ct);
        var second = await store.ClaimRetryRequestedAsync(
            ProcessorId, batchSize: 10, leaseDuration: TimeSpan.FromMinutes(5),
            claimedBy: "worker-2", cancellationToken: Ct);

        Assert.Single(second);
    }

    /// <summary>
    /// <c>AbandonRetryAsync</c> with a stale or fabricated token must return
    /// <see langword="false"/>.
    /// </summary>
    [Fact]
    public async Task AbandonRetryAsync_WithInvalidToken_ReturnsFalse()
    {
        var store = await CreateClaimableStore();
        await store.StoreAsync(NewEntry(ProcessorId), Ct);
        await store.MarkForRetryAsync(ProcessorId, Ct);
        var claims = await store.ClaimRetryRequestedAsync(
            ProcessorId, batchSize: 10, leaseDuration: TimeSpan.FromMinutes(5),
            claimedBy: "worker", cancellationToken: Ct);
        var realClaim = Assert.Single(claims);

        var fabricated = new DeadLetterClaim(realClaim.Entry, Guid.NewGuid(), realClaim.ExpiresAt);
        var result = await store.AbandonRetryAsync(fabricated, Ct);

        Assert.False(result);
    }

    /// <summary>
    /// <c>AbandonRetryAsync</c> must return <see langword="false"/> when the entry
    /// has already been removed — for example, after a concurrent
    /// <c>CompleteRetryAsync</c> deleted the row. The interface contract is
    /// "returns true when the active claim was abandoned"; if there is no row to
    /// update, the outcome is false.
    /// </summary>
    [Fact]
    public async Task AbandonRetryAsync_WhenEntryAlreadyGone_ReturnsFalse()
    {
        var store = await CreateClaimableStore();
        await store.StoreAsync(NewEntry(ProcessorId), Ct);
        await store.MarkForRetryAsync(ProcessorId, Ct);
        var claims = await store.ClaimRetryRequestedAsync(
            ProcessorId, batchSize: 10, leaseDuration: TimeSpan.FromMinutes(5),
            claimedBy: "worker", cancellationToken: Ct);
        var claim = Assert.Single(claims);

        // Remove the entry via a successful completion.
        Assert.True(await store.CompleteRetryAsync(claim, Ct));

        // Trying to abandon a claim for a row that no longer exists must return false.
        var result = await store.AbandonRetryAsync(claim, Ct);

        Assert.False(result);
    }

    // ── Per-letter retry and dismissal ──────────────────────────────────────

    /// <summary>A letter marked for retry on its own is the only one claimed.</summary>
    [Fact]
    public async Task MarkLetterForRetryAsync_ThenClaim_ClaimsOnlyThatLetter()
    {
        var store = await CreateClaimableStore();
        var target = NewEntry(ProcessorId);
        await store.StoreAsync(target, Ct);
        await store.StoreAsync(NewEntry(ProcessorId), Ct);

        await store.MarkLetterForRetryAsync(ProcessorId, target.EventId, Ct);

        var claims = await store.ClaimRetryRequestedAsync(
            ProcessorId, batchSize: 10, leaseDuration: TimeSpan.FromMinutes(5),
            claimedBy: "worker", cancellationToken: Ct);
        Assert.Equal(target.EventId, Assert.Single(claims).Entry.EventId);
    }

    /// <summary>
    /// A dismissed letter is not claimed, not even when a repeat failure scheduled it again and
    /// the processor was marked for retry.
    /// </summary>
    [Fact]
    public async Task DismissedLetter_IsNeverClaimed()
    {
        var store = await CreateClaimableStore();
        var now = new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var entry = NewEntry(ProcessorId) with { NextRetryAt = now };
        await store.StoreAsync(entry, Ct);
        await store.DismissLetterAsync(ProcessorId, entry.EventId, Ct);
        await store.StoreAsync(entry with { Id = Guid.NewGuid(), NextRetryAt = now }, Ct);
        await store.MarkForRetryAsync(ProcessorId, Ct);

        Assert.Empty(await store.ClaimDueAsync(
            ProcessorId, batchSize: 10, leaseDuration: TimeSpan.FromMinutes(5),
            claimedBy: "worker", now: now, cancellationToken: Ct));
        Assert.Empty(await store.ClaimRetryRequestedAsync(
            ProcessorId, batchSize: 10, leaseDuration: TimeSpan.FromMinutes(5),
            claimedBy: "worker", cancellationToken: Ct));
    }

    /// <summary>A dismissed letter marked for retry on its own is claimable again.</summary>
    [Fact]
    public async Task DismissedLetter_MarkedForRetryOnItsOwn_IsClaimed()
    {
        var store = await CreateClaimableStore();
        var entry = NewEntry(ProcessorId);
        await store.StoreAsync(entry, Ct);
        await store.DismissLetterAsync(ProcessorId, entry.EventId, Ct);

        await store.MarkLetterForRetryAsync(ProcessorId, entry.EventId, Ct);

        var claims = await store.ClaimRetryRequestedAsync(
            ProcessorId, batchSize: 10, leaseDuration: TimeSpan.FromMinutes(5),
            claimedBy: "worker", cancellationToken: Ct);
        Assert.Equal(entry.EventId, Assert.Single(claims).Entry.EventId);
    }

    /// <summary>A letter whose retry completed is gone: marking it again does not bring it back.</summary>
    [Fact]
    public async Task MarkLetterForRetryAsync_AfterItsRetryCompleted_ReturnsFalse()
    {
        var store = await CreateClaimableStore();
        var entry = NewEntry(ProcessorId);
        await store.StoreAsync(entry, Ct);
        await store.MarkLetterForRetryAsync(ProcessorId, entry.EventId, Ct);
        var claim = Assert.Single(await store.ClaimRetryRequestedAsync(
            ProcessorId, batchSize: 10, leaseDuration: TimeSpan.FromMinutes(5),
            claimedBy: "worker", cancellationToken: Ct));
        Assert.True(await store.CompleteRetryAsync(claim, Ct));

        Assert.False(await store.MarkLetterForRetryAsync(ProcessorId, entry.EventId, Ct));
        Assert.False(await store.DismissLetterAsync(ProcessorId, entry.EventId, Ct));
        Assert.Equal(0, await store.CountAsync(ProcessorId, Ct));
    }

    /// <summary>
    /// Dismissing a letter whose retry is already claimed keeps the claim: the in-flight dispatch
    /// still owns the row. Its success removes the letter, because the event was handled.
    /// </summary>
    [Fact]
    public async Task DismissLetterAsync_WhileClaimed_KeepsTheClaim()
    {
        var store = await CreateClaimableStore();
        var entry = NewEntry(ProcessorId);
        await store.StoreAsync(entry, Ct);
        await store.MarkLetterForRetryAsync(ProcessorId, entry.EventId, Ct);
        var claim = Assert.Single(await store.ClaimRetryRequestedAsync(
            ProcessorId, batchSize: 10, leaseDuration: TimeSpan.FromMinutes(5),
            claimedBy: "worker", cancellationToken: Ct));

        Assert.True(await store.DismissLetterAsync(ProcessorId, entry.EventId, Ct));

        Assert.True(await store.CompleteRetryAsync(claim, Ct));
        Assert.Equal(0, await store.CountAsync(ProcessorId, Ct));
    }

    /// <summary>A dismissed letter whose claimed retry fails again stays dismissed.</summary>
    [Fact]
    public async Task DismissLetterAsync_WhileClaimed_ThenRetryFails_StaysDismissed()
    {
        var store = await CreateClaimableStore();
        var entry = NewEntry(ProcessorId);
        await store.StoreAsync(entry, Ct);
        await store.MarkLetterForRetryAsync(ProcessorId, entry.EventId, Ct);
        var claim = Assert.Single(await store.ClaimRetryRequestedAsync(
            ProcessorId, batchSize: 10, leaseDuration: TimeSpan.FromMinutes(5),
            claimedBy: "worker", cancellationToken: Ct));
        await store.DismissLetterAsync(ProcessorId, entry.EventId, Ct);

        Assert.True(await store.AbandonRetryAsync(claim, Ct));

        Assert.NotNull(Assert.Single(await store.GetAsync(ProcessorId, cancellationToken: Ct)).DismissedAt);
    }

    /// <summary>
    /// A letter marked for retry on its own while its retry is claimed keeps that request when the
    /// retry fails: the failure is re-recorded, the claim abandoned, and the letter is claimable
    /// again. Abandoning clears only the request the claim was made on.
    /// </summary>
    [Fact]
    public Task MarkLetterForRetryAsync_WhileClaimed_ThenRetryFails_IsClaimableAgain() =>
        MarkWhileClaimed_ThenRetryFails_IsClaimableAgain(
            (store, entry) => store.MarkLetterForRetryAsync(ProcessorId, entry.EventId, Ct));

    /// <summary>
    /// As <see cref="MarkLetterForRetryAsync_WhileClaimed_ThenRetryFails_IsClaimableAgain"/>, for
    /// the processor-wide <c>MarkForRetryAsync</c>.
    /// </summary>
    [Fact]
    public Task MarkForRetryAsync_WhileClaimed_ThenRetryFails_IsClaimableAgain() =>
        MarkWhileClaimed_ThenRetryFails_IsClaimableAgain(
            (store, _) => store.MarkForRetryAsync(ProcessorId, Ct));

    private async Task MarkWhileClaimed_ThenRetryFails_IsClaimableAgain(
        Func<IClaimableDeadLetterStore, DeadLetterEntry, Task> mark)
    {
        var store = await CreateClaimableStore();
        var entry = NewEntry(ProcessorId);
        await store.StoreAsync(entry, Ct);
        await store.MarkLetterForRetryAsync(ProcessorId, entry.EventId, Ct);
        var claim = Assert.Single(await store.ClaimRetryRequestedAsync(
            ProcessorId, batchSize: 10, leaseDuration: TimeSpan.FromMinutes(5),
            claimedBy: "worker-1", cancellationToken: Ct));

        await mark(store, entry);
        // The retry fails: the loop re-records the failure, then abandons its claim.
        await store.StoreAsync(entry with { Id = Guid.NewGuid(), ErrorMessage = "Retry failed" }, Ct);
        Assert.True(await store.AbandonRetryAsync(claim, Ct));

        Assert.True(Assert.Single(await store.GetAsync(ProcessorId, cancellationToken: Ct)).RetryRequested);
        Assert.Single(await store.ClaimRetryRequestedAsync(
            ProcessorId, batchSize: 10, leaseDuration: TimeSpan.FromMinutes(5),
            claimedBy: "worker-2", cancellationToken: Ct));
    }
}
