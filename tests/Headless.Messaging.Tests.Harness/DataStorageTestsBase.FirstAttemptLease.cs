// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Messaging.Retry;
using Tests.Guarantees;

namespace Tests;

/// <summary>
/// The lease an insert takes for the row's first attempt: the same fenced row lease the attempt would have taken with a
/// write of its own, held for a shorter time, so a row whose host stops before the attempt starts is recovered as early
/// as one that was never leased.
/// </summary>
public abstract partial class DataStorageTestsBase
{
    private static readonly TimeSpan _FirstLease = TimeSpan.FromSeconds(30);

    [Guarantee("MSG-LEASE-01")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_lease_the_row_and_reserve_its_first_attempt_when_the_insert_asks_for_it(bool published)
    {
        // given
        var storage = GetStorage();
        var owner = NodeMembership.OwnerTag(NodeMembership.SetIdentity($"first-lease-{published}"));

        // when
        var message = await _InsertAsync(storage, published, "first-lease", _RequestFirstLease());

        // then: the returned message holds the row the way a lease write would have left it
        message.FirstAttemptLease.Should().NotBeNull("the dispatch starts the attempt without a write only then");
        message.InlineAttempts.Should().Be(1);
        message.Lease.Generation.Should().Be(1);
        message.Lease.State.Should().Be(RowLeaseState.Active);
        message.Lease.Holder.Should().Be(owner);
        message.Lease.ExpiresAt.Should().Be(message.Added.Add(_FirstLease), "one clock reading stamps both");
        if (!published)
        {
            message.InboxAttemptFence.Should().NotBeNull("the inbox attempt starts with the admission");
            message.InboxAttemptFence!.StorageId.Should().Be(message.StorageId);
            message.InboxAttemptFence.LeaseGeneration.Should().Be(message.Lease.Generation);
        }

        if (await GetPersistedLeaseIdentityAsync(published, message.StorageId, AbortToken) is { } persisted)
        {
            persisted.LeaseGeneration.Should().Be(message.Lease.Generation);
            persisted.LeaseState.Should().Be((short)RowLeaseState.Active);
            persisted.LeaseExpiresAt.Should().Be(message.Lease.ExpiresAt);
            persisted.LeaseHolder.Should().Be(owner);
        }

        // and: no other node can take the row, with either counter value it may have read
        NodeMembership.SetIdentity($"first-lease-contender-{published}");
        var contender = _CopyLease(message);
        (await _LeaseAndReserveAsync(storage, published, contender, _BatchLease, originalInlineAttempts: 0))
            .Should()
            .BeFalse();
        (await _LeaseAndReserveAsync(storage, published, contender, _BatchLease, originalInlineAttempts: 1))
            .Should()
            .BeFalse("the lease is live");

        // and: the holder's outcome write is accepted under the lease the insert took
        (await _WriteFencedOutcomeAsync(storage, published, message)).Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_store_an_idle_row_when_the_insert_asks_for_no_first_lease(bool published)
    {
        // given
        var storage = GetStorage();
        NodeMembership.SetIdentity($"no-first-lease-{published}");

        // when
        var message = await _InsertAsync(storage, published, "no-first-lease", request: null);

        // then
        message.FirstAttemptLease.Should().BeNull();
        message.InlineAttempts.Should().Be(0);
        message.Lease.State.Should().NotBe(RowLeaseState.Active);
        message.InboxAttemptFence.Should().BeNull();
        if (await GetPersistedLeaseIdentityAsync(published, message.StorageId, AbortToken) is { } persisted)
        {
            persisted.LeaseGeneration.Should().Be(0);
            persisted.LeaseState.Should().NotBe((short)RowLeaseState.Active);
            persisted.LeaseExpiresAt.Should().BeNull();
            persisted.LeaseHolder.Should().BeNull();
        }

        // and: any node may take it
        message.InlineAttempts++;
        (await _LeaseAndReserveAsync(storage, published, message, _BatchLease, originalInlineAttempts: 0))
            .Should()
            .BeTrue();
        message.Lease.Generation.Should().Be(1);
    }

    /// <summary>The row waits for whichever host claims it at its publish time, so its insert leases nothing.</summary>
    [Fact]
    public async Task should_not_lease_a_delayed_row_when_its_insert_asks_for_a_first_lease()
    {
        // given
        var storage = GetStorage();
        NodeMembership.SetIdentity("delayed-first-lease");
        var envelope = _CreateEnvelope();
        envelope.FirstAttemptLease = _RequestFirstLease();
        var publishAt = (await _StorageNowAsync()).AddMinutes(30);

        // when
        var message = await storage.StoreScheduledMessageAsync(
            "delayed-first-lease",
            envelope,
            publishAt,
            cancellationToken: AbortToken
        );

        // then
        message.FirstAttemptLease.Should().BeNull();
        message.InlineAttempts.Should().Be(0);
        message.Lease.State.Should().NotBe(RowLeaseState.Active);
    }

    /// <summary>
    /// The host that stored the row stopped before it started the attempt. The relay takes the row once the short lease
    /// has passed, and not before.
    /// </summary>
    [Guarantee("MSG-LEASE-01")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_hand_the_row_to_another_node_once_an_unstarted_first_lease_has_passed(bool published)
    {
        // given
        var storage = GetStorage();
        NodeMembership.SetIdentity($"first-lease-stopped-{published}");
        var message = await _InsertAsync(storage, published, "first-lease-stopped", _RequestFirstLease());
        var stale = _CopyLease(message);

        // when: the relay of another node looks before the lease and the dispatch grace pass, and after
        NodeMembership.SetIdentity($"first-lease-relay-{published}");
        var early = (await _PickUpRetriesAsync(storage, published)).ToList();
        await _ElapseForRowsAsync(published, _FirstLease + TimeSpan.FromSeconds(31), message.StorageId);
        var taken = await _ClaimSingleRetryAsync(storage, published, message.StorageId);

        // then: the new holder has its own generation, and the stopped host's late write is refused
        early.Should().NotContain(row => row.StorageId == message.StorageId);
        taken.Lease.Generation.Should().BeGreaterThan(stale.Lease.Generation);
        taken.InlineAttempts.Should().Be(1, "the attempt the insert reserved counts as used");
        (await _WriteFencedOutcomeAsync(storage, published, stale)).Should().BeFalse();
    }

    [Guarantee("MSG-LEASE-02")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_extend_a_live_first_lease_and_retake_a_lapsed_one_under_the_same_attempt(bool published)
    {
        // given: a row still waiting for its first attempt
        var storage = GetStorage();
        NodeMembership.SetIdentity($"first-lease-extended-{published}");
        var live = await _InsertAsync(storage, published, "first-lease-live", _RequestFirstLease());
        var before = live.Lease;

        // when: the renewal reaches the store in time
        var renewed = await _RenewAsync(storage, published, live, _BatchLease);

        // then: the same generation now holds the row for the full lease
        renewed.Should().BeTrue();
        live.Lease.Generation.Should().Be(before.Generation);
        live.Lease.ExpiresAt.Should().BeAfter(before.ExpiresAt!.Value.AddMinutes(1));

        // given: a row whose short lease passed before its attempt started
        var lapsed = await _InsertAsync(storage, published, "first-lease-lapsed", _RequestFirstLease());
        await _ElapseForRowsAsync(published, _FirstLease + TimeSpan.FromSeconds(1), lapsed.StorageId);

        // when: the renewal comes too late
        var lateRenewal = await _RenewAsync(storage, published, lapsed, _BatchLease);
        var retaken = await _LeaseAndReserveAsync(
            storage,
            published,
            lapsed,
            _BatchLease,
            originalInlineAttempts: lapsed.InlineAttempts
        );

        // then: the row is taken again as a new generation, and the attempt is not counted twice
        lateRenewal.Should().BeFalse();
        retaken.Should().BeTrue();
        lapsed.Lease.Generation.Should().Be(2);
        lapsed.InlineAttempts.Should().Be(1);
        (await _WriteFencedOutcomeAsync(storage, published, lapsed)).Should().BeTrue();
    }

    [Guarantee("MSG-LEASE-03")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_stamp_the_first_lease_from_the_database_clock_when_the_application_clock_is_an_hour_off(
        bool published
    )
    {
        // given: a node whose application clock runs an hour ahead of the database
        var skewedStorage = _CreateRelationalClockSkewStorage();
        NodeMembership.SetIdentity($"first-lease-skewed-{published}");
        var databaseTimeBefore = await GetDatabaseUtcNowOrSkipAsync();

        // when
        var message = await _InsertAsync(skewedStorage, published, "first-lease-skewed", _RequestFirstLease());

        // then
        var databaseTimeAfter = await GetDatabaseUtcNowOrSkipAsync();
        message
            .Lease.ExpiresAt.Should()
            .BeOnOrAfter(databaseTimeBefore.Add(_FirstLease))
            .And.BeOnOrBefore(databaseTimeAfter.Add(_FirstLease));
    }

    [Fact]
    public async Task should_lease_only_the_batched_rows_that_ask_for_it()
    {
        // given: one row to send now, one without a lease, and one that waits for its publish time
        var (store, connection) = await _BatchStoreAsync();
        await using var _ = connection;
        var owner = NodeMembership.OwnerTag(NodeMembership.SetIdentity("first-lease-batched"));
        var publishAt = (await _StorageNowAsync()).AddMinutes(30);
        var leased = _CreateEnvelope();
        leased.FirstAttemptLease = _RequestFirstLease();
        var delayed = _CreateEnvelope();
        delayed.FirstAttemptLease = _RequestFirstLease();
        var rows = new List<(string Name, MediumMessage Message)>
        {
            ("first-lease-batched", store.CreatePublishedMessage(leased, null)),
            ("first-lease-batched", store.CreatePublishedMessage(_CreateEnvelope(), null)),
            ("first-lease-batched", store.CreatePublishedMessage(delayed, publishAt)),
        };

        // when
        await using (var transaction = await connection.BeginTransactionAsync(AbortToken))
        {
            await store.StorePublishedMessagesAsync(rows, transaction, AbortToken);
            await transaction.CommitAsync(AbortToken);
        }

        // then
        var message = rows[0].Message;
        message.FirstAttemptLease.Should().NotBeNull();
        message.InlineAttempts.Should().Be(1);
        var persisted = await GetPersistedLeaseIdentityAsync(published: true, message.StorageId, AbortToken);
        persisted
            .Should()
            .Be(
                new PersistedLeaseIdentity(
                    message.Lease.Generation,
                    (short)RowLeaseState.Active,
                    message.Lease.ExpiresAt,
                    owner
                )
            );
        foreach (var (_, idle) in rows.Skip(1))
        {
            idle.FirstAttemptLease.Should().BeNull();
            idle.InlineAttempts.Should().Be(0);
            idle.Lease.State.Should().NotBe(RowLeaseState.Active);
            (await GetPersistedLeaseIdentityAsync(published: true, idle.StorageId, AbortToken))
                .Should()
                .Be(new PersistedLeaseIdentity(0, (short)RowLeaseState.Idle, null, null));
        }
    }

    private FirstAttemptLease _RequestFirstLease() => new(TimeProvider.GetTimestamp(), _FirstLease);

    /// <summary>Inserts a row the way a caller that dispatches it itself does: a publish, or an inbox admission.</summary>
    private static async Task<MediumMessage> _InsertAsync(
        IDataStorage storage,
        bool published,
        string name,
        FirstAttemptLease? request
    )
    {
        var envelope = _CreateEnvelope(CreateMessage($"{name}-{Guid.NewGuid():N}", name));
        envelope.FirstAttemptLease = request;
        if (published)
        {
            return await storage.StoreMessageAsync(name, envelope, cancellationToken: AbortToken);
        }

        var admission = await storage.AdmitReceivedMessageAsync(
            name,
            $"{name}-consumer",
            "v1",
            envelope,
            cancellationToken: AbortToken
        );
        admission.Disposition.Should().Be(InboxAdmissionDisposition.Winner);

        return admission.Message;
    }
}
