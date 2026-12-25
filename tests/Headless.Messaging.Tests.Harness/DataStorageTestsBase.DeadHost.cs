// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Persistence;
using Tests.Guarantees;

namespace Tests;

/// <summary>
/// What a host leaves in the store when it dies between two writes, and what the next host makes of it. Each case
/// stops at the product's own first write and lets nothing of the dead host run again.
/// </summary>
public abstract partial class DataStorageTestsBase
{
    /// <summary>
    /// Moves the due time of the published rows back by <paramref name="elapsed"/> (whole milliseconds), from the
    /// stored value, which leaves the rows as they would be once that much time had passed on the store's clock. Stores
    /// whose due decisions follow an application clock the test controls never call it.
    /// </summary>
    protected virtual Task BackdateDueTimeAsync(
        IReadOnlyCollection<Guid> storageIds,
        TimeSpan elapsed,
        CancellationToken cancellationToken
    )
    {
        throw new NotSupportedException("The store decides due time on a clock the test cannot control.");
    }

    [Guarantee("MSG-RETRY-12")]
    [Fact]
    public virtual async Task should_hand_a_delayed_message_to_another_host_once_when_its_claimer_died()
    {
        // given: host A claims a message due in ten seconds and dies, so the row stays Queued under A's lease, which
        // ends forty seconds from now: the due time plus the dispatch timeout
        Assert.SkipUnless(
            TrySetDispatchTimeout(TimeSpan.FromSeconds(30)),
            "Storage does not expose a mutable dispatch timeout"
        );

        var storageOfA = GetStorage();
        NodeMembership.SetIdentity("delayed-claimer-died");
        var stored = await _StoreDelayedMessageAsync(storageOfA, "delayed-claimer-died", _Now().AddSeconds(10));
        var heldByA = (await _ClaimDelayedAsync(storageOfA)).Should().ContainSingle().Subject;
        heldByA.StorageId.Should().Be(stored.StorageId);
        (await _PublishedStatusAsync(storageOfA, stored.StorageId)).Should().Be(StatusName.Queued);

        // The in-memory store lives in its host, so there the second host shares the store object.
        var storageOfB = SupportsControllableClock ? storageOfA : CreateSchedulingTestStorage(TimeProvider).Storage;
        NodeMembership.SetIdentity("delayed-claimer-recovers");

        // when, then: host B leaves the row alone while A's lease is live, and also once the lease ended, because A may
        // only be late until the row is a minute past due. The checks land 25 s and 5 s from the nearest deadline.
        (await _ClaimDelayedAsync(storageOfB)).Should().BeEmpty("the claimer's lease is live");
        await _ElapseForDelayedRowAsync(TimeSpan.FromSeconds(45), stored.StorageId);
        (await _ClaimDelayedAsync(storageOfB)).Should().BeEmpty("the row is not a minute past due yet");

        // when: the row is more than a minute past due
        await _ElapseForDelayedRowAsync(TimeSpan.FromSeconds(30), stored.StorageId);
        var recovered = await _ClaimDelayedAsync(storageOfB);

        // then: host B gets it once, under a lease of its own
        var heldByB = recovered.Should().ContainSingle("the next host takes over a dead claimer's message").Subject;
        heldByB.StorageId.Should().Be(stored.StorageId);
        heldByB.Origin.Id.Should().Be(stored.Origin.Id);
        heldByB.Lease.Generation.Should().BeGreaterThan(heldByA.Lease.Generation);
        (await _ClaimDelayedAsync(storageOfB)).Should().BeEmpty("the takeover leases the row again");

        // then: a send on the dead host's claim could not even start, and host B's reserves its attempt and settles
        heldByA.InlineAttempts++;
        (await _ReserveAttemptAsync(storageOfA, published: true, heldByA, originalInlineAttempts: 0))
            .Should()
            .BeFalse("the takeover replaced the dead host's lease");
        heldByB.InlineAttempts++;
        (await _ReserveAttemptAsync(storageOfB, published: true, heldByB, originalInlineAttempts: 0)).Should().BeTrue();
        (await _WriteSucceededAsync(storageOfB, published: true, heldByB)).Should().BeTrue();
        await _ElapseForDelayedRowAsync(TimeSpan.FromMinutes(2), stored.StorageId);
        (await _ClaimDelayedAsync(storageOfB)).Should().BeEmpty("a sent message is never handed out again");
        (await _PublishedStatusAsync(storageOfB, stored.StorageId)).Should().Be(StatusName.Succeeded);
    }

    private static async Task<IReadOnlyList<MediumMessage>> _ClaimDelayedAsync(IDataStorage storage)
    {
        var claimer = storage.Should().BeAssignableTo<IDelayedMessageClaimStorage>().Subject;

        return [.. await claimer.ClaimDelayedMessagesAsync(AbortToken)];
    }

    private static async Task<StatusName?> _PublishedStatusAsync(IDataStorage storage, Guid storageId) =>
        (await storage.GetMonitoringApi().GetPublishedMessageAsync(storageId, AbortToken))?.StatusName;

    /// <summary>
    /// Lets <paramref name="elapsed"/> pass for a scheduled row: its due time and its lease move back together on a
    /// store that decides them on its own clock, and the clock itself moves on one that follows the test's.
    /// </summary>
    private async Task _ElapseForDelayedRowAsync(TimeSpan elapsed, Guid storageId)
    {
        if (await _ElapseForRowsAsync(published: true, elapsed, storageId) is var moved && moved > TimeSpan.Zero)
        {
            await BackdateDueTimeAsync([storageId], moved, AbortToken);
        }
    }
}
