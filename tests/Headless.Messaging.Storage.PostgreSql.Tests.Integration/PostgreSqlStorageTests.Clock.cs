// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Messaging.Storage.PostgreSql;
using Headless.Testing.Testcontainers;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public partial class PostgreSqlStorageTests
{
    [Fact]
    public async Task should_schedule_and_retry_both_directions_on_the_test_database_clock()
    {
        var fake = new FakeTimeProvider();
        var clock = await PostgreSqlTestClock.CreateAsync(Fixture, fake, AbortToken);
        var storage = _CreateStorage(
            fake,
            new PostgreSqlMessagingOptions { ConnectionString = clock.ConnectionString }
        );
        var grace = _messagingOptions!.Value.RetryPolicy.InitialDispatchGrace;
        var start = fake.GetUtcNow();
        var published = await storage.StoreMessageAsync("outbox", CreateMessage(), cancellationToken: AbortToken);
        var received = await storage.StoreReceivedMessageAsync("inbox", "consumer", CreateMessage(), AbortToken);
        var scheduled = await storage.StoreScheduledMessageAsync(
            "scheduled",
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = CreateMessage(),
                Content = string.Empty,
                Lane = MessageLane.Bus,
            },
            start.AddHours(1),
            cancellationToken: AbortToken
        );
        var scheduler = (IDelayedMessageClaimStorage)storage;
        (await scheduler.ClaimDelayedMessagesAsync(AbortToken)).Should().BeEmpty();
        published.Added.Should().Be(start);
        received.Added.Should().Be(start);

        var tick = TimeSpan.FromMicroseconds(1);
        await clock.AdvanceAsync(grace - tick, AbortToken);
        await assertNothingDueAsync();
        await clock.AdvanceAsync(tick, AbortToken);
        var (send, consume) = await claimBothAsync();
        var retry = RetryDelay.Exactly(TimeSpan.FromMinutes(3));
        (
            await storage.ChangePublishStateAsync(
                send,
                StatusName.Failed,
                retryDelay: retry,
                cancellationToken: AbortToken
            )
        )
            .Should()
            .BeTrue();
        (
            await storage.ChangeReceiveStateAsync(
                consume,
                StatusName.Failed,
                retryDelay: retry,
                cancellationToken: AbortToken
            )
        )
            .Should()
            .BeTrue();

        await clock.AdvanceAsync(TimeSpan.FromMinutes(3) - tick, AbortToken);
        await assertNothingDueAsync();
        await clock.AdvanceAsync(tick, AbortToken);
        var (resent, redelivered) = await claimBothAsync();
        resent.Lease.Generation.Should().BeGreaterThan(send.Lease.Generation);
        redelivered.Lease.Generation.Should().BeGreaterThan(consume.Lease.Generation);
        var leaseDuration = _messagingOptions.Value.RetryPolicy.DispatchTimeout;
        resent.Lease.ExpiresAt.Should().Be(fake.GetUtcNow() + leaseDuration);
        redelivered.Lease.ExpiresAt.Should().Be(resent.Lease.ExpiresAt);
        await clock.AdvanceAsync(leaseDuration - tick, AbortToken);
        await assertNothingDueAsync();
        await clock.AdvanceAsync(tick, AbortToken);
        var (reclaimedSend, reclaimedReceive) = await claimBothAsync();
        reclaimedSend.Lease.Generation.Should().BeGreaterThan(resent.Lease.Generation);
        reclaimedReceive.Lease.Generation.Should().BeGreaterThan(redelivered.Lease.Generation);

        await clock.AdvanceAsync(start.AddHours(1) - fake.GetUtcNow(), AbortToken);
        (await scheduler.ClaimDelayedMessagesAsync(AbortToken))
            .Should()
            .ContainSingle()
            .Which.StorageId.Should()
            .Be(scheduled.StorageId);

        async Task assertNothingDueAsync()
        {
            (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken)).Should().BeEmpty();
            (await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken)).Should().BeEmpty();
        }

        async Task<(MediumMessage, MediumMessage)> claimBothAsync()
        {
            var sendRow = (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken))
                .Should()
                .ContainSingle()
                .Subject;
            var receiveRow = (await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken))
                .Should()
                .ContainSingle()
                .Subject;
            sendRow.StorageId.Should().Be(published.StorageId);
            receiveRow.StorageId.Should().Be(received.StorageId);
            return (sendRow, receiveRow);
        }
    }
}
