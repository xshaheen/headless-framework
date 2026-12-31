// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using Headless.Fencing;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Sql;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Tests.Guarantees;

namespace Tests;

/// <summary>Shared inbox admission and lease fence checks for every storage provider.</summary>
public abstract class InboxStorageConformanceTests : TestBase
{
    protected abstract void ConfigureStorage(MessagingSetupBuilder setup);

    /// <summary>Reads the clock the store stamps its rows with.</summary>
    protected abstract Task<DateTimeOffset> GetStoreUtcNowAsync(IServiceProvider provider);

    /// <summary>
    /// Makes a received row look stored <paramref name="storedFor"/> ago and due for <paramref name="dueFor"/>, on the
    /// store's clock, so a test about long waits waits no real time.
    /// </summary>
    protected abstract Task AgeReceivedRowAsync(
        IServiceProvider provider,
        Guid storageId,
        TimeSpan storedFor,
        TimeSpan dueFor
    );

    /// <summary>
    /// Makes the store itself refuse any received row that carries <paramref name="messageId"/>, or returns
    /// <see langword="false"/> for a store that has no constraints.
    /// </summary>
    protected virtual Task<bool> RefuseReceivedRowsOfAsync(IServiceProvider provider, string messageId) =>
        Task.FromResult(false);

    /// <summary>
    /// Runs <paramref name="call"/> and counts the command batches it sent, or returns <see langword="null"/> for a
    /// store that sends none.
    /// </summary>
    protected virtual async Task<int?> CountCommandBatchesAsync(Func<Task> call)
    {
        await call();

        return null;
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_defer_orphan_and_release_ownership_without_consuming_failure_retries(MessageLane lane)
    {
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        var (envelope, winner) = await _AdmitAndLeaseAsync(storage, lane);
        var retries = winner.Retries;
        var before = await GetStoreUtcNowAsync(provider);

        (await storage.DeferReceivedInboxOrphanAsync(winner, AbortToken)).Should().BeTrue();

        var persisted = (await _AdmitAsync(storage, envelope)).Message;
        persisted.IsInboxOrphaned.Should().BeTrue();
        persisted.Lease.State.Should().NotBe(RowLeaseState.Active);
        persisted.NextRetryAt.Should().BeAfter(before);
        persisted.Retries.Should().Be(retries);
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_require_every_fence_component_for_orphan_deferral_and_confirmation(MessageLane lane)
    {
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        var (envelope, message) = await _AdmitAndLeaseAsync(storage, lane);
        var fence = message.InboxAttemptFence!;
        foreach (var invalidFence in _InvalidFences(fence).Values)
        {
            message.InboxAttemptFence = invalidFence;
            (await storage.DeferReceivedInboxOrphanAsync(message, AbortToken)).Should().BeFalse();
            (await storage.ConfirmReceivedInboxRoutableAsync(message, AbortToken)).Should().BeFalse();
            var unchanged = (await _AdmitAsync(storage, envelope)).Message;
            unchanged.IsInboxOrphaned.Should().BeFalse();
            unchanged.InboxAttemptFence.Should().Be(fence);
            unchanged.NextRetryAt.Should().Be(message.NextRetryAt);
        }

        message.InboxAttemptFence = fence;
        (await storage.ConfirmReceivedInboxRoutableAsync(message, AbortToken))
            .Should()
            .BeTrue("already-routable is accepted under the exact fence");
        (await storage.DeferReceivedInboxOrphanAsync(message, AbortToken)).Should().BeTrue();
        (await storage.ConfirmReceivedInboxRoutableAsync(message, AbortToken))
            .Should()
            .BeFalse("deferral released this attempt");

        var deferred = (await _AdmitAsync(storage, envelope)).Message;
        await _LeaseAndReserveAsync(storage, deferred);
        var nextFence = deferred.InboxAttemptFence!;
        nextFence.AttemptId.Should().NotBe(fence.AttemptId);
        deferred.InboxGeneration.Should().Be(message.InboxGeneration);
        (await storage.DeferReceivedInboxOrphanAsync(deferred, AbortToken))
            .Should()
            .BeTrue("a previously classified orphan must release every new probe");
        var repeated = (await _AdmitAsync(storage, envelope)).Message;
        repeated.Lease.State.Should().NotBe(RowLeaseState.Active);
        repeated.NextRetryAt.Should().BeOnOrAfter(message.NextRetryAt!.Value);
        await _LeaseAndReserveAsync(storage, repeated);
        (await storage.ConfirmReceivedInboxRoutableAsync(repeated, AbortToken)).Should().BeTrue();
        var recovered = (await _AdmitAsync(storage, envelope)).Message;
        recovered.IsInboxOrphaned.Should().BeFalse();
        recovered.InboxGeneration.Should().Be(message.InboxGeneration);
        recovered.InboxAttemptFence!.AttemptId.Should().NotBe(nextFence.AttemptId);
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_keep_orphan_probe_capacity_separate_from_ordinary_retries(MessageLane lane)
    {
        await using var provider = _CreateProvider(options =>
        {
            options.RetryBatchSize = 1;
            options.OrphanProbeBatchSize = 2;
        });
        var storage = await _InitStorageAsync(provider);
        List<Guid> orphanIds = [];
        Guid ordinaryId = default;
        for (var i = 0; i < 5; i++)
        {
            var id = await _SeedDueInboxRowAsync(storage, lane, "orders.consumer", orphaned: i < 4);
            if (i < 4)
            {
                orphanIds.Add(id);
            }
            else
            {
                ordinaryId = id;
            }
        }

        var ordinary = (await storage.GetReceivedMessagesOfNeedRetryAsync(lane, null, AbortToken)).ToList();
        ordinary.Should().ContainSingle().Which.StorageId.Should().Be(ordinaryId);
        var probes = (await storage.GetReceivedInboxOrphansOfNeedRetryAsync(lane, null, AbortToken)).ToList();
        probes.Should().HaveCount(2);
        probes.Should().OnlyContain(message => orphanIds.Contains(message.StorageId) && message.IsInboxOrphaned);
        var oppositeLane = lane is MessageLane.Bus ? MessageLane.Queue : MessageLane.Bus;
        (await storage.GetReceivedInboxOrphansOfNeedRetryAsync(oppositeLane, null, AbortToken)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_claim_received_retries_and_orphans_only_for_the_filtered_consumer_identities(
        MessageLane lane
    )
    {
        // given - due inbox retries, due inbox orphans, and due non-inbox retries for two consumers that two
        // ConsumeOnly hosts split between them
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        const string orders = "orders.consumer";
        const string billing = "billing.consumer";
        var ordersRetry = await _SeedDueInboxRowAsync(storage, lane, orders, orphaned: false);
        var billingRetry = await _SeedDueInboxRowAsync(storage, lane, billing, orphaned: false);
        var ordersOrphan = await _SeedDueInboxRowAsync(storage, lane, orders, orphaned: true);
        var billingOrphan = await _SeedDueInboxRowAsync(storage, lane, billing, orphaned: true);
        var ordersPlain = await _SeedDueNonInboxRowAsync(storage, lane, orders);
        var billingPlain = await _SeedDueNonInboxRowAsync(storage, lane, billing);

        // when - the orders-only host polls first
        var ordersRetries = await storage.GetReceivedMessagesOfNeedRetryAsync(
            lane,
            _Filter(limitsInboxRows: true, orders),
            AbortToken
        );
        var ordersOrphans = await storage.GetReceivedInboxOrphansOfNeedRetryAsync(lane, [orders], AbortToken);

        // then - it leases only its own rows, leaving the billing rows unleased for the billing host
        ordersRetries.Select(x => x.StorageId).Should().BeEquivalentTo([ordersRetry, ordersPlain]);
        ordersOrphans.Select(x => x.StorageId).Should().BeEquivalentTo([ordersOrphan]);
        (await storage.GetReceivedMessagesOfNeedRetryAsync(lane, _Filter(limitsInboxRows: true, billing), AbortToken))
            .Select(x => x.StorageId)
            .Should()
            .BeEquivalentTo([billingRetry, billingPlain]);
        (await storage.GetReceivedInboxOrphansOfNeedRetryAsync(lane, [billing], AbortToken))
            .Select(x => x.StorageId)
            .Should()
            .BeEquivalentTo([billingOrphan]);
    }

    [Fact]
    public async Task should_match_consumer_identities_ordinally_without_trailing_space_padding_or_truncation()
    {
        // given - rows whose consumer identities differ only by a trailing space or hit the 200-char column width
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        const string exact = "orders.consumer";
        const string trailingSpace = "orders.consumer ";
        var maxLength = new string('c', 200);

        var exactRetry = await _SeedDueInboxRowAsync(storage, MessageLane.Bus, exact, orphaned: false);
        var trailingRetry = await _SeedDueInboxRowAsync(storage, MessageLane.Bus, trailingSpace, orphaned: false);
        var maxLengthRetry = await _SeedDueInboxRowAsync(storage, MessageLane.Bus, maxLength, orphaned: false);
        var exactOrphan = await _SeedDueInboxRowAsync(storage, MessageLane.Bus, exact, orphaned: true);
        var trailingOrphan = await _SeedDueInboxRowAsync(storage, MessageLane.Bus, trailingSpace, orphaned: true);
        var maxLengthOrphan = await _SeedDueInboxRowAsync(storage, MessageLane.Bus, maxLength, orphaned: true);

        // when - filtering by exact identity and by an over-long identity sharing the 200-char prefix
        var overlongRetries = await storage.GetReceivedMessagesOfNeedRetryAsync(
            MessageLane.Bus,
            _Filter(limitsInboxRows: true, maxLength + "overflow"),
            AbortToken
        );
        var overlongOrphans = await storage.GetReceivedInboxOrphansOfNeedRetryAsync(
            MessageLane.Bus,
            [maxLength + "overflow"],
            AbortToken
        );
        var exactRetries = await storage.GetReceivedMessagesOfNeedRetryAsync(
            MessageLane.Bus,
            _Filter(limitsInboxRows: true, exact),
            AbortToken
        );
        var exactOrphans = await storage.GetReceivedInboxOrphansOfNeedRetryAsync(MessageLane.Bus, [exact], AbortToken);

        // then - overlong filter matches nothing; exact filter never claims trailing-space rows
        overlongRetries.Should().BeEmpty();
        overlongOrphans.Should().BeEmpty();
        exactRetries.Select(x => x.StorageId).Should().BeEquivalentTo([exactRetry]);
        exactOrphans.Select(x => x.StorageId).Should().BeEquivalentTo([exactOrphan]);
        exactRetries.Select(x => x.StorageId).Should().NotContain(trailingRetry).And.NotContain(maxLengthRetry);
        exactOrphans.Select(x => x.StorageId).Should().NotContain(trailingOrphan).And.NotContain(maxLengthOrphan);
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_claim_no_received_row_for_an_empty_consumer_identity_filter(MessageLane lane)
    {
        // given
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        var retry = await _SeedDueInboxRowAsync(storage, lane, "orders.consumer", orphaned: false);
        var orphan = await _SeedDueInboxRowAsync(storage, lane, "orders.consumer", orphaned: true);

        // when
        var retries = await storage.GetReceivedMessagesOfNeedRetryAsync(
            lane,
            _Filter(limitsInboxRows: true),
            AbortToken
        );
        var orphans = await storage.GetReceivedInboxOrphansOfNeedRetryAsync(lane, [], AbortToken);

        // then - an empty set is a filter that matches nothing, not an unfiltered claim
        retries.Should().BeEmpty();
        orphans.Should().BeEmpty();
        (await storage.GetReceivedMessagesOfNeedRetryAsync(lane, null, AbortToken))
            .Select(x => x.StorageId)
            .Should()
            .BeEquivalentTo([retry]);
        (await storage.GetReceivedInboxOrphansOfNeedRetryAsync(lane, null, AbortToken))
            .Select(x => x.StorageId)
            .Should()
            .BeEquivalentTo([orphan]);
    }

    [Theory]
    [InlineData(MessageLane.Bus, false)]
    [InlineData(MessageLane.Bus, true)]
    [InlineData(MessageLane.Queue, false)]
    [InlineData(MessageLane.Queue, true)]
    [Guarantee("MSG-RETRY-13")]
    public async Task should_leave_a_due_row_without_an_inbox_record_to_a_host_that_runs_its_consumer(
        MessageLane lane,
        bool limitsInboxRows
    )
    {
        // given - a runtime subscription's row, which waited just under the limit, and a registered consumer's row
        await using var provider = _CreateProvider(static options => options.RetryBatchSize = 1);
        var storage = await _InitStorageAsync(provider);
        var runtimeRow = await _SeedDueNonInboxRowAsync(storage, lane, "live.consumer");
        await AgeReceivedRowAsync(provider, runtimeRow, _WaitLimit, _WaitLimit - TimeSpan.FromMinutes(5));
        var inboxRow = await _SeedDueInboxRowAsync(storage, lane, "billing.consumer", orphaned: false);

        // when - a host that runs neither consumer polls first
        var foreign = await storage.GetReceivedMessagesOfNeedRetryAsync(
            lane,
            _Filter(limitsInboxRows, "orders.consumer"),
            AbortToken
        );

        // then - it leaves the runtime row, which does not use up its batch, and claims the inbox row unless it is
        // limited to its own consumers
        foreign.Select(x => x.StorageId).Should().BeEquivalentTo(limitsInboxRows ? [] : new[] { inboxRow });
        (await storage.GetReceivedMessagesOfNeedRetryAsync(lane, _Filter(limitsInboxRows, "live.consumer"), AbortToken))
            .Should()
            .ContainSingle()
            .Which.StorageId.Should()
            .Be(runtimeRow);
    }

    [Theory]
    [InlineData(MessageLane.Bus, false)]
    [InlineData(MessageLane.Bus, true)]
    [InlineData(MessageLane.Queue, false)]
    [InlineData(MessageLane.Queue, true)]
    [Guarantee("MSG-RETRY-13")]
    public async Task should_let_any_host_claim_a_row_without_an_inbox_record_once_it_was_due_past_the_limit(
        MessageLane lane,
        bool limitsInboxRows
    )
    {
        // given - two runtime rows, both stored long ago, of which one has been due for longer than the limit
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        var expired = await _SeedDueNonInboxRowAsync(storage, lane, "live.consumer");
        var waiting = await _SeedDueNonInboxRowAsync(storage, lane, "live.consumer");
        await AgeReceivedRowAsync(provider, expired, 2 * _WaitLimit, _WaitLimit + TimeSpan.FromMinutes(1));
        await AgeReceivedRowAsync(provider, waiting, 2 * _WaitLimit, _WaitLimit - TimeSpan.FromMinutes(5));

        // when
        var claimed = await storage.GetReceivedMessagesOfNeedRetryAsync(lane, _Filter(limitsInboxRows), AbortToken);

        // then
        claimed.Should().ContainSingle().Which.StorageId.Should().Be(expired);
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    [Guarantee("MSG-RETRY-13")]
    public async Task should_put_a_row_back_with_its_due_time_when_its_subscription_detached(MessageLane lane)
    {
        // given - a claimed row stored two limits ago, whose attempt came due a minute ago
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        var id = await _SeedDueNonInboxRowAsync(storage, lane, "live.consumer");
        await AgeReceivedRowAsync(provider, id, 2 * _WaitLimit, TimeSpan.FromMinutes(1));
        var claimed = await _ClaimAsync(storage, lane, "live.consumer");
        var due = claimed.NextRetryAt;
        var retries = claimed.Retries;

        // when
        var waits = await storage.DeferReceivedMissingSubscriptionAsync(claimed, _WaitLimit, delay: null, AbortToken);

        // then - the next host that runs the consumer claims it at once
        waits.Should().BeTrue("the limit counts from the due time, not from when the row was stored");
        claimed.Lease.State.Should().NotBe(RowLeaseState.Active);
        claimed.NextRetryAt.Should().Be(due);
        var again = await _ClaimAsync(storage, lane, "live.consumer");
        again.StorageId.Should().Be(id);
        again.NextRetryAt.Should().Be(due);
        again.Retries.Should().Be(retries, "waiting spends no retry");
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    [Guarantee("MSG-RETRY-13")]
    public async Task should_put_a_row_back_later_when_its_host_still_runs_the_consumer_identity(MessageLane lane)
    {
        // given
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        await _SeedDueNonInboxRowAsync(storage, lane, "live.consumer");
        var claimed = await _ClaimAsync(storage, lane, "live.consumer");
        var retries = claimed.Retries;
        var delay = TimeSpan.FromHours(1);
        var before = await GetStoreUtcNowAsync(provider);

        // when
        var waits = await storage.DeferReceivedMissingSubscriptionAsync(claimed, _WaitLimit, delay, AbortToken);

        // then - the host does not claim it again until the delay passed
        waits.Should().BeTrue();
        claimed.Lease.State.Should().NotBe(RowLeaseState.Active);
        claimed.NextRetryAt.Should().BeOnOrAfter(before + delay);
        (
            await storage.GetReceivedMessagesOfNeedRetryAsync(
                lane,
                _Filter(limitsInboxRows: false, "live.consumer"),
                AbortToken
            )
        )
            .Should()
            .BeEmpty();
        var stored = await storage.GetMonitoringApi().GetReceivedMessageAsync(claimed.StorageId, AbortToken);
        stored!.Retries.Should().Be(retries, "waiting spends no retry");
        stored.NextRetryAt.Should().Be(claimed.NextRetryAt);
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    [Guarantee("MSG-RETRY-13")]
    public async Task should_refuse_to_move_the_due_time_of_a_row_stored_past_the_limit(MessageLane lane)
    {
        // given - each earlier put-back moved the due time, so only the row's age still says how long it waited
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        var id = await _SeedDueNonInboxRowAsync(storage, lane, "live.consumer");
        await AgeReceivedRowAsync(provider, id, _WaitLimit + TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        var claimed = await _ClaimAsync(storage, lane, "live.consumer");
        var due = claimed.NextRetryAt;

        // when
        var waits = await storage.DeferReceivedMissingSubscriptionAsync(
            claimed,
            _WaitLimit,
            TimeSpan.FromSeconds(1),
            AbortToken
        );

        // then - the claim still holds, so its host ends the row
        waits.Should().BeFalse();
        await _AssertStillClaimedAsync(storage, claimed, due);
    }

    [Theory]
    [InlineData(MessageLane.Bus, false)]
    [InlineData(MessageLane.Bus, true)]
    [InlineData(MessageLane.Queue, false)]
    [InlineData(MessageLane.Queue, true)]
    [Guarantee("MSG-RETRY-13")]
    public async Task should_refuse_to_put_back_a_row_that_was_due_past_the_limit(MessageLane lane, bool delayed)
    {
        // given
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        var id = await _SeedDueNonInboxRowAsync(storage, lane, "live.consumer");
        var pastLimit = _WaitLimit + TimeSpan.FromMinutes(1);
        await AgeReceivedRowAsync(provider, id, pastLimit, pastLimit);
        var claimed = await _ClaimAsync(storage, lane, "live.consumer");
        var due = claimed.NextRetryAt;

        // when
        var waits = await storage.DeferReceivedMissingSubscriptionAsync(
            claimed,
            _WaitLimit,
            delayed ? TimeSpan.FromSeconds(1) : null,
            AbortToken
        );

        // then
        waits.Should().BeFalse();
        await _AssertStillClaimedAsync(storage, claimed, due);
    }

    [Theory]
    [InlineData(MessageLane.Bus, false)]
    [InlineData(MessageLane.Bus, true)]
    [InlineData(MessageLane.Queue, false)]
    [InlineData(MessageLane.Queue, true)]
    public async Task should_refuse_to_put_back_a_row_whose_lease_was_lost(MessageLane lane, bool delayed)
    {
        // given - the row was put back, and another host claimed it
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        await _SeedDueNonInboxRowAsync(storage, lane, "live.consumer");
        var stale = await _ClaimAsync(storage, lane, "live.consumer");
        var staleLease = stale.Lease;
        (await storage.DeferReceivedMissingSubscriptionAsync(stale, _WaitLimit, delay: null, AbortToken))
            .Should()
            .BeTrue();
        var owned = await _ClaimAsync(storage, lane, "live.consumer");
        stale.Lease = staleLease;

        // when
        var waits = await storage.DeferReceivedMissingSubscriptionAsync(
            stale,
            _WaitLimit,
            delayed ? TimeSpan.FromSeconds(1) : null,
            AbortToken
        );

        // then
        waits.Should().BeFalse();
        await _AssertStillClaimedAsync(storage, owned, owned.NextRetryAt);
    }

    [Fact]
    public async Task should_reject_a_put_back_whose_arguments_mean_nothing()
    {
        // given
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        await _SeedDueNonInboxRowAsync(storage, MessageLane.Bus, "live.consumer");
        var claimed = await _ClaimAsync(storage, MessageLane.Bus, "live.consumer");

        // when
        var withoutMessage = async () =>
            await storage.DeferReceivedMissingSubscriptionAsync(null!, _WaitLimit, delay: null, AbortToken);
        var withoutLimit = async () =>
            await storage.DeferReceivedMissingSubscriptionAsync(claimed, TimeSpan.Zero, delay: null, AbortToken);
        var negativeDelay = async () =>
            await storage.DeferReceivedMissingSubscriptionAsync(
                claimed,
                _WaitLimit,
                TimeSpan.FromSeconds(-1),
                AbortToken
            );

        // then
        await withoutMessage.Should().ThrowAsync<ArgumentNullException>();
        await withoutLimit.Should().ThrowAsync<ArgumentOutOfRangeException>();
        await negativeDelay.Should().ThrowAsync<ArgumentOutOfRangeException>();
        await _AssertStillClaimedAsync(storage, claimed, claimed.NextRetryAt);
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_refuse_to_put_back_an_inbox_row_as_missing_its_subscription(MessageLane lane)
    {
        // given - the orphan operation owns a row with an inbox record
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        await _SeedDueInboxRowAsync(storage, lane, "orders.consumer", orphaned: false);
        var claimed = await _ClaimAsync(storage, lane, "orders.consumer");

        // when
        var waits = await storage.DeferReceivedMissingSubscriptionAsync(claimed, _WaitLimit, delay: null, AbortToken);

        // then
        waits.Should().BeFalse();
        await _AssertStillClaimedAsync(storage, claimed, claimed.NextRetryAt);
    }

    [Theory]
    [InlineData("release", MessageLane.Bus)]
    [InlineData("batch-release", MessageLane.Bus)]
    [InlineData("defer", MessageLane.Bus)]
    [InlineData("release", MessageLane.Queue)]
    [InlineData("batch-release", MessageLane.Queue)]
    [InlineData("defer", MessageLane.Queue)]
    public async Task should_require_complete_inbox_fence_for_release_and_deferral(string operation, MessageLane lane)
    {
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        var (envelope, winner) = await _AdmitAndLeaseAsync(storage, lane);
        var fence = winner.InboxAttemptFence!;
        fence.Should().NotBeNull();
        var identity = _LeaseIdentity(winner, lane);
        // Longer than the dispatch lease, so a deferred row's due time lands past the lease it replaced.
        var deferDelay = TimeSpan.FromHours(1);
        foreach (var invalidFence in _InvalidFences(fence).Values)
        {
            (
                await _MutateLeaseAsync(
                    storage,
                    operation,
                    identity with
                    {
                        InboxAttemptFence = invalidFence,
                    },
                    deferDelay
                )
            )
                .Should()
                .BeFalse("every field of the inbox fence must match, even when the outer lease matches");
            var unchanged = (await _AdmitAsync(storage, envelope)).Message;
            unchanged.Lease.Should().Be(winner.Lease);
            unchanged.NextRetryAt.Should().Be(winner.NextRetryAt);
            unchanged.InboxAttemptFence.Should().Be(fence);
        }

        (await _MutateLeaseAsync(storage, operation, identity, deferDelay)).Should().BeTrue();
        var released = (await _AdmitAsync(storage, envelope)).Message;
        released.Lease.State.Should().NotBe(RowLeaseState.Active);
        if (string.Equals(operation, "defer", StringComparison.Ordinal))
        {
            released.NextRetryAt.Should().NotBeNull().And.BeAfter(winner.Lease.ExpiresAt!.Value);
        }
        else
        {
            released.NextRetryAt.Should().Be(winner.NextRetryAt);
        }

        (await _MutateLeaseAsync(storage, operation, identity, deferDelay)).Should().BeFalse();
    }

    [Theory]
    [InlineData(MessageLane.Bus, "missing")]
    [InlineData(MessageLane.Bus, "storageId")]
    [InlineData(MessageLane.Bus, "lane")]
    [InlineData(MessageLane.Bus, "generation")]
    [InlineData(MessageLane.Bus, "incarnation")]
    [InlineData(MessageLane.Bus, "attemptId")]
    [InlineData(MessageLane.Bus, "leaseGeneration")]
    [InlineData(MessageLane.Queue, "missing")]
    [InlineData(MessageLane.Queue, "storageId")]
    [InlineData(MessageLane.Queue, "lane")]
    [InlineData(MessageLane.Queue, "generation")]
    [InlineData(MessageLane.Queue, "incarnation")]
    [InlineData(MessageLane.Queue, "attemptId")]
    [InlineData(MessageLane.Queue, "leaseGeneration")]
    public async Task should_require_complete_inbox_fence_before_reserving_attempt(MessageLane lane, string field)
    {
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        var (envelope, message) = await _AdmitAndLeaseAsync(storage, lane);
        var fence = message.InboxAttemptFence!;
        var originalAttempts = message.InlineAttempts++;
        message.InboxAttemptFence = _InvalidFences(fence)[field];
        (await storage.ReserveReceiveAttemptAsync(message, originalAttempts, AbortToken))
            .Should()
            .BeFalse("the incoming fence must match before changing the durable attempt counter");
        var unchanged = (await _AdmitAsync(storage, envelope)).Message;
        unchanged.InlineAttempts.Should().Be(originalAttempts);
        unchanged.InboxAttemptFence.Should().Be(fence);
        unchanged.Lease.Should().Be(message.Lease);
        message.InboxAttemptFence = fence;
        (await storage.ReserveReceiveAttemptAsync(message, originalAttempts, AbortToken)).Should().BeTrue();
        (await _AdmitAsync(storage, envelope)).Message.InlineAttempts.Should().Be(message.InlineAttempts);
    }

    [Theory]
    [InlineData(MessageLane.Bus, false)]
    [InlineData(MessageLane.Queue, false)]
    [InlineData(MessageLane.Bus, true)]
    [InlineData(MessageLane.Queue, true)]
    public async Task should_preserve_attempt_fence_within_lease_and_rotate_on_fresh_lease(
        MessageLane lane,
        bool recoverThroughPickup
    )
    {
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        var (envelope, message) = await _AdmitAndLeaseAsync(storage, lane);
        var originalFence = message.InboxAttemptFence!;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var originalAttempts = message.InlineAttempts++;
            (await storage.ReserveReceiveAttemptAsync(message, originalAttempts, AbortToken)).Should().BeTrue();

            // The reservation renews the lease but keeps the attempt and its lease generation: the fence is unchanged.
            message.InboxAttemptFence.Should().Be(originalFence);
            var persisted = (await _AdmitAsync(storage, envelope)).Message;
            persisted.InlineAttempts.Should().Be(message.InlineAttempts);
            persisted.InboxAttemptFence.Should().Be(message.InboxAttemptFence);
            persisted.Lease.Should().Be(message.Lease);
            (await storage.ReserveReceiveAttemptAsync(message, originalAttempts, AbortToken))
                .Should()
                .BeFalse("a stale counter cannot reserve again, even with the right fence");
        }

        // The identity the attempt holds after its reservations, not the claim-time one, releases or defers the row.
        var heldLease = _LeaseIdentity(message, lane);
        (await _MutateLeaseAsync(storage, recoverThroughPickup ? "defer" : "release", heldLease, TimeSpan.Zero))
            .Should()
            .BeTrue();
        var successor = (await _AdmitAsync(storage, envelope)).Message;
        if (recoverThroughPickup)
        {
            successor = (await storage.GetReceivedMessagesOfNeedRetryAsync(lane, null, AbortToken)).Single(candidate =>
                candidate.StorageId == message.StorageId
            );
        }
        else
        {
            await _LeaseAndReserveAsync(storage, successor);
        }

        var successorFence = successor.InboxAttemptFence!;
        successorFence.AttemptId.Should().NotBe(originalFence.AttemptId);
        var nextAttempt = successor.InlineAttempts++;
        (await storage.ReserveReceiveAttemptAsync(successor, nextAttempt, AbortToken)).Should().BeTrue();
        successor.InboxAttemptFence.Should().Be(successorFence);
    }

    public static TheoryData<string, string?> InvalidIdentities =>
        new()
        {
            { "name", null },
            { "name", "" },
            { "name", " \t" },
            { "name", new string('n', 201) },
            { "consumerIdentity", null },
            { "consumerIdentity", "" },
            { "consumerIdentity", " \t" },
            { "consumerIdentity", new string('c', ConsumerMetadata.ConsumerIdentityMaxLength + 1) },
            { "contractVersion", null },
            { "contractVersion", "" },
            { "contractVersion", " \t" },
            { "contractVersion", new string('v', 101) },
            { "message.Origin.Id", null },
            { "message.Origin.Id", "" },
            { "message.Origin.Id", " \t" },
            { "message.Origin.Id", new string('i', MessageOptions.MessageIdMaxLength + 1) },
            { "message", new string('t', MessageOptions.TenantIdMaxLength + 1) },
        };

    [Theory]
    [MemberData(nameof(InvalidIdentities))]
    public async Task should_reject_invalid_inbox_identity(string parameter, string? value)
    {
        await using var provider = _CreateProvider();
        var storage = provider.GetRequiredService<IDataStorage>();
        var message = _CreateMessage(MessageLane.Bus);
        if (string.Equals(parameter, "message.Origin.Id", StringComparison.Ordinal))
        {
            message.Origin.Headers[Headers.MessageId] = value;
        }

        if (string.Equals(parameter, "message", StringComparison.Ordinal))
        {
            message.Origin.Headers[Headers.TenantId] = value;
        }

        var error = await Record.ExceptionAsync(async () =>
            await storage.AdmitReceivedMessageAsync(
                string.Equals(parameter, "name", StringComparison.Ordinal) ? value! : "orders.created",
                string.Equals(parameter, "consumerIdentity", StringComparison.Ordinal) ? value! : "orders.consumer",
                string.Equals(parameter, "contractVersion", StringComparison.Ordinal) ? value! : "v1",
                message,
                cancellationToken: AbortToken
            )
        );
        error.Should().BeOfType<ArgumentException>().Which.ParamName.Should().Be(parameter);
    }

    [Fact]
    public async Task should_reject_negative_inbox_generation()
    {
        await using var provider = _CreateProvider();
        var error = await Record.ExceptionAsync(async () =>
            await _AdmitAsync(provider.GetRequiredService<IDataStorage>(), _CreateMessage(MessageLane.Bus), -1)
        );
        error.Should().BeOfType<ArgumentOutOfRangeException>().Which.ParamName.Should().Be("generation");
    }

    [Fact]
    public async Task should_reject_unsupported_inbox_lane()
    {
        await using var provider = _CreateProvider();
        var error = await Record.ExceptionAsync(async () =>
            await _AdmitAsync(provider.GetRequiredService<IDataStorage>(), _CreateMessage((MessageLane)99))
        );
        error.Should().BeOfType<InvalidOperationException>();
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_accept_identity_length_boundaries_and_normalize_blank_tenants(MessageLane lane)
    {
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        var message = _CreateMessage(lane);
        message.Origin.Headers[Headers.MessageId] = new string('i', MessageOptions.MessageIdMaxLength);
        var name = new string('n', 200);
        var consumer = new string('c', ConsumerMetadata.ConsumerIdentityMaxLength);
        var version = new string('v', 100);
        ValueTask<InboxAdmissionResult> admit() =>
            storage.AdmitReceivedMessageAsync(
                name,
                consumer,
                version,
                message,
                long.MaxValue,
                cancellationToken: AbortToken
            );
        var first = await admit();
        first.Disposition.Should().Be(InboxAdmissionDisposition.Winner);
        message.Origin.Headers[Headers.TenantId] = " \t";
        var blankTenant = await admit();
        blankTenant.Disposition.Should().Be(InboxAdmissionDisposition.InFlightDuplicate);
        blankTenant.Message.StorageId.Should().Be(first.Message.StorageId);
        message.Origin.Headers[Headers.TenantId] = new string('t', MessageOptions.TenantIdMaxLength);
        var tenant = await admit();
        tenant.Disposition.Should().Be(InboxAdmissionDisposition.Winner);
        tenant.Message.InboxKey!.TenantId.Should().Be(message.Origin.Headers[Headers.TenantId]);
        tenant.Message.StorageId.Should().NotBe(first.Message.StorageId);
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_report_the_winner_generation_as_a_duplicate_reads_it_back(MessageLane lane)
    {
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        var envelope = _CreateMessage(lane);

        var winner = await _AdmitAsync(storage, envelope);
        var duplicate = await _AdmitAsync(storage, envelope);

        winner.Disposition.Should().Be(InboxAdmissionDisposition.Winner);
        duplicate.Disposition.Should().Be(InboxAdmissionDisposition.InFlightDuplicate);
        // The winner's generation comes from its own insert and the duplicate's from a read of the stored row, so
        // every stored field must agree; the envelope is this delivery's for the winner and decoded for the duplicate.
        duplicate
            .Message.Should()
            .BeEquivalentTo(winner.Message, options => options.Excluding(message => message.Origin));
        winner.Message.InboxGeneration.Should().NotBeNull();
        winner.Message.InboxKey.Should().NotBeNull();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(255)]
    public async Task should_admit_a_group_in_one_command_batch_whatever_its_size(int count)
    {
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        var messages = Enumerable.Range(0, count).Select(static _ => _CreateMessage(MessageLane.Bus)).ToArray();
        IReadOnlyList<InboxAdmissionResult> results = [];

        var batches = await CountCommandBatchesAsync(async () => results = await _AdmitManyAsync(storage, messages));

        // A storage without a wire, such as the in-memory one, counts nothing.
        (batches ?? 1).Should().Be(1);
        results.Should().OnlyContain(result => result.Disposition == InboxAdmissionDisposition.Winner);
        results.Select(_MessageId).Should().Equal(messages.Select(static message => message.Origin.Id));
        results.Should().OnlyHaveUniqueItems(result => result.Message.StorageId);
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_report_a_copy_inside_a_group_as_a_duplicate_of_the_first(MessageLane lane)
    {
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        var (first, second) = (_CreateMessage(lane), _CreateMessage(lane));

        var results = await _AdmitManyAsync(storage, [first, second, first]);

        results
            .Select(static result => result.Disposition)
            .Should()
            .Equal(
                InboxAdmissionDisposition.Winner,
                InboxAdmissionDisposition.Winner,
                InboxAdmissionDisposition.InFlightDuplicate
            );
        results[2].Message.StorageId.Should().Be(results[0].Message.StorageId);
        results[2]
            .Message.Should()
            .BeEquivalentTo(results[0].Message, options => options.Excluding(message => message.Origin));
        (await _AdmitAsync(storage, first)).Message.StorageId.Should().Be(results[0].Message.StorageId);
    }

    [Fact]
    public async Task should_report_each_stored_row_of_a_group_by_its_own_state()
    {
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        var (succeeded, succeededRow) = await _AdmitAndLeaseAsync(storage, MessageLane.Bus);
        (await storage.ChangeReceiveStateAsync(succeededRow, StatusName.Succeeded, cancellationToken: AbortToken))
            .Should()
            .BeTrue();
        var (failed, failedRow) = await _AdmitAndLeaseAsync(storage, MessageLane.Bus);
        (await storage.ChangeReceiveStateAsync(failedRow, StatusName.Failed, cancellationToken: AbortToken))
            .Should()
            .BeTrue();
        var (running, runningRow) = await _AdmitAndLeaseAsync(storage, MessageLane.Bus);

        var results = await _AdmitManyAsync(storage, [succeeded, _CreateMessage(MessageLane.Bus), failed, running]);

        results
            .Select(static result => result.Disposition)
            .Should()
            .Equal(
                InboxAdmissionDisposition.SucceededDuplicate,
                InboxAdmissionDisposition.Winner,
                InboxAdmissionDisposition.TerminalFailedDuplicate,
                InboxAdmissionDisposition.InFlightDuplicate
            );
        results[0].Message.StorageId.Should().Be(succeededRow.StorageId);
        results[2].Message.StorageId.Should().Be(failedRow.StorageId);
        results[3].Message.InboxAttemptFence.Should().Be(runningRow.InboxAttemptFence);
    }

    [Fact]
    public async Task should_admit_one_winner_per_key_when_groups_share_keys_in_opposite_order()
    {
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        var messages = Enumerable.Range(0, 40).Select(static _ => _CreateMessage(MessageLane.Bus)).ToArray();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = _CreateMessage(MessageLane.Bus);
        var hasWire =
            await CountCommandBatchesAsync(async () => _ = await _AdmitManyAsync(storage, [probe])) is not null;

        // A deadlock is replayed and still ends with one winner, so only the attempts of each call show the lock order.
        var attempts = new ConcurrentQueue<object?>();
        using var trace = new Activity("opposite-order-groups").SetIdFormat(ActivityIdFormat.W3C).Start();
        var traceId = trace.TraceId;
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source =>
                string.Equals(source.Name, SqlDiagnostics.SourceName, StringComparison.Ordinal),
            Sample = static (ref _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.TraceId == traceId)
                {
                    attempts.Enqueue(activity.GetTagItem("headless.sql.attempts"));
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        var groups = Enumerable
            .Range(0, 4)
            .Select(async index =>
            {
                await start.Task;

                return await _AdmitManyAsync(
                    storage,
                    index % 2 == 0 ? messages : [.. messages.AsEnumerable().Reverse()]
                );
            })
            .ToArray();
        start.SetResult();
        var results = (await Task.WhenAll(groups)).SelectMany(static group => group).ToArray();

        results.Should().HaveCount(160);
        if (hasWire)
        {
            attempts.Should().HaveCount(groups.Length, "a storage with a wire traces each call");
        }

        attempts.Should().OnlyContain(static count => Equals(count, 1), "no call met a deadlock");
        foreach (var copies in results.GroupBy(_MessageId))
        {
            copies.Count(static result => result.Disposition is InboxAdmissionDisposition.Winner).Should().Be(1);
            copies.Select(static result => result.Message.StorageId).Distinct().Should().ContainSingle();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_store_nothing_of_a_group_that_holds_a_refused_message(bool sequenced)
    {
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        var (valid, refused) = (_CreateMessage(MessageLane.Bus), _CreateMessage(MessageLane.Bus));
        if (sequenced)
        {
            refused.SequenceKey = "key";
        }
        else
        {
            refused.Origin.Headers[Headers.MessageId] = " ";
        }

        var act = async () => await _AdmitManyAsync(storage, [valid, refused]);

        await act.Should().ThrowAsync<ArgumentException>();
        (await _AdmitAsync(storage, valid)).Disposition.Should().Be(InboxAdmissionDisposition.Winner);
    }

    [Fact]
    public async Task should_store_nothing_of_a_group_when_the_store_refuses_one_of_its_rows()
    {
        // given: eight messages, so some are stored before the refused one whatever order the storage takes them in
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        var refused = _CreateMessage(MessageLane.Bus);
        var valid = Enumerable.Range(0, 8).Select(static _ => _CreateMessage(MessageLane.Bus)).ToArray();
        var refuses = await RefuseReceivedRowsOfAsync(provider, refused.Origin.Id);

        // when
        var act = async () => await _AdmitManyAsync(storage, [.. valid, refused]);

        // then: every other message can still be admitted as new. A storage without constraints refuses no row.
        if (refuses)
        {
            await act.Should().ThrowAsync<DbException>();
            (await _AdmitManyAsync(storage, valid))
                .Should()
                .OnlyContain(static result => result.Disposition == InboxAdmissionDisposition.Winner);
        }
        else
        {
            (await act()).Should().HaveCount(9);
        }
    }

    [Fact]
    public async Task should_not_reach_the_store_for_an_empty_group()
    {
        // No schema is applied: any command would fail on the missing table.
        await using var provider = _CreateProvider();
        var storage = provider.GetRequiredService<IDataStorage>();

        (await _AdmitManyAsync(storage, [])).Should().BeEmpty();

        // The other arguments are not checked either, so every storage answers an empty group alike.
        var unvalidated = await storage.AdmitReceivedMessagesAsync(
            "orders.created",
            "orders.consumer",
            "v1",
            [],
            TimeSpan.FromSeconds(-1),
            new CancellationToken(canceled: true)
        );
        unvalidated.Should().BeEmpty();
    }

    [Fact]
    public async Task should_admit_two_ids_of_one_group_that_differ_only_by_a_trailing_space()
    {
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        var (exact, padded) = (_CreateMessage(MessageLane.Bus), _CreateMessage(MessageLane.Bus));
        padded.Origin.Headers[Headers.MessageId] = exact.Origin.Id + " ";

        var results = await _AdmitManyAsync(storage, [exact, padded]);

        results.Should().OnlyContain(static result => result.Disposition == InboxAdmissionDisposition.Winner);
        results.Should().OnlyHaveUniqueItems(static result => result.Message.StorageId);
    }

    private static string _MessageId(InboxAdmissionResult result) => result.Message.InboxKey!.MessageId;

    private static ValueTask<IReadOnlyList<InboxAdmissionResult>> _AdmitManyAsync(
        IDataStorage storage,
        IReadOnlyList<MediumMessage> messages
    ) =>
        storage.AdmitReceivedMessagesAsync(
            "orders.created",
            "orders.consumer",
            "v1",
            messages,
            inboxRetention: null,
            AbortToken
        );

    private ServiceProvider _CreateProvider(Action<MessagingOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup =>
        {
            ConfigureStorage(setup);
            configure?.Invoke(setup.Options);
        });
        return services.BuildServiceProvider();
    }

    private static async Task<IDataStorage> _InitStorageAsync(ServiceProvider provider)
    {
        await provider.ApplyMessagingSchemaAsync(AbortToken);
        return provider.GetRequiredService<IDataStorage>();
    }

    private static async Task<(MediumMessage Envelope, MediumMessage Message)> _AdmitAndLeaseAsync(
        IDataStorage storage,
        MessageLane lane
    )
    {
        var envelope = _CreateMessage(lane);
        var message = (await _AdmitAsync(storage, envelope)).Message;
        await _LeaseAndReserveAsync(storage, message);
        return (envelope, message);
    }

    private static async Task _LeaseAndReserveAsync(IDataStorage storage, MediumMessage message)
    {
        var previousAttempts = message.InlineAttempts++;
        (
            await storage.LeaseReceiveAndReserveAttemptAsync(
                message,
                TimeSpan.FromMinutes(5),
                previousAttempts,
                AbortToken
            )
        )
            .Should()
            .BeTrue();
    }

    // How long the tests let a row wait for its subscription; rows are aged around it.
    private static readonly TimeSpan _WaitLimit = TimeSpan.FromHours(24);

    private static ReceivedRetryFilter _Filter(bool limitsInboxRows, params string[] consumerIdentities) =>
        new()
        {
            ConsumerIdentities = consumerIdentities,
            LimitsInboxRows = limitsInboxRows,
            MissingSubscriptionTimeout = _WaitLimit,
        };

    private static async Task<MediumMessage> _ClaimAsync(
        IDataStorage storage,
        MessageLane lane,
        string consumerIdentity
    )
    {
        var claimed = await storage.GetReceivedMessagesOfNeedRetryAsync(
            lane,
            _Filter(limitsInboxRows: false, consumerIdentity),
            AbortToken
        );

        return claimed.Should().ContainSingle().Subject;
    }

    private static async Task _AssertStillClaimedAsync(
        IDataStorage storage,
        MediumMessage claimed,
        DateTimeOffset? expectedDue
    )
    {
        var stored = await storage.GetMonitoringApi().GetReceivedMessageAsync(claimed.StorageId, AbortToken);
        stored!.NextRetryAt.Should().Be(expectedDue);
        (await storage.RenewReceiveLeaseAsync(claimed, TimeSpan.FromMinutes(5), AbortToken))
            .Should()
            .BeTrue("a refusal leaves the claim with its holder");
    }

    private static MessageLeaseIdentity _LeaseIdentity(MediumMessage message, MessageLane lane) =>
        new(message.StorageId, message.Lease.Generation, lane, message.InboxAttemptFence);

    private static MediumMessage _CreateMessage(MessageLane lane) =>
        new()
        {
            StorageId = Guid.Empty,
            Content = string.Empty,
            Lane = lane,
            Origin = new Message(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [Headers.MessageId] = Guid.NewGuid().ToString(),
                    [Headers.MessageName] = "orders.created",
                    [Headers.ConsumerIdentity] = "orders.consumer",
                },
                "payload"
            ),
        };

    private static ValueTask<InboxAdmissionResult> _AdmitAsync(
        IDataStorage storage,
        MediumMessage message,
        long generation = 0
    ) =>
        storage.AdmitReceivedMessageAsync(
            "orders.created",
            "orders.consumer",
            "v1",
            message,
            generation,
            cancellationToken: AbortToken
        );

    // Admits an inbox row for consumerIdentity and leaves it unleased and due now, either as an ordinary retry or as
    // a known orphan, which each pickup query claims separately.
    private static async Task<Guid> _SeedDueInboxRowAsync(
        IDataStorage storage,
        MessageLane lane,
        string consumerIdentity,
        bool orphaned
    )
    {
        var message = (
            await storage.AdmitReceivedMessageAsync(
                "orders.created",
                consumerIdentity,
                "v1",
                _CreateMessage(lane),
                cancellationToken: AbortToken
            )
        ).Message;
        await _LeaseAndReserveAsync(storage, message);
        if (orphaned)
        {
            // Orphan deferral releases the claim; re-lease so the due-time mutation below runs under a live fence.
            (await storage.DeferReceivedInboxOrphanAsync(message, AbortToken)).Should().BeTrue();
            await _LeaseAndReserveAsync(storage, message);
        }

        (await _MutateLeaseAsync(storage, "defer", _LeaseIdentity(message, lane), TimeSpan.Zero)).Should().BeTrue();
        return message.StorageId;
    }

    private static async Task<Guid> _SeedDueNonInboxRowAsync(
        IDataStorage storage,
        MessageLane lane,
        string consumerIdentity
    )
    {
        var stored = await storage.StoreReceivedMessageAsync(
            "orders.created",
            consumerIdentity,
            _CreateMessage(lane),
            AbortToken
        );
        (
            await storage.ChangeReceiveStateAsync(
                stored,
                StatusName.Failed,
                retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
                cancellationToken: AbortToken
            )
        )
            .Should()
            .BeTrue();

        return stored.StorageId;
    }

    private static async ValueTask<bool> _MutateLeaseAsync(
        IDataStorage storage,
        string operation,
        MessageLeaseIdentity identity,
        TimeSpan deferDelay
    ) =>
        operation switch
        {
            "release" => await ((IGracefulLeaseReleaseStorage)storage).ReleaseReceivedLeaseAsync(identity, AbortToken),
            "batch-release" => await ((IGracefulLeaseReleaseStorage)storage).ReleaseReceivedLeasesAsync(
                [identity],
                AbortToken
            ) == 1,
            "defer" => await ((ICircuitRetryDeferralStorage)storage).DeferReceivedRetryAsync(
                new(identity, deferDelay),
                AbortToken
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };

    private static Dictionary<string, InboxAttemptFence?> _InvalidFences(InboxAttemptFence fence) =>
        new(StringComparer.Ordinal)
        {
            ["missing"] = null,
            ["storageId"] = fence with { StorageId = Guid.NewGuid() },
            ["lane"] = fence with { Lane = fence.Lane is MessageLane.Bus ? MessageLane.Queue : MessageLane.Bus },
            ["generation"] = fence with { Generation = fence.Generation + 1 },
            ["incarnation"] = fence with { GenerationIncarnationId = Guid.NewGuid() },
            ["attemptId"] = fence with { AttemptId = Guid.NewGuid() },
            ["leaseGeneration"] = fence with { LeaseGeneration = fence.LeaseGeneration + 1 },
        };
}
