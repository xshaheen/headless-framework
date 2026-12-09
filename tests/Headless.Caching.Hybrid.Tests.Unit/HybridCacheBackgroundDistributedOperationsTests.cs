// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Caching;
using Microsoft.Extensions.Logging;

namespace Tests;

public sealed class HybridCacheBackgroundDistributedOperationsTests : HybridCacheTestBase
{
    private static readonly TimeSpan _Delay = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_return_before_gated_l2_write_when_flag_on(bool viaFactory)
    {
        // given — background distributed ops on, the L2 write parked behind a gate
        var (cache, l1, l2, _) = CreateGatedCache(
            new HybridCacheOptions { AllowBackgroundDistributedCacheOperations = true }
        );
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        if (viaFactory)
        {
            l2.WriteGate = gate;
        }
        else
        {
            l2.UpsertGate = gate;
        }

        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Random.Int();

        // when — caller writes; L1 updates sync while L2 write detaches and parks on the gate
        if (viaFactory)
        {
            var result = await cache.GetOrAddAsync(
                key,
                _ => new ValueTask<int?>(value),
                TimeSpan.FromMinutes(5),
                AbortToken
            );
            result.Value.Should().Be(value);
        }
        else
        {
            var updated = await cache.UpsertAsync(key, value, TimeSpan.FromMinutes(5), AbortToken);
            updated.Should().BeTrue();
        }

        // then — caller returned and L1 holds the value while the L2 write is still parked
        (await l1.GetAsync<int>(key, AbortToken))
            .Value.Should()
            .Be(value);
        await (viaFactory ? l2.WriteStarted : l2.UpsertStarted).Task.Bounded();
        (await l2.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse("the gated L2 write has not run yet");

        // when — releasing the gate lets the background write land in L2
        gate.SetResult();
        await (viaFactory ? l2.WriteCompleted : l2.UpsertCompleted).Task.Bounded();

        // then
        (await l2.GetAsync<int>(key, AbortToken))
            .Value.Should()
            .Be(value);
    }

    [Fact]
    public async Task should_return_before_gated_l2_write_for_bulk_path_when_flag_on()
    {
        // given — background ops on, the bulk L2 write parked behind the upsert gate
        var (cache, l1, l2, _) = CreateGatedCache(
            new HybridCacheOptions { AllowBackgroundDistributedCacheOperations = true }
        );
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        l2.UpsertGate = gate;
        var values = new Dictionary<string, int>(StringComparer.Ordinal) { ["a"] = 1, ["b"] = 2 };

        // when
        var count = await cache.UpsertAllAsync(values, TimeSpan.FromMinutes(5), AbortToken);

        // then — caller reports full count and L1 holds every entry while the L2 bulk write is parked
        count.Should().Be(2);
        (await l1.GetAsync<int>("a", AbortToken)).Value.Should().Be(1);
        (await l1.GetAsync<int>("b", AbortToken)).Value.Should().Be(2);
        await l2.UpsertStarted.Task.Bounded();
        (await l2.GetAsync<int>("a", AbortToken)).HasValue.Should().BeFalse("the gated bulk write has not run yet");

        // when — releasing the gate lets the background bulk write land
        gate.SetResult();
        await l2.UpsertCompleted.Task.Bounded();

        // then
        (await l2.GetAsync<int>("b", AbortToken))
            .Value.Should()
            .Be(2);
    }

    [Fact]
    public async Task should_queue_failed_background_write_for_replay_when_auto_recovery_on()
    {
        // given — background ops AND auto-recovery on; L2 writes fail
        var logger = new SignalingLogger();
        var (cache, l1, l2, publisher) = CreateTogglableCache(
            new HybridCacheOptions { AllowBackgroundDistributedCacheOperations = true, EnableAutoRecovery = true },
            logger: logger
        );
        l2.FailWrites = true;
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Random.Int();

        // when — caller succeeds against L1; background L2 write fails and routes to the recovery queue
        var updated = await cache.UpsertAsync(key, value, TimeSpan.FromMinutes(5), AbortToken);

        // then
        updated.Should().BeTrue();
        (await l1.GetAsync<int>(key, AbortToken)).Value.Should().Be(value);
        await logger.WhenLoggedAsync("AutoRecoveryItemQueued").Bounded();
        cache.RecoveryQueue!.Count.Should().Be(1);
        (await l2.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();

        // when — L2 recovers and the replay pass runs
        l2.FailWrites = false;
        FakeTime.Advance(_Delay);
        await cache.RecoveryQueue.ProcessAsync(AbortToken);

        // then
        (await l2.GetAsync<int>(key, AbortToken))
            .Value.Should()
            .Be(value);
        cache.RecoveryQueue.Count.Should().Be(0);
        await publisher
            .Received()
            .PublishAsync(Arg.Is<CacheInvalidationMessage>(m => m.Key == key), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_replay_failed_background_write_with_the_l1_write_time_so_a_later_clear_still_wins()
    {
        // given — background ops AND auto-recovery on; the background L2 upsert parks on a gate
        var logger = new SignalingLogger();
        var (cache, _, l2, _) = CreateGatedCache(
            new HybridCacheOptions { AllowBackgroundDistributedCacheOperations = true, EnableAutoRecovery = true },
            logger: logger
        );
        l2.UpsertGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var key = Faker.Random.AlphaNumeric(10);
        await cache.UpsertAsync(key, "v", TimeSpan.FromMinutes(5), AbortToken);
        await l2.UpsertStarted.Task.Bounded();

        // when — L2 is cleared after the L1 write, then the parked L2 write fails and queues for replay
        FakeTime.Advance(TimeSpan.FromSeconds(1));
        await l2.ClearAsync(AbortToken);
        FakeTime.Advance(TimeSpan.FromSeconds(1));
        l2.UpsertGate.SetException(new InvalidOperationException("L2 write failed"));
        await logger.WhenLoggedAsync("AutoRecoveryItemQueued").Bounded();
        cache.RecoveryQueue!.Count.Should().Be(1);

        // and — the replay runs
        FakeTime.Advance(_Delay);
        await cache.RecoveryQueue.ProcessAsync(AbortToken);

        // then — replay is stamped with the L1 write time, not the later enqueue time, so the clear wins
        cache.RecoveryQueue.Count.Should().Be(0);
        (await l2.GetAsync<string>(key, AbortToken))
            .HasValue.Should()
            .BeFalse("the clear was issued after the caller's write");
    }

    [Fact]
    public async Task should_not_replay_an_older_background_failure_over_a_newer_same_time_write()
    {
        var publisher = CreateNoopBackplane();
        var published = 0;
        var newerPublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bothPublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        publisher
            .PublishAsync(Arg.Any<CacheInvalidationMessage>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var count = Interlocked.Increment(ref published);
                if (count == 1)
                {
                    newerPublished.TrySetResult();
                }
                else if (count == 2)
                {
                    bothPublished.TrySetResult();
                }

                return ValueTask.CompletedTask;
            });

        var (cache, _, l2, _) = CreateGatedCache(
            new HybridCacheOptions { AllowBackgroundDistributedCacheOperations = true, EnableAutoRecovery = true },
            backplane: publisher
        );
        const string key = "value";
        var lifetime = TimeSpan.FromMinutes(5);

        var earlierFailure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newerSuccess = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        l2.UpsertGate = earlierFailure;
        await cache.UpsertAsync(key, "older", lifetime, AbortToken);
        try
        {
            await l2.UpsertStarted.Task.Bounded();
            // The clock stays frozen so the two writes have identical timestamps and expiration stamps.
            l2.UpsertGate = newerSuccess;
            await cache.UpsertAsync(key, "newer", lifetime, AbortToken);
            newerSuccess.TrySetResult();
            await newerPublished.Task.Bounded();
        }
        finally
        {
            newerSuccess.TrySetResult();
            earlierFailure.TrySetException(new InvalidOperationException("Earlier L2 write failed"));
        }

        await bothPublished.Task.Bounded();
        await cache.RecoveryQueue!.ProcessAsync(AbortToken);

        (await l2.GetAsync<string>(key, AbortToken)).Value.Should().Be("newer");
    }

    [Fact]
    public async Task should_keep_the_original_expiration_when_a_background_failure_is_delayed()
    {
        var logger = new SignalingLogger();
        var (cache, _, l2, _) = CreateGatedCache(
            new HybridCacheOptions
            {
                AllowBackgroundDistributedCacheOperations = true,
                EnableAutoRecovery = true,
                AutoRecoveryDelay = TimeSpan.FromHours(1),
            },
            logger: logger
        );
        const string key = "value";
        var lifetime = TimeSpan.FromMinutes(5);
        var deadline = FakeTime.GetUtcNow().UtcDateTime.Add(lifetime);
        var failure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        l2.UpsertGate = failure;

        await cache.UpsertAsync(key, "v", lifetime, AbortToken);
        try
        {
            await l2.UpsertStarted.Task.Bounded();
            FakeTime.Advance(TimeSpan.FromMinutes(1));
        }
        finally
        {
            failure.TrySetException(new InvalidOperationException("L2 write failed"));
        }

        await logger.WhenLoggedAsync("AutoRecoveryItemQueued").Bounded();
        await cache.RecoveryQueue!.ProcessAsync(AbortToken);

        var entry = await l2.TryGetEntryAsync<string>(key, cancellationToken: AbortToken);
        entry.Value.Should().Be("v");
        entry.PhysicalExpiresAt.Should().Be(deadline);
    }

    [Fact]
    public async Task should_succeed_and_log_when_background_write_fails_and_auto_recovery_off()
    {
        // given — background ops on, auto-recovery OFF; L2 writes fail
        var logger = new SignalingLogger();
        var (cache, l1, l2, _) = CreateTogglableCache(
            new HybridCacheOptions { AllowBackgroundDistributedCacheOperations = true },
            logger: logger
        );
        l2.FailWrites = true;
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Random.Int();

        // when
        var updated = await cache.UpsertAsync(key, value, TimeSpan.FromMinutes(5), AbortToken);

        // then — caller succeeded, L1 populated, no recovery queue, background tail logged failure
        updated.Should().BeTrue();
        (await l1.GetAsync<int>(key, AbortToken)).Value.Should().Be(value);
        cache.RecoveryQueue.Should().BeNull();
        await logger.WhenLoggedAsync("FailedToWriteToL2Cache").Bounded();
        l2.UpsertAttempts.Should().BePositive("the background write was attempted against L2");
    }

    [Fact]
    public async Task should_await_l2_and_surface_failure_when_flag_off()
    {
        // given — flag OFF (default), auto-recovery off; L2 writes fail
        var (cache, _, l2, _) = CreateTogglableCache();
        l2.FailWrites = true;

        // when
        var act = async () =>
            await cache.UpsertAsync(
                Faker.Random.AlphaNumeric(10),
                Faker.Random.Int(),
                TimeSpan.FromMinutes(5),
                AbortToken
            );

        // then
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task should_keep_remove_synchronous_when_flag_on()
    {
        // given — background ops on, but Remove stays synchronous (its result depends on L2)
        var (cache, l1, l2, _) = CreateTogglableCache(
            new HybridCacheOptions { AllowBackgroundDistributedCacheOperations = true }
        );
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Random.Int();
        await l1.UpsertAsync(key, value, TimeSpan.FromMinutes(5), AbortToken);
        await l2.UpsertAsync(key, value, TimeSpan.FromMinutes(5), AbortToken);

        // when
        l2.FailWrites = true;
        var act = async () => await cache.RemoveAsync(key, AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task should_return_before_gated_backplane_publish_when_flag_on()
    {
        // given — background distributed ops on; backplane publish is parked behind a gate
        var publishGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publisher = Substitute.For<IHybridCacheBackplane>();
        publisher
            .PublishAsync(Arg.Any<CacheInvalidationMessage>(), Arg.Any<CancellationToken>())
            .Returns(_ => _WaitAtGateAsync(publishStarted, publishGate));

        var (cache, l1, _, _) = CreateCache(
            new HybridCacheOptions { AllowBackgroundDistributedCacheOperations = true },
            backplane: publisher
        );
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Random.Int();

        // when
        var updated = await cache.UpsertAsync(key, value, TimeSpan.FromMinutes(5), AbortToken);

        // then — caller returned and L1 populated while backplane publish is still parked
        updated.Should().BeTrue();
        (await l1.GetAsync<int>(key, AbortToken)).Value.Should().Be(value);
        await publishStarted.Task.Bounded();
        publishGate.Task.IsCompleted.Should().BeFalse("the caller returned before the gated publish completed");

        // when — releasing the gate lets the background publish complete
        publishGate.SetResult();

        // then
        await publisher
            .Received(1)
            .PublishAsync(Arg.Is<CacheInvalidationMessage>(m => m.Key == key), Arg.Any<CancellationToken>());
    }

    private static async ValueTask _WaitAtGateAsync(TaskCompletionSource started, TaskCompletionSource gate)
    {
        started.TrySetResult();
        await gate.Task.Bounded();
    }

    /// <summary>Completes a signal per log event name, so a test awaits the background tail's own log line.</summary>
    private sealed class SignalingLogger : ILogger<HybridCache>
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _signals = new(StringComparer.Ordinal);

        public Task WhenLoggedAsync(string eventName) => _SignalFor(eventName).Task;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (eventId.Name is { } name)
            {
                _SignalFor(name).TrySetResult();
            }
        }

        private TaskCompletionSource _SignalFor(string eventName) =>
            _signals.GetOrAdd(eventName, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
    }
}
