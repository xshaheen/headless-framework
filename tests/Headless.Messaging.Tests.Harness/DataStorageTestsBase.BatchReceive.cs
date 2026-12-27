// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;

namespace Tests;

/// <summary>
/// The bulk received-row operations a batch consumer drives: each row of a call is judged on its own, the result
/// names every row and why a refused one was refused, and only the rows whose write won change.
/// </summary>
public abstract partial class DataStorageTestsBase
{
    private static readonly TimeSpan _BatchLease = TimeSpan.FromMinutes(5);

    [Fact]
    public async Task should_lease_and_reserve_every_fresh_received_row_in_one_call()
    {
        // given
        var storage = GetStorage();
        var owner = NodeMembership.OwnerTag(NodeMembership.SetIdentity("bulk-lease-owner"));
        var rows = await _AdmitFreshAsync(storage, 5, "bulk-lease");

        // when
        var results = await storage.LeaseReceivesAndReserveAttemptsAsync(rows, _BatchLease, AbortToken);

        // then: every row is granted, in the order given, with the lease the store stamped
        results.Should().Equal(rows, (result, row) => result.StorageId == row.StorageId);
        results.Select(r => r.Outcome).Should().AllBeEquivalentTo(ReceivedRowOutcome.Applied);
        foreach (var (row, result) in rows.Zip(results))
        {
            var lease = result.Lease!.Value;
            lease.State.Should().Be(RowLeaseState.Active);
            lease.Holder.Should().Be(owner);
            lease.ExpiresAt.Should().NotBeNull();
            row.Lease.Should().Be(lease);
            row.InlineAttempts.Should().Be(1, "the call reserves the row's next inline attempt");
            row.InboxAttemptFence.Should().NotBeNull("a granted inbox row starts a new inbox attempt");
            row.InboxAttemptFence!.StorageId.Should().Be(row.StorageId);
            row.InboxAttemptFence.LeaseGeneration.Should().Be(lease.Generation);
            if (await GetPersistedLeaseIdentityAsync(published: false, row.StorageId, AbortToken) is { } persisted)
            {
                persisted.LeaseGeneration.Should().Be(lease.Generation);
                persisted.LeaseExpiresAt.Should().Be(lease.ExpiresAt);
                persisted.LeaseHolder.Should().Be(owner);
            }
        }

        // and: the leases are live, so another call cannot take the rows again
        var again = await storage.LeaseReceivesAndReserveAttemptsAsync(
            [.. rows.Select(_CopyLease)],
            _BatchLease,
            AbortToken
        );
        again.Select(r => r.Outcome).Should().AllBeEquivalentTo(ReceivedRowOutcome.Held);
    }

    [Fact]
    public async Task should_grant_only_the_free_rows_and_report_why_each_other_row_was_refused()
    {
        // given: of five admitted rows, one is leased by another node, one finished, and one was deleted
        var storage = GetStorage();
        var rows = await _AdmitFreshAsync(storage, 5, "bulk-lease-mixed");
        var (held, finished, deleted) = (rows[0], rows[1], rows[2]);
        NodeMembership.SetIdentity("bulk-lease-other-owner");
        (await storage.LeaseReceiveAsync(_CopyLease(held), _BatchLease, AbortToken)).Should().BeTrue();
        await _FinishAsync(storage, finished);
        (await storage.DeleteReceivedMessageAsync(deleted.StorageId, AbortToken)).Should().Be(1);
        var heldLeaseBefore = held.Lease;

        // when
        NodeMembership.SetIdentity("bulk-lease-owner");
        var results = await storage.LeaseReceivesAndReserveAttemptsAsync(rows, _BatchLease, AbortToken);

        // then
        results
            .Select(r => r.Outcome)
            .Should()
            .Equal(
                ReceivedRowOutcome.Held,
                ReceivedRowOutcome.Terminal,
                ReceivedRowOutcome.NotFound,
                ReceivedRowOutcome.Applied,
                ReceivedRowOutcome.Applied
            );
        results.Take(3).Should().OnlyContain(r => r.Lease == null);

        // and: a refused row's message is left as the caller held it
        held.Lease.Should().Be(heldLeaseBefore);
        held.InlineAttempts.Should().Be(0);
        held.InboxAttemptFence.Should().BeNull();
    }

    [Fact]
    public async Task should_lease_a_thousand_received_rows_in_one_call()
    {
        // given
        var storage = GetStorage();
        NodeMembership.SetIdentity("bulk-lease-thousand");
        var rows = await _AdmitFreshAsync(storage, 1000, "bulk-lease-thousand");

        // when
        var results = await storage.LeaseReceivesAndReserveAttemptsAsync(rows, _BatchLease, AbortToken);

        // then: no row is lost to a per-statement parameter limit
        results.Should().HaveCount(1000);
        results.Select(r => r.Outcome).Should().AllBeEquivalentTo(ReceivedRowOutcome.Applied);
        results.Should().Equal(rows, (result, row) => result.StorageId == row.StorageId);
    }

    [Fact]
    public async Task should_key_bulk_writes_on_the_storage_id_not_the_message_id()
    {
        // given: two rows whose message ids differ only by a trailing space
        var storage = GetStorage();
        NodeMembership.SetIdentity("bulk-lease-padded");
        var messageId = $"bulk-padded-{Guid.NewGuid():N}";
        var plain = (await _AdmitInboxAsync(storage, CreateMessage(messageId, "orders.created"))).Message;
        var padded = (await _AdmitInboxAsync(storage, CreateMessage(messageId + " ", "orders.created"))).Message;
        padded.StorageId.Should().NotBe(plain.StorageId, "a padded message id names a different message");

        // when
        var results = await storage.LeaseReceivesAndReserveAttemptsAsync([plain, padded], _BatchLease, AbortToken);

        // then: each row is leased on its own, under its own generation
        results.Select(r => r.StorageId).Should().Equal(plain.StorageId, padded.StorageId);
        results.Select(r => r.Outcome).Should().AllBeEquivalentTo(ReceivedRowOutcome.Applied);
        plain.InboxAttemptFence!.StorageId.Should().Be(plain.StorageId);
        padded.InboxAttemptFence!.StorageId.Should().Be(padded.StorageId);
        plain.InboxAttemptFence.AttemptId.Should().NotBe(padded.InboxAttemptFence.AttemptId);
    }

    [Fact]
    public async Task should_refuse_a_bulk_call_that_names_one_row_twice()
    {
        // given
        var storage = GetStorage();
        var row = (await _AdmitFreshAsync(storage, 1, "bulk-duplicate"))[0];

        // when
        var act = async () =>
            await storage.LeaseReceivesAndReserveAttemptsAsync([row, _CopyLease(row)], _BatchLease, AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentException>();
        row.InlineAttempts.Should().Be(0);
    }

    [Fact]
    public async Task should_renew_the_leases_the_caller_still_holds_and_refuse_a_lease_another_node_took()
    {
        // given: four leased rows — two stay held, one is taken by another node, and one is deleted
        var storage = GetStorage();
        var rows = await _AdmitFreshAsync(storage, 4, "bulk-renew");
        NodeMembership.SetIdentity("bulk-renew-owner");
        (
            await storage.LeaseReceivesAndReserveAttemptsAsync(
                [rows[0], rows[1], rows[3]],
                TimeSpan.FromSeconds(30),
                AbortToken
            )
        )
            .Select(r => r.Outcome)
            .Should()
            .AllBeEquivalentTo(ReceivedRowOutcome.Applied);
        var thief = await _LoseToAnotherNodeAsync(storage, rows[2], "bulk-renew");
        (await storage.DeleteReceivedMessageAsync(rows[3].StorageId, AbortToken)).Should().Be(1);
        var leasesBefore = rows.Select(r => r.Lease).ToArray();

        // when
        var results = await storage.RenewReceiveLeasesAsync(rows, TimeSpan.FromHours(1), AbortToken);

        // then: the held leases slide forward to the stamped deadline
        results
            .Select(r => r.Outcome)
            .Should()
            .Equal(
                ReceivedRowOutcome.Applied,
                ReceivedRowOutcome.Applied,
                ReceivedRowOutcome.Stale,
                ReceivedRowOutcome.NotFound
            );
        for (var i = 0; i < 2; i++)
        {
            rows[i].Lease.Generation.Should().Be(leasesBefore[i].Generation);
            rows[i].Lease.ExpiresAt.Should().BeAfter(leasesBefore[i].ExpiresAt!.Value.AddMinutes(30));
            results[i].Lease.Should().Be(rows[i].Lease);
            if (await GetPersistedLeaseIdentityAsync(published: false, rows[i].StorageId, AbortToken) is { } persisted)
            {
                persisted.LeaseExpiresAt.Should().Be(rows[i].Lease.ExpiresAt);
            }
        }

        // and: the taken row keeps the other node's lease, and the caller's copy is unchanged
        rows[2].Lease.Should().Be(leasesBefore[2]);
        if (await GetPersistedLeaseIdentityAsync(published: false, rows[2].StorageId, AbortToken) is { } taken)
        {
            taken.LeaseGeneration.Should().Be(thief.Lease.Generation);
            taken.LeaseHolder.Should().Be(thief.Lease.Holder);
        }
    }

    [Fact]
    public async Task should_report_stale_when_a_newer_generation_already_settled_the_row()
    {
        // given: four leased rows under owner A; three are taken over and settled by owner B, and one is settled by owner A
        var storage = GetStorage();
        var rows = await _AdmitFreshAsync(storage, 4, "bulk-stale-settled");
        var lostOwner = NodeMembership.OwnerTag(NodeMembership.SetIdentity("bulk-stale-settled-owner-a"));
        (await storage.LeaseReceivesAndReserveAttemptsAsync(rows, _BatchLease, AbortToken))
            .Select(r => r.Outcome)
            .Should()
            .AllBeEquivalentTo(ReceivedRowOutcome.Applied);

        var staleReserve = _CopyLease(rows[0]);
        var staleRelease = _CopyLease(rows[1]);
        var staleChange = _CopyLease(rows[2]);
        var ownSettled = _CopyLease(rows[3]);

        // Settle row[3] under owner A's own generation first.
        (
            await storage.ChangeReceiveRetryStatesAsync(
                [
                    new ReceiveRetryStateChange
                    {
                        Message = rows[3],
                        State = StatusName.Succeeded,
                        RetryDelay = null,
                        KeepLease = false,
                        OriginalRetries = rows[3].Retries,
                        OriginalInlineAttempts = rows[3].InlineAttempts,
                    },
                ],
                transaction: null,
                AbortToken
            )
        )
            .Single()
            .Outcome.Should()
            .Be(ReceivedRowOutcome.Applied);

        // Reclaim owner A's leases on rows[0..2] and settle them under owner B's newer generation.
        (await storage.ReclaimDeadReceivedOwnersAsync([lostOwner], AbortToken)).Should().Be(3);
        NodeMembership.SetIdentity("bulk-stale-settled-owner-b");
        for (var i = 0; i < 3; i++)
        {
            await _FinishAsync(storage, _CopyLease(rows[i]));
        }

        // when: owner A calls each bulk operation with its stale generation copy vs its own settled copy
        var reserveResults = await storage.ReserveReceiveAttemptsAsync([staleReserve, ownSettled], AbortToken);
        var releaseResults = await storage.ReleaseReceiveLeasesAsync([staleRelease, ownSettled], AbortToken);
        var changeResults = await storage.ChangeReceiveRetryStatesAsync(
            [
                new ReceiveRetryStateChange
                {
                    Message = staleChange,
                    State = StatusName.Succeeded,
                    RetryDelay = null,
                    KeepLease = false,
                    OriginalRetries = staleChange.Retries,
                    OriginalInlineAttempts = staleChange.InlineAttempts,
                },
                new ReceiveRetryStateChange
                {
                    Message = ownSettled,
                    State = StatusName.Succeeded,
                    RetryDelay = null,
                    KeepLease = false,
                    OriginalRetries = ownSettled.Retries,
                    OriginalInlineAttempts = ownSettled.InlineAttempts,
                },
            ],
            transaction: null,
            AbortToken
        );

        // then: a row settled under a newer generation is Stale; a row settled under the caller's own generation is Terminal
        reserveResults.Select(r => r.Outcome).Should().Equal(ReceivedRowOutcome.Stale, ReceivedRowOutcome.Terminal);
        releaseResults.Select(r => r.Outcome).Should().Equal(ReceivedRowOutcome.Stale, ReceivedRowOutcome.Terminal);
        changeResults.Select(r => r.Outcome).Should().Equal(ReceivedRowOutcome.Stale, ReceivedRowOutcome.Terminal);
    }

    [Fact]
    public async Task should_reserve_already_leased_received_rows_in_bulk_and_classify_refusals()
    {
        // given: four leased rows — two stay active, one is finished, one is taken by another node
        var storage = GetStorage();
        var rows = await _AdmitFreshAsync(storage, 4, "bulk-reserve");
        NodeMembership.SetIdentity("bulk-reserve-owner");
        (await storage.LeaseReceivesAndReserveAttemptsAsync(rows[..3], TimeSpan.FromSeconds(30), AbortToken))
            .Select(r => r.Outcome)
            .Should()
            .AllBeEquivalentTo(ReceivedRowOutcome.Applied);
        var finishedCopy = _CopyLease(rows[2]);
        (
            await storage.ChangeReceiveRetryStateAsync(
                finishedCopy,
                StatusName.Succeeded,
                MessageContentWrite.Preserve,
                retryDelay: null,
                keepLease: false,
                finishedCopy.Retries,
                finishedCopy.InlineAttempts,
                AbortToken
            )
        )
            .Should()
            .BeTrue();
        _ = await _LoseToAnotherNodeAsync(storage, rows[3], "bulk-reserve");
        var inlineBefore = rows.Select(r => r.InlineAttempts).ToArray();
        var leasesBefore = rows.Select(r => r.Lease).ToArray();

        // when
        var results = await storage.ReserveReceiveAttemptsAsync(rows, AbortToken);

        // then
        results
            .Select(r => r.Outcome)
            .Should()
            .Equal(
                ReceivedRowOutcome.Applied,
                ReceivedRowOutcome.Applied,
                ReceivedRowOutcome.Terminal,
                ReceivedRowOutcome.Stale
            );
        for (var i = 0; i < 2; i++)
        {
            rows[i].InlineAttempts.Should().Be(inlineBefore[i] + 1);
            rows[i].Lease.Generation.Should().Be(leasesBefore[i].Generation);
            rows[i].Lease.ExpiresAt.Should().BeOnOrAfter(leasesBefore[i].ExpiresAt!.Value);
            results[i].Lease.Should().Be(rows[i].Lease);
        }

        rows[2].InlineAttempts.Should().Be(inlineBefore[2]);
        rows[2].Lease.Should().Be(leasesBefore[2]);
        rows[3].InlineAttempts.Should().Be(inlineBefore[3]);
        rows[3].Lease.Should().Be(leasesBefore[3]);
    }

    [Fact]
    public async Task should_renew_published_leases_in_bulk_and_skip_stolen_or_inactive_rows()
    {
        // given: three published rows — two actively leased by this node, one unleased
        var storage = GetStorage();
        NodeMembership.SetIdentity("bulk-pub-renew-owner");
        var rows = new List<MediumMessage>(3);
        for (var i = 0; i < 3; i++)
        {
            rows.Add(
                await storage.StoreMessageAsync(
                    "orders.published",
                    CreateMessage($"bulk-pub-renew-{i}-{Guid.NewGuid():N}", "orders.published"),
                    cancellationToken: AbortToken
                )
            );
        }

        (await storage.LeasePublishAsync(rows[0], TimeSpan.FromSeconds(30), AbortToken)).Should().BeTrue();
        (await storage.LeasePublishAsync(rows[1], TimeSpan.FromSeconds(30), AbortToken)).Should().BeTrue();
        var leasesBefore = rows.Select(r => r.Lease).ToArray();

        // when
        var results = await storage.RenewPublishLeasesAsync(rows, TimeSpan.FromHours(1), AbortToken);

        // then
        results.Should().Equal(true, true, false);
        for (var i = 0; i < 2; i++)
        {
            rows[i].Lease.Generation.Should().Be(leasesBefore[i].Generation);
            rows[i].Lease.ExpiresAt.Should().BeAfter(leasesBefore[i].ExpiresAt!.Value.AddMinutes(30));
            if (await GetPersistedLeaseIdentityAsync(published: true, rows[i].StorageId, AbortToken) is { } persisted)
            {
                persisted.LeaseExpiresAt.Should().Be(rows[i].Lease.ExpiresAt);
            }
        }

        rows[2].Lease.Should().Be(leasesBefore[2]);
    }

    [Fact]
    public async Task should_write_receive_retry_states_across_multiple_db_batch_chunks()
    {
        // given: 150 leased rows (exceeding the 2000-parameter per-DbBatch ceiling for ChangeReceiveRetryStatesAsync)
        var storage = GetStorage();
        NodeMembership.SetIdentity("bulk-chunk-owner");
        var rows = await _AdmitFreshAsync(storage, 150, "bulk-chunk");
        (await storage.LeaseReceivesAndReserveAttemptsAsync(rows, _BatchLease, AbortToken))
            .Select(r => r.Outcome)
            .Should()
            .AllBeEquivalentTo(ReceivedRowOutcome.Applied);

        var changes = rows.Select(static row => new ReceiveRetryStateChange
            {
                Message = row,
                State = StatusName.Succeeded,
                OriginalRetries = row.Retries,
                OriginalInlineAttempts = row.InlineAttempts,
            })
            .ToList();

        // when
        var results = await storage.ChangeReceiveRetryStatesAsync(changes, transaction: null, AbortToken);

        // then: every row across all chunks applies in caller order with settled lease
        results.Should().HaveCount(150);
        results.Should().Equal(rows, (result, row) => result.StorageId == row.StorageId);
        results.Select(r => r.Outcome).Should().AllBeEquivalentTo(ReceivedRowOutcome.Applied);
        rows.Should().OnlyContain(static row => row.Lease.State == RowLeaseState.Settled);
    }

    [Fact]
    public async Task should_write_each_row_its_own_retry_state_and_never_rewrite_a_finished_row()
    {
        // given: three leased rows, the third of which another write of the same attempt already finished
        var storage = GetStorage();
        NodeMembership.SetIdentity("bulk-state-owner");
        var rows = await _AdmitFreshAsync(storage, 3, "bulk-state");
        (await storage.LeaseReceivesAndReserveAttemptsAsync(rows, _BatchLease, AbortToken))
            .Select(r => r.Outcome)
            .Should()
            .AllBeEquivalentTo(ReceivedRowOutcome.Applied);
        var finished = _CopyLease(rows[2]);
        (
            await storage.ChangeReceiveRetryStateAsync(
                finished,
                StatusName.Succeeded,
                MessageContentWrite.Preserve,
                retryDelay: null,
                keepLease: false,
                finished.Retries,
                finished.InlineAttempts,
                AbortToken
            )
        )
            .Should()
            .BeTrue();

        // when: every row fails with its own retry count, failure text, and delay
        var changes = rows.Select(
                (row, index) =>
                {
                    var originalRetries = row.Retries;
                    row.Retries = index + 1;
                    row.ExceptionInfo = $"bulk-failure-{index}";
                    return new ReceiveRetryStateChange
                    {
                        Message = row,
                        State = StatusName.Failed,
                        RetryDelay = RetryDelay.Exactly(TimeSpan.FromMinutes(10 * (index + 1))),
                        OriginalRetries = originalRetries,
                        OriginalInlineAttempts = row.InlineAttempts,
                    };
                }
            )
            .ToList();
        var results = await storage.ChangeReceiveRetryStatesAsync(changes, transaction: null, AbortToken);

        // then
        results
            .Select(r => r.Outcome)
            .Should()
            .Equal(ReceivedRowOutcome.Applied, ReceivedRowOutcome.Applied, ReceivedRowOutcome.Terminal);
        var monitoring = storage.GetMonitoringApi();
        var first = (await monitoring.GetReceivedMessageAsync(rows[0].StorageId, AbortToken))!;
        var second = (await monitoring.GetReceivedMessageAsync(rows[1].StorageId, AbortToken))!;
        first.StatusName.Should().Be(StatusName.Failed);
        first.Retries.Should().Be(1);
        first.ExceptionInfo.Should().Be("bulk-failure-0");
        second.StatusName.Should().Be(StatusName.Failed);
        second.Retries.Should().Be(2);
        second.ExceptionInfo.Should().Be("bulk-failure-1");
        (second.NextRetryAt!.Value - first.NextRetryAt!.Value)
            .Should()
            .BeCloseTo(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(1), "each row is due after its own delay");

        // and: the finished row keeps its outcome
        var third = (await monitoring.GetReceivedMessageAsync(rows[2].StorageId, AbortToken))!;
        third.StatusName.Should().Be(StatusName.Succeeded);
        third.NextRetryAt.Should().BeNull();
        third.Retries.Should().Be(0);
        third.ExceptionInfo.Should().BeNull();
    }

    [Fact]
    public async Task should_carry_the_settle_witness_on_the_fence_so_the_same_attempt_writes_again()
    {
        // given: a leased inbox row whose first dispatch failed with immediate retries left
        var storage = GetStorage();
        NodeMembership.SetIdentity("bulk-witness-owner");
        var row = (await _AdmitFreshAsync(storage, 1, "bulk-witness"))[0];
        (await storage.LeaseReceivesAndReserveAttemptsAsync([row], _BatchLease, AbortToken))
            .Single()
            .Outcome.Should()
            .Be(ReceivedRowOutcome.Applied);
        var staleCopy = _CopyLease(row);
        var witness = Guid.NewGuid();

        // when: the failure write keeps the lease and stamps the witness
        var failed = await storage.ChangeReceiveRetryStatesAsync(
            [_KeepLeaseFailure(row, witness)],
            transaction: null,
            AbortToken
        );

        // then: the caller's fence names the witness as its attempt, and only that fence writes the row again
        failed.Single().Outcome.Should().Be(ReceivedRowOutcome.Applied);
        row.InboxAttemptFence!.AttemptId.Should().Be(witness);
        row.Lease.State.Should().Be(RowLeaseState.Active);
        (
            await storage.ChangeReceiveRetryStateAsync(
                staleCopy,
                StatusName.Succeeded,
                MessageContentWrite.Preserve,
                retryDelay: null,
                keepLease: false,
                staleCopy.Retries,
                staleCopy.InlineAttempts,
                AbortToken
            )
        )
            .Should()
            .BeFalse("the attempt identity the copy holds was replaced by the witness");
        (
            await storage.ChangeReceiveRetryStateAsync(
                row,
                StatusName.Succeeded,
                MessageContentWrite.Preserve,
                retryDelay: null,
                keepLease: false,
                row.Retries,
                row.InlineAttempts,
                AbortToken
            )
        )
            .Should()
            .BeTrue();
    }

    [Fact]
    public async Task should_defer_only_rows_no_attempt_touched_and_make_a_zero_delay_row_due_now()
    {
        // given: a waiting row, a row another node leased, and a copy of a row attempted since the caller read it
        var storage = GetStorage();
        var rows = await _AdmitFreshAsync(storage, 3, "bulk-defer");
        var (waiting, leased, attempted) = (rows[0], rows[1], rows[2]);
        NodeMembership.SetIdentity("bulk-defer-holder");
        (await storage.LeaseReceiveAsync(_CopyLease(leased), _FutureLease(), AbortToken)).Should().BeTrue();
        var staleCopy = _CopyLease(attempted);
        staleCopy.Retries = attempted.Retries + 1;
        var monitoring = storage.GetMonitoringApi();
        var attemptedDueBefore = (
            await monitoring.GetReceivedMessageAsync(attempted.StorageId, AbortToken)
        )!.NextRetryAt;
        var waitingDueBefore = (await monitoring.GetReceivedMessageAsync(waiting.StorageId, AbortToken))!.NextRetryAt;

        // when
        var results = await storage.DeferReceivedDispatchesAsync(
            [waiting, leased, staleCopy],
            TimeSpan.FromMinutes(5),
            AbortToken
        );

        // then: only the waiting row moved
        results
            .Select(r => r.Outcome)
            .Should()
            .Equal(ReceivedRowOutcome.Applied, ReceivedRowOutcome.Held, ReceivedRowOutcome.Stale);
        var waitingDue = (await monitoring.GetReceivedMessageAsync(waiting.StorageId, AbortToken))!.NextRetryAt;
        waitingDue.Should().BeAfter(waitingDueBefore!.Value.AddMinutes(4));
        (await monitoring.GetReceivedMessageAsync(attempted.StorageId, AbortToken))!
            .NextRetryAt.Should()
            .Be(attemptedDueBefore);

        // and: a delay of zero makes the row due for pickup at once
        (await storage.DeferReceivedDispatchesAsync([waiting], TimeSpan.Zero, AbortToken))
            .Single()
            .Outcome.Should()
            .Be(ReceivedRowOutcome.Applied);
        var picked = await _PickUpRetriesAsync(storage, published: false);
        picked.Should().Contain(m => m.StorageId == waiting.StorageId);
        picked.Should().NotContain(m => m.StorageId == attempted.StorageId);
    }

    [Fact]
    public async Task should_release_the_leases_the_caller_holds_and_make_those_rows_due_now()
    {
        // given: three leased rows, the third of which another node took
        var storage = GetStorage();
        var rows = await _AdmitFreshAsync(storage, 3, "bulk-release");
        NodeMembership.SetIdentity("bulk-release-owner");
        (await storage.LeaseReceivesAndReserveAttemptsAsync([rows[0], rows[1]], _BatchLease, AbortToken))
            .Select(r => r.Outcome)
            .Should()
            .AllBeEquivalentTo(ReceivedRowOutcome.Applied);
        var thief = await _LoseToAnotherNodeAsync(storage, rows[2], "bulk-release");

        // when
        var results = await storage.ReleaseReceiveLeasesAsync(rows, AbortToken);

        // then
        results
            .Select(r => r.Outcome)
            .Should()
            .Equal(ReceivedRowOutcome.Applied, ReceivedRowOutcome.Applied, ReceivedRowOutcome.Stale);
        if (await GetPersistedLeaseIdentityAsync(published: false, rows[2].StorageId, AbortToken) is { } taken)
        {
            taken.LeaseGeneration.Should().Be(thief.Lease.Generation);
            taken.LeaseState.Should().Be((short)RowLeaseState.Active);
        }

        // and: the released rows are due at once, while the taken row stays with its holder
        NodeMembership.SetIdentity("bulk-release-picker");
        var picked = await _PickUpRetriesAsync(storage, published: false);
        picked.Should().Contain(m => m.StorageId == rows[0].StorageId);
        picked.Should().Contain(m => m.StorageId == rows[1].StorageId);
        picked.Should().NotContain(m => m.StorageId == rows[2].StorageId);
    }

    /// <summary>
    /// A node whose clock runs ahead of the database still gets bulk leases and renewals that end one lease after the
    /// database's clock.
    /// </summary>
    public virtual async Task should_stamp_bulk_leases_and_renewals_from_the_database_clock()
    {
        // given
        var skewedStorage = _CreateRelationalClockSkewStorage();
        var storage = GetStorage();
        NodeMembership.SetIdentity("bulk-skewed-owner");
        var rows = await _AdmitFreshAsync(storage, 3, "bulk-skew");

        // when
        var leasedFrom = await GetDatabaseUtcNowOrSkipAsync();
        var leased = await skewedStorage.LeaseReceivesAndReserveAttemptsAsync(rows, _BatchLease, AbortToken);
        var leasedTo = await GetDatabaseUtcNowOrSkipAsync();
        var renewedFrom = await GetDatabaseUtcNowOrSkipAsync();
        var renewed = await skewedStorage.RenewReceiveLeasesAsync(rows, _BatchLease, AbortToken);
        var renewedTo = await GetDatabaseUtcNowOrSkipAsync();

        // then
        leased.Select(r => r.Outcome).Should().AllBeEquivalentTo(ReceivedRowOutcome.Applied);
        leased
            .Select(r => r.Lease!.Value.ExpiresAt!.Value)
            .Should()
            .OnlyContain(expiresAt =>
                expiresAt >= leasedFrom.Add(_BatchLease) && expiresAt <= leasedTo.Add(_BatchLease)
            );
        renewed.Select(r => r.Outcome).Should().AllBeEquivalentTo(ReceivedRowOutcome.Applied);
        renewed
            .Select(r => r.Lease!.Value.ExpiresAt!.Value)
            .Should()
            .OnlyContain(expiresAt =>
                expiresAt >= renewedFrom.Add(_BatchLease) && expiresAt <= renewedTo.Add(_BatchLease)
            );
    }

    /// <summary>
    /// Completion joins the caller's transaction and reports each row; a row whose lease moved is refused, so the
    /// caller rolls the batch back and nothing of it lands.
    /// </summary>
    public virtual async Task should_complete_every_received_row_inside_the_transaction_or_report_the_row_that_moved()
    {
        // given: three leased inbox rows, the third of which another node took
        var storage = GetStorage();
        var inbox = (ITransactionalInboxStorage)storage;
        var rows = await _AdmitFreshAsync(storage, 3, "bulk-complete");
        NodeMembership.SetIdentity("bulk-complete-owner");
        (await storage.LeaseReceivesAndReserveAttemptsAsync([rows[0], rows[1]], _BatchLease, AbortToken))
            .Select(r => r.Outcome)
            .Should()
            .AllBeEquivalentTo(ReceivedRowOutcome.Applied);
        await _LoseToAnotherNodeAsync(storage, rows[2], "bulk-complete");
        var monitoring = storage.GetMonitoringApi();

        // when: a batch that names the taken row
        await using (var transaction = await BeginStorageTransactionAsync(AbortToken))
        {
            transaction.Should().NotBeNull("the provider opts in to this test only when it has transactions");
            await using var connection = transaction!.Connection!;
            var refused = await inbox.CompleteReceivedInboxesAsync(rows, transaction, AbortToken);

            // then: the taken row is reported, and the caller rolls back
            refused
                .Select(r => r.Outcome)
                .Should()
                .Equal(ReceivedRowOutcome.Applied, ReceivedRowOutcome.Applied, ReceivedRowOutcome.Stale);
            await transaction.RollbackAsync(AbortToken);
        }

        (await monitoring.GetReceivedMessageAsync(rows[0].StorageId, AbortToken))!
            .StatusName.Should()
            .NotBe(StatusName.Succeeded, "the rolled-back batch completed nothing");

        // when: a batch of the rows the caller still holds
        await using (var transaction = await BeginStorageTransactionAsync(AbortToken))
        {
            await using var connection = transaction!.Connection!;
            var completed = await inbox.CompleteReceivedInboxesAsync([rows[0], rows[1]], transaction, AbortToken);
            completed.Select(r => r.Outcome).Should().AllBeEquivalentTo(ReceivedRowOutcome.Applied);
            await transaction.CommitAsync(AbortToken);
        }

        // then
        foreach (var row in rows.Take(2))
        {
            var stored = (await monitoring.GetReceivedMessageAsync(row.StorageId, AbortToken))!;
            stored.StatusName.Should().Be(StatusName.Succeeded);
            stored.NextRetryAt.Should().BeNull();
        }
    }

    /// <summary>
    /// The commit probe reads a batch's commit from any completed row at its fenced generation, so it tells a committed
    /// batch from a rolled-back one, even after a later writer advanced one of the batch's failed rows.
    /// </summary>
    public virtual async Task should_probe_a_batch_commit_from_its_completed_rows()
    {
        // given
        var storage = GetStorage();
        var inbox = (ITransactionalInboxStorage)storage;
        NodeMembership.SetIdentity("bulk-probe-owner");

        // when: a batch completes one row and fails another, then commits
        var committed = await _AdmitFreshAsync(storage, 2, "bulk-probe-committed");
        var committedProbe = await _SettleBatchAsync(storage, inbox, committed[0], committed[1], commit: true);

        // then
        (await inbox.ProbeReceivedInboxBatchCommitAsync(committedProbe, AbortToken))
            .Should()
            .Be(InboxCommitProbe.Committed);

        // and: a later writer finishing the failed row does not hide the commit
        (
            await storage.ChangeReceiveRetryStateAsync(
                committed[1],
                StatusName.Succeeded,
                MessageContentWrite.Preserve,
                retryDelay: null,
                keepLease: false,
                committed[1].Retries,
                committed[1].InlineAttempts,
                AbortToken
            )
        )
            .Should()
            .BeTrue();
        (await inbox.ProbeReceivedInboxBatchCommitAsync(committedProbe, AbortToken))
            .Should()
            .Be(InboxCommitProbe.Committed);

        // when: the same kind of batch rolls back
        var rolledBack = await _AdmitFreshAsync(storage, 2, "bulk-probe-rolled-back");
        var rolledBackProbe = await _SettleBatchAsync(storage, inbox, rolledBack[0], rolledBack[1], commit: false);

        // then
        (await inbox.ProbeReceivedInboxBatchCommitAsync(rolledBackProbe, AbortToken))
            .Should()
            .Be(InboxCommitProbe.Indeterminate);
    }

    /// <summary>
    /// A batch whose every row failed on its first dispatch with immediate retries left changes no counter or status,
    /// so the probe reads its commit from the settle witness the failure write stamped.
    /// </summary>
    public virtual async Task should_probe_an_all_failed_batch_commit_from_its_settle_witness()
    {
        // given
        var storage = GetStorage();
        var inbox = (ITransactionalInboxStorage)storage;
        NodeMembership.SetIdentity("bulk-probe-witness-owner");

        foreach (var commit in (bool[])[true, false])
        {
            var rows = await _AdmitFreshAsync(storage, 2, $"bulk-probe-witness-{commit}");
            (await storage.LeaseReceivesAndReserveAttemptsAsync(rows, _BatchLease, AbortToken))
                .Select(r => r.Outcome)
                .Should()
                .AllBeEquivalentTo(ReceivedRowOutcome.Applied);
            var witness = Guid.NewGuid();

            // when: both rows fail inside the batch's transaction, keeping their leases for the next inline attempt
            await using (var transaction = await BeginStorageTransactionAsync(AbortToken))
            {
                transaction.Should().NotBeNull("the provider opts in to this test only when it has transactions");
                await using var connection = transaction!.Connection!;
                var failed = await storage.ChangeReceiveRetryStatesAsync(
                    [.. rows.Select(row => _KeepLeaseFailure(row, witness))],
                    transaction,
                    AbortToken
                );
                failed.Select(r => r.Outcome).Should().AllBeEquivalentTo(ReceivedRowOutcome.Applied);

                if (commit)
                {
                    await transaction.CommitAsync(AbortToken);
                }
                else
                {
                    await transaction.RollbackAsync(AbortToken);
                }
            }

            // then
            var probe = new ReceivedInboxBatchProbe
            {
                Completed = [],
                Witnessed = [.. rows.Select(row => row.InboxAttemptFence!)],
            };
            (await inbox.ProbeReceivedInboxBatchCommitAsync(probe, AbortToken))
                .Should()
                .Be(commit ? InboxCommitProbe.Committed : InboxCommitProbe.Indeterminate);
        }
    }

    /// <summary>
    /// Leases <paramref name="completed"/> and <paramref name="failed"/>, then completes the first and fails the
    /// second with a settle witness in one transaction, which commits or rolls back. Returns the probe of the batch.
    /// </summary>
    private async Task<ReceivedInboxBatchProbe> _SettleBatchAsync(
        IDataStorage storage,
        ITransactionalInboxStorage inbox,
        MediumMessage completed,
        MediumMessage failed,
        bool commit
    )
    {
        (await storage.LeaseReceivesAndReserveAttemptsAsync([completed, failed], _BatchLease, AbortToken))
            .Select(r => r.Outcome)
            .Should()
            .AllBeEquivalentTo(ReceivedRowOutcome.Applied);

        await using var transaction = await BeginStorageTransactionAsync(AbortToken);
        transaction.Should().NotBeNull("the provider opts in to this test only when it has transactions");
        await using var connection = transaction!.Connection!;
        (await inbox.CompleteReceivedInboxesAsync([completed], transaction, AbortToken))
            .Single()
            .Outcome.Should()
            .Be(ReceivedRowOutcome.Applied);
        (
            await storage.ChangeReceiveRetryStatesAsync(
                [_KeepLeaseFailure(failed, Guid.NewGuid())],
                transaction,
                AbortToken
            )
        )
            .Single()
            .Outcome.Should()
            .Be(ReceivedRowOutcome.Applied);

        if (commit)
        {
            await transaction.CommitAsync(AbortToken);
        }
        else
        {
            await transaction.RollbackAsync(AbortToken);
        }

        return new ReceivedInboxBatchProbe
        {
            Completed = [completed.InboxAttemptFence!],
            Witnessed = [failed.InboxAttemptFence!],
        };
    }

    /// <summary>
    /// The failure write of a first dispatch with immediate retries left: the row waits for its next inline attempt
    /// under the lease it holds, and records <paramref name="witness"/>.
    /// </summary>
    private static ReceiveRetryStateChange _KeepLeaseFailure(MediumMessage row, Guid witness)
    {
        return new ReceiveRetryStateChange
        {
            Message = row,
            State = StatusName.Scheduled,
            RetryDelay = RetryDelay.AtLeast(TimeSpan.FromMinutes(1)),
            KeepLease = true,
            OriginalRetries = row.Retries,
            OriginalInlineAttempts = row.InlineAttempts,
            SettleWitness = witness,
        };
    }

    /// <summary>Admits <paramref name="count"/> inbox rows no attempt has touched yet.</summary>
    private static async Task<List<MediumMessage>> _AdmitFreshAsync(IDataStorage storage, int count, string prefix)
    {
        var rows = new List<MediumMessage>(count);
        for (var i = 0; i < count; i++)
        {
            var admission = await _AdmitInboxAsync(
                storage,
                CreateMessage($"{prefix}-{i}-{Guid.NewGuid():N}", "orders.created")
            );
            admission.ShouldDispatch.Should().BeTrue();
            rows.Add(admission.Message);
        }

        return rows;
    }

    /// <summary>Runs <paramref name="message"/>'s attempt to success on its own, as another writer of the row would.</summary>
    private static async Task _FinishAsync(IDataStorage storage, MediumMessage message)
    {
        var originalInlineAttempts = message.InlineAttempts++;
        (await storage.LeaseReceiveAndReserveAttemptAsync(message, _BatchLease, originalInlineAttempts, AbortToken))
            .Should()
            .BeTrue();
        (
            await storage.ChangeReceiveRetryStateAsync(
                message,
                StatusName.Succeeded,
                MessageContentWrite.Preserve,
                retryDelay: null,
                keepLease: false,
                message.Retries,
                message.InlineAttempts,
                AbortToken
            )
        )
            .Should()
            .BeTrue();
    }

    /// <summary>
    /// Leases <paramref name="row"/> under a holder that is then declared dead, and has another node lease it. Returns
    /// the other node's copy; <paramref name="row"/> keeps the lease it lost.
    /// </summary>
    private async Task<MediumMessage> _LoseToAnotherNodeAsync(IDataStorage storage, MediumMessage row, string prefix)
    {
        var lostOwner = NodeMembership.OwnerTag(NodeMembership.SetIdentity($"{prefix}-lost-owner"));
        (await storage.LeaseReceivesAndReserveAttemptsAsync([row], _BatchLease, AbortToken))
            .Single()
            .Outcome.Should()
            .Be(ReceivedRowOutcome.Applied);
        (await storage.ReclaimDeadReceivedOwnersAsync([lostOwner], AbortToken)).Should().Be(1);

        NodeMembership.SetIdentity($"{prefix}-taker");
        var taker = _CopyLease(row);
        (await storage.LeaseReceiveAsync(taker, _BatchLease, AbortToken)).Should().BeTrue();

        return taker;
    }
}
