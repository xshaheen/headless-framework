// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Tus;
using Microsoft.Extensions.Time.Testing;
using tusdotnet.Interfaces;

namespace Tests;

/// <summary>
/// What every store that implements <see cref="ITusUploadClaimStore"/> must share: one consumer at a time holds a
/// finished upload across every host, a claim its owner never released ends by itself with the upload's removal
/// deadline untouched, a cleanup pass leaves a held upload alone, and a holder that lost its claim changes nothing.
/// </summary>
/// <remarks>
/// Each store a scenario creates stands for one host over the shared storage, with a clock of its own. A consumer that
/// died is a claim nobody releases. A backend's stores share their storage across scenarios, so each scenario judges
/// only the uploads it created.
/// </remarks>
public abstract class TusUploadClaimConformanceTestsBase<TStore>(ITusConformanceBackend<TStore> backend)
    : TusConformanceTestsBase<TStore>(backend)
    where TStore : class,
        ITusStore,
        ITusPipelineStore,
        ITusCreationStore,
        ITusCreationDeferLengthStore,
        ITusTerminationStore,
        ITusExpirationStore,
        ITusReadableStore,
        ITusConcatenationStore,
        ITusUploadLifecycleStore,
        ITusUploadClaimStore
{
    private static readonly DateTimeOffset _Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan _Duration = TimeSpan.FromMinutes(5);

    private readonly ITusConformanceBackend<TStore> _backend = backend;

    [Fact]
    public virtual async Task should_let_a_reopened_store_claim_an_upload_only_after_a_dead_consumers_claim_expires()
    {
        // given - a consumer that died with its claim held, on an upload with six days left
        var deadline = _Start.AddDays(6);
        var (dead, _) = await _CreateHostAsync();
        var fileId = await _CreateFinishedUploadAsync(dead, deadline);
        (await dead.TryClaimAsync(fileId, Guid.NewGuid(), _Duration, AbortToken)).Should().BeTrue();
        var (reopened, clock) = await _CreateHostAsync();
        var token = Guid.NewGuid();

        // when - the store is reopened and claimed one second before the claim expires, and once it has
        clock.Advance(_Duration - TimeSpan.FromSeconds(1));
        var early = await reopened.TryClaimAsync(fileId, token, _Duration, AbortToken);
        clock.Advance(TimeSpan.FromSeconds(1));
        var late = await reopened.TryClaimAsync(fileId, token, _Duration, AbortToken);

        // then
        early.Should().BeFalse();
        late.Should().BeTrue();
        (await reopened.GetRetentionDeadlineAsync(fileId, AbortToken)).Should().Be(deadline);
        (await reopened.FileExistAsync(fileId, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public virtual async Task should_leave_an_overdue_upload_to_its_consumer_until_the_claim_expires()
    {
        // given - an upload whose deadline passes while a consumer that then died held it
        var (store, clock) = await _CreateHostAsync();
        var fileId = await _CreateFinishedUploadAsync(store, _Start.AddMinutes(1));
        (await store.TryClaimAsync(fileId, Guid.NewGuid(), _Duration, AbortToken)).Should().BeTrue();

        // when - a pass runs after the deadline and before the claim expires
        clock.Advance(TimeSpan.FromMinutes(2));
        var offeredWhileHeld = await _RunPassAsync(store, fileId);

        // then - the upload is left alone, deadline included
        offeredWhileHeld.Should().BeFalse();
        (await store.FileExistAsync(fileId, AbortToken)).Should().BeTrue();
        (await store.GetRetentionDeadlineAsync(fileId, AbortToken)).Should().Be(_Start.AddMinutes(1));

        // when - a pass runs once the claim expired
        clock.Advance(TimeSpan.FromMinutes(3));
        var offeredAfterwards = await _RunPassAsync(store, fileId);

        // then - the upload is swept like any other overdue one
        offeredAfterwards.Should().BeTrue();
        (await store.FileExistAsync(fileId, AbortToken)).Should().BeFalse();
    }

    [Theory]
    [InlineData(0, 5)]
    [InlineData(4, 1)]
    public virtual async Task should_refuse_every_change_of_a_holder_whose_upload_another_consumer_took(
        int minutesSecondHostRunsAhead,
        int minutesUntilItTakesTheUpload
    )
    {
        // given - a consumer whose claim expired, by its own clock or by a second host's fast one, and was taken over
        var (firstHost, firstClock) = await _CreateHostAsync();
        var (secondHost, secondClock) = await _CreateHostAsync(TimeSpan.FromMinutes(minutesSecondHostRunsAhead));
        var fileId = await _CreateFinishedUploadAsync(firstHost, _Start.AddDays(1));
        var stale = Guid.NewGuid();
        var successor = Guid.NewGuid();
        (await firstHost.TryClaimAsync(fileId, stale, _Duration, AbortToken)).Should().BeTrue();
        firstClock.Advance(TimeSpan.FromMinutes(minutesUntilItTakesTheUpload));
        secondClock.Advance(TimeSpan.FromMinutes(minutesUntilItTakesTheUpload));
        (await secondHost.TryClaimAsync(fileId, successor, _Duration, AbortToken)).Should().BeTrue();

        // when - the first consumer wakes up and settles
        var renewed = await firstHost.TryRenewClaimAsync(fileId, stale, _Duration, AbortToken);
        var released = await firstHost.TryReleaseClaimAsync(fileId, stale, AbortToken);
        var removed = await firstHost.TryRemoveClaimedAsync(fileId, stale, AbortToken);

        // then - it changed nothing, and the successor still holds the whole upload
        renewed.Should().BeFalse();
        released.Should().BeFalse();
        removed.Should().BeFalse();
        (await secondHost.FileExistAsync(fileId, AbortToken)).Should().BeTrue();
        (await secondHost.TryRenewClaimAsync(fileId, successor, _Duration, AbortToken)).Should().BeTrue();
    }

    [Theory]
    [InlineData(3, true)]
    [InlineData(4, false)]
    public virtual async Task should_tolerate_a_pass_whose_clock_is_ahead_by_less_than_two_thirds_of_the_claim(
        int minutesAhead,
        bool survives
    )
    {
        // given - an overdue upload whose consumer is about to renew: a third of the claim has passed
        var (consumer, clock) = await _CreateHostAsync();
        var (sweeper, sweeperClock) = await _CreateHostAsync(TimeSpan.FromMinutes(minutesAhead));
        var fileId = await _CreateFinishedUploadAsync(consumer, _Start.AddSeconds(1));
        (await consumer.TryClaimAsync(fileId, Guid.NewGuid(), _Duration, AbortToken)).Should().BeTrue();
        clock.Advance(_Duration / 3);
        sweeperClock.Advance(_Duration / 3);

        // when
        await _RunPassAsync(sweeper, fileId);

        // then - two thirds of five minutes, 3 minutes 20 seconds, is the most a clock may run ahead
        (await consumer.FileExistAsync(fileId, AbortToken)).Should().Be(survives);
    }

    [Fact]
    public virtual async Task should_give_an_upload_without_a_deadline_to_one_of_two_hosts_that_race_for_it()
    {
        // given
        var (firstHost, _) = await _CreateHostAsync();
        var (secondHost, _) = await _CreateHostAsync();
        var fileId = await _CreateFinishedUploadAsync(firstHost, deadline: null);

        // when
        var claims = await Task.WhenAll(
            firstHost.TryClaimAsync(fileId, Guid.NewGuid(), _Duration, AbortToken),
            secondHost.TryClaimAsync(fileId, Guid.NewGuid(), _Duration, AbortToken)
        );

        // then
        claims.Should().ContainSingle(static claimed => claimed);
        (await firstHost.GetRetentionDeadlineAsync(fileId, AbortToken)).Should().BeNull();
    }

    [Fact]
    public virtual async Task should_accept_a_repeated_claim_and_make_it_last_from_the_repeat()
    {
        // given - a claim whose answer was lost on the way
        var (store, clock) = await _CreateHostAsync();
        var fileId = await _CreateFinishedUploadAsync(store, deadline: null);
        var token = Guid.NewGuid();
        (await store.TryClaimAsync(fileId, token, _Duration, AbortToken)).Should().BeTrue();
        clock.Advance(TimeSpan.FromMinutes(4));

        // when - the caller claims again with the same token
        var repeated = await store.TryClaimAsync(fileId, token, _Duration, AbortToken);

        // then
        repeated.Should().BeTrue();
        clock.Advance(TimeSpan.FromMinutes(4));
        (await store.TryClaimAsync(fileId, Guid.NewGuid(), _Duration, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_extend_a_claim_on_renewal_and_free_the_upload_on_release()
    {
        // given - a claim renewed a minute before it would expire
        var (store, clock) = await _CreateHostAsync();
        var fileId = await _CreateFinishedUploadAsync(store, _Start.AddDays(1));
        var token = Guid.NewGuid();
        var other = Guid.NewGuid();
        (await store.TryClaimAsync(fileId, token, _Duration, AbortToken)).Should().BeTrue();
        clock.Advance(TimeSpan.FromMinutes(4));
        (await store.TryRenewClaimAsync(fileId, token, _Duration, AbortToken)).Should().BeTrue();

        // when, then - it outlives its first expiry
        clock.Advance(TimeSpan.FromMinutes(4));
        (await store.TryClaimAsync(fileId, other, _Duration, AbortToken)).Should().BeFalse();

        // when, then - and ends at once when released, once
        (await store.TryReleaseClaimAsync(fileId, token, AbortToken)).Should().BeTrue();
        (await store.TryReleaseClaimAsync(fileId, token, AbortToken)).Should().BeFalse();
        (await store.GetRetentionDeadlineAsync(fileId, AbortToken)).Should().Be(_Start.AddDays(1));
        (await store.TryClaimAsync(fileId, other, _Duration, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public virtual async Task should_keep_the_claim_when_the_deadline_changes_and_the_cleared_deadline_when_it_ends()
    {
        // given - an overdue upload a consumer holds
        var (store, clock) = await _CreateHostAsync();
        var fileId = await _CreateFinishedUploadAsync(store, _Start.AddMinutes(1));
        var token = Guid.NewGuid();
        (await store.TryClaimAsync(fileId, token, _Duration, AbortToken)).Should().BeTrue();
        clock.Advance(TimeSpan.FromMinutes(2));

        // when - its deadline is replaced, and then cleared as the consumer keeps the upload
        (await store.SetRetentionDeadlineAsync(fileId, _Start.AddDays(1), AbortToken)).Should().BeTrue();
        (await store.TryClaimAsync(fileId, Guid.NewGuid(), _Duration, AbortToken)).Should().BeFalse();
        (await store.SetRetentionDeadlineAsync(fileId, expiresAt: null, AbortToken)).Should().BeTrue();
        (await store.TryClaimAsync(fileId, Guid.NewGuid(), _Duration, AbortToken)).Should().BeFalse();

        // then - the holder still releases it, and what is left is an upload without a deadline or a claim
        (await store.TryReleaseClaimAsync(fileId, token, AbortToken)).Should().BeTrue();
        (await store.GetRetentionDeadlineAsync(fileId, AbortToken)).Should().BeNull();
        clock.Advance(TimeSpan.FromDays(30));
        (await _RunPassAsync(store, fileId)).Should().BeFalse();
        (await store.FileExistAsync(fileId, AbortToken)).Should().BeTrue();
        (await store.TryClaimAsync(fileId, Guid.NewGuid(), _Duration, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public virtual async Task should_let_a_holder_nobody_replaced_remove_the_upload_after_its_claim_expired()
    {
        // given - a consumer that slept past its claim, on an upload that is overdue by now
        var (store, clock) = await _CreateHostAsync();
        var fileId = await _CreateFinishedUploadAsync(store, _Start.AddMinutes(1));
        var token = Guid.NewGuid();
        (await store.TryClaimAsync(fileId, token, _Duration, AbortToken)).Should().BeTrue();
        clock.Advance(TimeSpan.FromHours(1));

        // when
        var removed = await store.TryRemoveClaimedAsync(fileId, token, AbortToken);

        // then - the upload is gone, and no pass offers it to an observer
        removed.Should().BeTrue();
        (await store.FileExistAsync(fileId, AbortToken)).Should().BeFalse();
        (await _RunPassAsync(store, fileId)).Should().BeFalse();
        (await store.TryClaimAsync(fileId, token, _Duration, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_report_the_claim_lost_after_the_application_deleted_the_upload()
    {
        // given
        var (store, _) = await _CreateHostAsync();
        var fileId = await _CreateFinishedUploadAsync(store, _Start.AddDays(1));
        var token = Guid.NewGuid();
        (await store.TryClaimAsync(fileId, token, _Duration, AbortToken)).Should().BeTrue();

        // when
        await store.DeleteFileAsync(fileId, AbortToken);

        // then
        (await store.TryRenewClaimAsync(fileId, token, _Duration, AbortToken)).Should().BeFalse();
        (await store.TryReleaseClaimAsync(fileId, token, AbortToken)).Should().BeFalse();
        (await store.TryRemoveClaimedAsync(fileId, token, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_refuse_to_claim_an_upload_that_is_unfinished_or_missing()
    {
        // given - an upload with 100 of its 300 bytes, and an id no upload has
        var (store, _) = await _CreateHostAsync();
        var unfinished = await store.CreateFileAsync(300, metadata: null, AbortToken);
        await using var stream = new MemoryStream(Faker.Random.Bytes(100));
        await store.AppendDataAsync(unfinished, stream, AbortToken);

        // when, then
        (await store.TryClaimAsync(unfinished, Guid.NewGuid(), _Duration, AbortToken)).Should().BeFalse();
        (await store.TryClaimAsync(Guid.NewGuid().ToString("N"), Guid.NewGuid(), _Duration, AbortToken))
            .Should()
            .BeFalse();
    }

    [Fact]
    public virtual async Task should_give_an_overdue_upload_to_the_pass_or_to_the_consumer_that_names_it_meanwhile()
    {
        // given - an overdue upload
        var (store, clock) = await _CreateHostAsync();
        var fileId = await _CreateFinishedUploadAsync(store, _Start.AddMinutes(1));
        clock.Advance(TimeSpan.FromMinutes(2));
        bool? claimed = null;

        // when - a consumer names it while the pass tells the observers
        await store.RemoveExpiredUploadsAsync(
            async (upload, cancellationToken) =>
            {
                if (string.Equals(upload.FileId, fileId, StringComparison.Ordinal))
                {
                    claimed = await store.TryClaimAsync(fileId, Guid.NewGuid(), _Duration, cancellationToken);
                }
            },
            AbortToken
        );

        // then - a store either commits the removal first, or finds the claim when it deletes, and never does both
        claimed.Should().NotBeNull();
        (await store.FileExistAsync(fileId, AbortToken)).Should().Be(claimed!.Value);
    }

    /// <summary>A host over the shared storage, whose clock runs <paramref name="ahead"/> of the first one's.</summary>
    private async Task<(TStore Store, FakeTimeProvider Clock)> _CreateHostAsync(TimeSpan ahead = default)
    {
        var clock = new FakeTimeProvider(_Start + ahead);

        return (await _backend.CreateStoreAsync(LoggerFactory, clock, AbortToken), clock);
    }

    private async Task<string> _CreateFinishedUploadAsync(TStore store, DateTimeOffset? deadline)
    {
        var fileId = await store.CreateFileAsync(300, metadata: null, AbortToken);
        await using var stream = new MemoryStream(Faker.Random.Bytes(300));
        await store.AppendDataAsync(fileId, stream, AbortToken);

        if (deadline is not null)
        {
            (await store.SetRetentionDeadlineAsync(fileId, deadline, AbortToken)).Should().BeTrue();
        }

        return fileId;
    }

    /// <summary>Runs a cleanup pass, and tells whether it handed <paramref name="fileId"/> to the observers.</summary>
    private static async Task<bool> _RunPassAsync(TStore store, string fileId)
    {
        var offered = false;
        await store.RemoveExpiredUploadsAsync(
            (upload, _) =>
            {
                offered |= string.Equals(upload.FileId, fileId, StringComparison.Ordinal);

                return ValueTask.CompletedTask;
            },
            AbortToken
        );

        return offered;
    }
}
