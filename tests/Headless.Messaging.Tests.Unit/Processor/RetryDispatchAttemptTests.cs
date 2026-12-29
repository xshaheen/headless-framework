// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Messaging.Processor;
using Headless.Testing.Tests;

namespace Tests.Processor;

public sealed class RetryDispatchAttemptTests : TestBase
{
    [Fact]
    public async Task should_release_exactly_once_when_try_start_races_abandoned_batch_release()
    {
        // Queued→Running (TryStart) races Queued→Abandoned (ReleaseAbandonedBatchAsync — the
        // shutdown-drain path) on the same attempt. Exactly one CAS may win; the lease must be
        // released exactly once regardless of the interleaving: by the batch when abandon wins,
        // or by CompleteAsync's Running→Completed transition when the dispatch wins. Both
        // interleavings are valid outcomes — the assertion is the single-release invariant,
        // conditioned on the observed winner, never on timing.
        for (var iteration = 0; iteration < 1000; iteration++)
        {
            var (storage, counter) = _CreateCountingReleaseStorage();
            var attempt = _CreateAttempt(storage);
            attempt.TryQueue().Should().BeTrue();

            var startTask = Task.Run(() => attempt.TryStart(), AbortToken);
            var abandonTask = Task.Run(
                () => RetryDispatchAttempt.ReleaseAbandonedBatchAsync([attempt]).AsTask(),
                AbortToken
            );
            await Task.WhenAll(startTask, abandonTask).WaitAsync(AbortToken).Bounded();

            var started = await startTask;
            if (started)
            {
                counter
                    .Count.Should()
                    .Be(
                        0,
                        "the dispatch won the CAS in iteration {0}, so the abandoned batch releases nothing",
                        iteration
                    );
            }
            else
            {
                counter
                    .Count.Should()
                    .Be(1, "the abandoned batch won the CAS in iteration {0} and owns the single release", iteration);
            }

            await attempt.CompleteAsync();
            counter
                .Count.Should()
                .Be(1, "exactly one release must fire across the race and completion in iteration {0}", iteration);
        }
    }

    [Fact]
    public async Task should_release_once_when_abandon_claimed_called_twice()
    {
        var (storage, counter) = _CreateCountingReleaseStorage();
        var attempt = _CreateAttempt(storage);

        await attempt.AbandonClaimedAsync();
        await attempt.AbandonClaimedAsync();

        counter.Count.Should().Be(1, "the Claimed→Abandoned transition fires at most once");
    }

    [Fact]
    public async Task should_not_release_when_complete_follows_abandon_claimed()
    {
        var (storage, counter) = _CreateCountingReleaseStorage();
        var attempt = _CreateAttempt(storage);

        await attempt.AbandonClaimedAsync();
        await attempt.CompleteAsync();

        counter.Count.Should().Be(1, "an abandoned attempt is terminal and CompleteAsync must not release again");
    }

    [Fact]
    public async Task should_not_queue_after_start()
    {
        var (storage, counter) = _CreateCountingReleaseStorage();
        var attempt = _CreateAttempt(storage);

        attempt.TryStart().Should().BeTrue("the Claimed→Running fallback CAS accepts a never-queued attempt");
        attempt.TryQueue().Should().BeFalse("a running attempt can no longer be queued");

        await attempt.CompleteAsync();
        counter.Count.Should().Be(1);
    }

    [Fact]
    public async Task should_invoke_pre_execution_hook_exactly_once_when_queued_attempt_is_drained()
    {
        var (storage, counter) = _CreateCountingReleaseStorage();
        var hookCalls = 0;
        var attempt = RetryDispatchAttempt.TryCreate(storage, MessageType.Subscribe, _CreateLeasedMessage(), () =>
            hookCalls++
        );
        attempt.Should().NotBeNull();
        attempt!.TryQueue().Should().BeTrue();

        await RetryDispatchAttempt.ReleaseAbandonedBatchAsync([attempt]);
        await attempt.AbandonAsync();

        hookCalls.Should().Be(1, "the Queued→Abandoned CAS is the single ownership transfer");
        counter.Count.Should().Be(1);
    }

    [Fact]
    public async Task should_invoke_pre_execution_hook_when_queued_attempt_is_refused_at_start()
    {
        var (storage, _) = _CreateCountingReleaseStorage();
        var hookCalls = 0;
        var attempt = RetryDispatchAttempt.TryCreate(storage, MessageType.Subscribe, _CreateLeasedMessage(), () =>
            hookCalls++
        );
        attempt!.TryQueue().Should().BeTrue();

        await attempt.AbandonAsync();
        await attempt.AbandonAsync();

        hookCalls.Should().Be(1);
    }

    [Fact]
    public async Task should_not_invoke_pre_execution_hook_once_execution_started()
    {
        var (storage, counter) = _CreateCountingReleaseStorage();
        var hookCalls = 0;
        var attempt = RetryDispatchAttempt.TryCreate(storage, MessageType.Subscribe, _CreateLeasedMessage(), () =>
            hookCalls++
        );
        attempt!.TryQueue().Should().BeTrue();
        attempt.TryStart().Should().BeTrue();

        await attempt.AbandonAsync();
        await attempt.CompleteAsync();

        hookCalls.Should().Be(0, "the executor owns the probe generation once the attempt is running");
        counter.Count.Should().Be(1);
    }

    [Fact]
    public void should_return_null_when_storage_lacks_graceful_release_capability()
    {
        var storage = Substitute.For<IDataStorage>();

        var attempt = RetryDispatchAttempt.TryCreate(storage, MessageType.Publish, _CreateLeasedMessage());

        attempt.Should().BeNull("without IGracefulLeaseReleaseStorage the caller must fall back to plain dispatch");
    }

    [Fact]
    public void should_return_null_when_message_has_no_lease()
    {
        var (storage, _) = _CreateCountingReleaseStorage();
        var message = _CreateLeasedMessage();
        message.Lease = default;

        var attempt = RetryDispatchAttempt.TryCreate(storage, MessageType.Subscribe, message);

        attempt.Should().BeNull("a message without an active lease has no lease generation to release");
    }

    [Fact]
    public void should_capture_exact_lease_identity_when_created()
    {
        var (storage, _) = _CreateCountingReleaseStorage();
        var message = _CreateLeasedMessage();

        var attempt = RetryDispatchAttempt.TryCreate(storage, MessageType.Publish, message);

        attempt.Should().NotBeNull();
        attempt!
            .Identity.Should()
            .Be(new MessageLeaseIdentity(message.StorageId, message.Lease.Generation, message.Lane));
    }

    [Fact]
    public async Task should_release_healthy_storages_and_run_all_hooks_when_one_storage_throws_in_abandoned_batch()
    {
        var failingStorage = Substitute.For<IDataStorage, IGracefulLeaseReleaseStorage>();
        var failingReleaser = (IGracefulLeaseReleaseStorage)failingStorage;
        failingReleaser
            .ReleasePublishedLeasesAsync(
                Arg.Any<IReadOnlyCollection<MessageLeaseIdentity>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns<ValueTask<int>>(_ =>
                ValueTask.FromException<int>(new InvalidOperationException("outbox db down"))
            );
        var failingStorageReceivedReleased = 0;
        failingReleaser
            .ReleaseReceivedLeasesAsync(
                Arg.Any<IReadOnlyCollection<MessageLeaseIdentity>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                failingStorageReceivedReleased += call.Arg<IReadOnlyCollection<MessageLeaseIdentity>>().Count;
                return ValueTask.FromResult(call.Arg<IReadOnlyCollection<MessageLeaseIdentity>>().Count);
            });

        var (healthyStorage, healthyCounter) = _CreateCountingReleaseStorage();
        var hooksCalled = 0;

        var failedPublish = RetryDispatchAttempt.TryCreate(
            failingStorage,
            MessageType.Publish,
            _CreateLeasedMessage(),
            () => hooksCalled++
        )!;
        var failedStorageReceived = RetryDispatchAttempt.TryCreate(
            failingStorage,
            MessageType.Subscribe,
            _CreateLeasedMessage(),
            () => hooksCalled++
        )!;
        var healthyPublish = RetryDispatchAttempt.TryCreate(
            healthyStorage,
            MessageType.Publish,
            _CreateLeasedMessage(),
            () => hooksCalled++
        )!;
        var healthyReceived = RetryDispatchAttempt.TryCreate(
            healthyStorage,
            MessageType.Subscribe,
            _CreateLeasedMessage(),
            () => hooksCalled++
        )!;

        failedPublish.TryQueue().Should().BeTrue();
        failedStorageReceived.TryQueue().Should().BeTrue();
        healthyPublish.TryQueue().Should().BeTrue();
        healthyReceived.TryQueue().Should().BeTrue();

        var act = async () =>
            await RetryDispatchAttempt.ReleaseAbandonedBatchAsync([
                failedPublish,
                failedStorageReceived,
                healthyPublish,
                healthyReceived,
            ]);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*outbox db down*");

        failingStorageReceivedReleased.Should().Be(1, "the other direction on the same storage must still release");
        healthyCounter.Count.Should().Be(2, "healthy storages must still release both published and received leases");
        hooksCalled.Should().Be(4, "every pre-execution abandonment hook must run even when a storage throws");
    }

    private static RetryDispatchAttempt _CreateAttempt(IDataStorage storage)
    {
        var attempt = RetryDispatchAttempt.TryCreate(storage, MessageType.Publish, _CreateLeasedMessage());
        attempt.Should().NotBeNull();
        return attempt!;
    }

    private static MediumMessage _CreateLeasedMessage()
    {
        var storageId = Guid.NewGuid();
        var message = new Message(
            headers: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                { "headless-msg-id", storageId.ToString("D") },
            },
            value: new MessageValue("test@test.com", "User")
        );

        return new MediumMessage
        {
            StorageId = storageId,
            Origin = message,
            Content = JsonSerializer.Serialize(message),
            Lane = MessageLane.Bus,
            Lease = new RowLeaseSnapshot(
                1,
                RowLeaseState.Active,
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(5),
                "node-a",
                0
            ),
            Retries = 1,
        };
    }

    private static (IDataStorage Storage, ReleaseCounter Counter) _CreateCountingReleaseStorage()
    {
        var counter = new ReleaseCounter();
        var storage = Substitute.For<IDataStorage, IGracefulLeaseReleaseStorage>();
        var releaser = (IGracefulLeaseReleaseStorage)storage;
        releaser
            .ReleasePublishedLeaseAsync(Arg.Any<MessageLeaseIdentity>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                counter.Add(1);
                return ValueTask.FromResult(true);
            });
        releaser
            .ReleaseReceivedLeaseAsync(Arg.Any<MessageLeaseIdentity>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                counter.Add(1);
                return ValueTask.FromResult(true);
            });
        releaser
            .ReleasePublishedLeasesAsync(
                Arg.Any<IReadOnlyCollection<MessageLeaseIdentity>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                var released = call.Arg<IReadOnlyCollection<MessageLeaseIdentity>>().Count;
                counter.Add(released);
                return ValueTask.FromResult(released);
            });
        releaser
            .ReleaseReceivedLeasesAsync(
                Arg.Any<IReadOnlyCollection<MessageLeaseIdentity>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                var released = call.Arg<IReadOnlyCollection<MessageLeaseIdentity>>().Count;
                counter.Add(released);
                return ValueTask.FromResult(released);
            });

        return (storage, counter);
    }

    /// <summary>Thread-safe release tally shared between the race participants and the assertions.</summary>
    private sealed class ReleaseCounter
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void Add(int releases)
        {
            _ = Interlocked.Add(ref _count, releases);
        }
    }
}
