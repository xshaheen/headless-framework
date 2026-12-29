// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Threading.Channels;
using Headless.Coordination;
using Headless.Hosting;
using Headless.Idempotency;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class IdempotencyRetentionServiceTests : TestBase
{
    private static readonly TimeSpan _Interval = TimeSpan.FromHours(1);

    private readonly IdempotentOperationsOptions _options = new()
    {
        PurgeInterval = _Interval,
        PurgeBatchSize = 2,
        DefaultRetention = TimeSpan.FromDays(3),
    };

    private readonly IIdempotencyRecordStore _store = Substitute.For<IIdempotencyRecordStore>();
    private readonly TimerSignalingFakeTimeProvider _time = new();

    // Every loop round reads the options first, so a read proves ExecuteAsync is running. BackgroundService starts it
    // through Task.Run with the stopping token, and a stop that lands before the thread pool picks it up ends
    // ExecuteTask canceled without the loop ever running, so tests that assert a clean stop wait for this first.
    private readonly TaskCompletionSource _loopStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task should_purge_record_batches_until_one_comes_back_short()
    {
        // given
        var log = new ConcurrentQueue<int>();
        var shortBatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var batches = new Queue<int>([2, 1]);
        _store
            .PurgeAsync(TimeSpan.Zero, 2, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var deleted = batches.TryDequeue(out var next) ? next : 0;
                log.Enqueue(deleted);

                if (deleted < 2)
                {
                    shortBatch.TrySetResult();
                }

                return ValueTask.FromResult(deleted);
            });
        using var service = _Service();

        // when
        await service.StartAsync(AbortToken);
        await _time.WaitForTimerAsync(AbortToken);
        _time.Advance(_Interval);
        await shortBatch.Task.Bounded();
        await service.StopAsync(AbortToken);

        // then - a full batch is followed by another; the short one ends the run
        log.Take(2).Should().Equal(2, 1);
    }

    [Fact]
    public async Task should_log_a_failed_purge_and_try_again_next_interval()
    {
        // given
        var retried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        _store
            .PurgeAsync(TimeSpan.Zero, 2, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    return ValueTask.FromException<int>(new InvalidOperationException("database down"));
                }

                retried.TrySetResult();
                return ValueTask.FromResult(0);
            });
        using var service = _Service();

        // when
        await service.StartAsync(AbortToken);
        await _time.WaitForTimerAsync(AbortToken);
        _time.Advance(_Interval);
        await _time.WaitForTimerAsync(AbortToken);
        _time.Advance(_Interval);
        await retried.Task.Bounded();
        await service.StopAsync(AbortToken);

        // then
        service.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task should_stop_cleanly_while_waiting_for_the_next_interval()
    {
        // given
        using var service = _Service();
        await service.StartAsync(AbortToken);
        await _loopStarted.Task.Bounded();

        // when
        await service.StopAsync(AbortToken);

        // then
        service.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue();
        await _store.DidNotReceiveWithAnyArgs().PurgeAsync(default, default, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_not_run_when_the_purge_is_disabled()
    {
        // given
        _options.PurgeInterval = null;
        using var service = _Service();

        // when
        await service.StartAsync(AbortToken);
        await _time.WaitForTimerAsync(AbortToken);
        _time.Advance(_Interval);

        // The next re-check delay is armed only after the loop read the options again.
        await _time.WaitForTimerAsync(AbortToken);

        // then — a disabled purge keeps re-checking on a fixed cadence instead of exiting the hosted service
        await _store.DidNotReceiveWithAnyArgs().PurgeAsync(default, default, Arg.Any<CancellationToken>());
        service.ExecuteTask!.IsCompleted.Should().BeFalse();

        await service.StopAsync(AbortToken);
        service.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue("it still stops cleanly on shutdown");
    }

    [Fact]
    public async Task should_resume_purging_once_the_interval_reloads_from_null_to_a_value()
    {
        // given
        _options.PurgeInterval = null;
        var purged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _store
            .PurgeAsync(TimeSpan.Zero, 2, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                purged.TrySetResult();
                return ValueTask.FromResult(0);
            });
        using var service = _Service();

        // when — still disabled: the re-check tick alone must not purge anything
        await service.StartAsync(AbortToken);
        await _time.WaitForTimerAsync(AbortToken);
        _time.Advance(_Interval);
        await _time.WaitForTimerAsync(AbortToken);
        await _store.DidNotReceiveWithAnyArgs().PurgeAsync(default, default, Arg.Any<CancellationToken>());

        // and then the option reloads back to a value on the already-running service
        _options.PurgeInterval = _Interval;
        _time.Advance(_Interval);
        await _time.WaitForTimerAsync(AbortToken);
        _time.Advance(_Interval);
        await purged.Task.Bounded();
        await service.StopAsync(AbortToken);

        // then
        service.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task should_cap_batches_at_max_batches_per_run()
    {
        // given
        _options.Retention.MaxBatchesPerRun = 3;
        var calls = 0;
        var capped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _store
            .PurgeAsync(TimeSpan.Zero, 2, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref calls) == 3)
                {
                    capped.TrySetResult();
                }

                return ValueTask.FromResult(2);
            });
        using var service = _Service();

        // when
        await service.StartAsync(AbortToken);
        await _time.WaitForTimerAsync(AbortToken);
        _time.Advance(_Interval);
        await capped.Task.Bounded();
        await _time.WaitForTimerAsync(AbortToken);
        await service.StopAsync(AbortToken);

        // then
        calls.Should().Be(3);
    }

    [Fact]
    public async Task should_respect_cluster_duty_election_for_shared_stores_and_withdraw_on_null_interval()
    {
        // given: shared store (non-null Location) with election denying execution
        _store.Info.Returns(new IdempotencyStoreInfo("PostgreSql", "db-1", PurgeDeletesRecords: true));
        var duty = Substitute.For<IClusterDuty>();
        duty.ShouldRun().Returns(false);
        var election = Substitute.For<IClusterDutyElection>();
        election.Declare(IdempotencyRetentionService.RetentionDuty, _Interval).Returns(duty);

        using var service = _Service(election);

        // when: interval ticks while not elected
        await service.StartAsync(AbortToken);
        await _time.WaitForTimerAsync(AbortToken);
        _time.Advance(_Interval);
        await _time.WaitForTimerAsync(AbortToken);

        // then: did not purge because standby node is not elected
        await _store.DidNotReceiveWithAnyArgs().PurgeAsync(default, default, Arg.Any<CancellationToken>());
        duty.DidNotReceive().RecordProgress();

        // when: PurgeInterval reloads to null -> duty must be disposed/withdrawn
        _options.PurgeInterval = null;
        _time.Advance(_Interval);
        await _time.WaitForTimerAsync(AbortToken);

        duty.Received(1).Dispose();
        await service.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_ignore_cluster_duty_election_for_in_memory_stores_and_skip_cache_stores()
    {
        // given: in-memory store (Location == null) -> always purges locally even if cluster election says false
        _store.Info.Returns(new IdempotencyStoreInfo("InMemory", Location: null, PurgeDeletesRecords: true));
        var purged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _store
            .PurgeAsync(TimeSpan.Zero, 2, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                purged.TrySetResult();
                return ValueTask.FromResult(0);
            });

        var standbyElection = Substitute.For<IClusterDutyElection>();
        var standbyDuty = Substitute.For<IClusterDuty>();
        standbyDuty.ShouldRun().Returns(false);
        standbyElection.Declare(Arg.Any<string>(), Arg.Any<TimeSpan>()).Returns(standbyDuty);

        using (var inMemoryService = _Service(standbyElection))
        {
            await inMemoryService.StartAsync(AbortToken);
            await _time.WaitForTimerAsync(AbortToken);
            _time.Advance(_Interval);
            await purged.Task.Bounded();
            await inMemoryService.StopAsync(AbortToken);
        }

        standbyElection.DidNotReceiveWithAnyArgs().Declare(default!, default);

        // given: cache store (PurgeDeletesRecords == false) -> exits immediately without declaring duty or purging
        var cacheStore = Substitute.For<IIdempotencyRecordStore>();
        cacheStore.Info.Returns(new IdempotencyStoreInfo("Cache", "redis", PurgeDeletesRecords: false));
        var monitor = Substitute.For<IOptionsMonitor<IdempotentOperationsOptions>>();
        monitor.CurrentValue.Returns(_options);
        using var cacheService = new IdempotencyRetentionService(
            cacheStore,
            monitor,
            _time,
            NullLogger<IdempotencyRetentionService>.Instance,
            standbyElection
        );

        await cacheService.StartAsync(AbortToken);
        await cacheService.ExecuteTask!.Bounded();
        await cacheStore.DidNotReceiveWithAnyArgs().PurgeAsync(default, default, Arg.Any<CancellationToken>());
        standbyElection.DidNotReceiveWithAnyArgs().Declare(default!, default);
    }

    [Fact]
    public async Task should_sync_purge_batch_size_with_retention_options_and_expose_retention_target()
    {
        // given: configuration binding PurgeBatchSize updates Retention.BatchSize
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["PurgeBatchSize"] = "250",
                    ["Retention:MaxBatchesPerRun"] = "5",
                }
            )
            .Build();

        var store = Substitute.For<IIdempotencyRecordStore>();
        store.Info.Returns(new IdempotencyStoreInfo("PostgreSql", "db-1", PurgeDeletesRecords: true));
        store.PurgeAsync(TimeSpan.Zero, 250, Arg.Any<CancellationToken>()).Returns(4);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessIdempotency(setup =>
        {
            setup.RegisterExtension(new StubExtension(store));
            setup.ConfigureOptions(config);
        });

        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        var opts = provider.GetRequiredService<IOptions<IdempotentOperationsOptions>>().Value;
        opts.PurgeBatchSize.Should().Be(250);
        opts.Retention.BatchSize.Should().Be(250);
        opts.Retention.MaxBatchesPerRun.Should().Be(5);

        // Target is disabled for scheduled RunAllAsync by default (UseRetentionRunner = false), yet runs on explicit RunAsync.
        var runner = provider.GetRequiredService<IRetentionRunner>();
        var listed = await runner.ListTargetsAsync(AbortToken);
        listed
            .Should()
            .ContainSingle(static t =>
                string.Equals(t.Name, "idempotency.records", StringComparison.Ordinal) && !t.IsEnabled
            );

        var outcome = await runner.RunAsync("idempotency.records", AbortToken);
        outcome.Status.Should().Be(RetentionTargetStatus.Succeeded);
        outcome.DeletedCount.Should().Be(4);
    }

    [Fact]
    public async Task should_keep_retention_target_disabled_when_purge_interval_is_null_without_use_retention_runner()
    {
        // given — PurgeInterval = null alone means "keep records forever", never auto-enabling RunAllAsync
        var store = Substitute.For<IIdempotencyRecordStore>();
        store.Info.Returns(new IdempotencyStoreInfo("PostgreSql", "db-1", PurgeDeletesRecords: true));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessIdempotency(setup =>
        {
            setup.RegisterExtension(new StubExtension(store));
            setup.ConfigureOptions(o => o.PurgeInterval = null);
        });

        await using var provider = services.BuildServiceProvider();
        var runner = provider.GetRequiredService<IRetentionRunner>();

        // when
        var summary = await runner.RunAllAsync(AbortToken);

        // then
        summary.Outcomes.Should().ContainSingle().Which.Status.Should().Be(RetentionTargetStatus.Skipped);
        await store.DidNotReceiveWithAnyArgs().PurgeAsync(default, default, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_enable_retention_target_and_keep_hosted_service_idle_when_use_retention_runner_is_true()
    {
        // given
        var store = Substitute.For<IIdempotencyRecordStore>();
        store.Info.Returns(new IdempotencyStoreInfo("PostgreSql", "db-1", PurgeDeletesRecords: true));
        store.PurgeAsync(TimeSpan.Zero, 1_000, Arg.Any<CancellationToken>()).Returns(3);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessIdempotency(setup =>
        {
            setup.RegisterExtension(new StubExtension(store));
            setup.ConfigureOptions(o => o.UseRetentionRunner = true);
        });

        await using var provider = services.BuildServiceProvider();
        var runner = provider.GetRequiredService<IRetentionRunner>();

        // when
        var summary = await runner.RunAllAsync(AbortToken);

        // then
        summary.Outcomes.Should().ContainSingle().Which.Status.Should().Be(RetentionTargetStatus.Succeeded);
        summary.TotalDeletedCount.Should().Be(3);

        // Hosted service stays idle and declares no duty when UseRetentionRunner is true
        _options.UseRetentionRunner = true;
        _store.Info.Returns(new IdempotencyStoreInfo("PostgreSql", "db-1", PurgeDeletesRecords: true));
        var election = Substitute.For<IClusterDutyElection>();
        using var service = _Service(election);

        await service.StartAsync(AbortToken);
        await _time.WaitForTimerAsync(AbortToken);
        _time.Advance(TimeSpan.FromMinutes(1));
        await _time.WaitForTimerAsync(AbortToken);
        await service.StopAsync(AbortToken);

        election.DidNotReceiveWithAnyArgs().Declare(default!, default);
        await _store.DidNotReceiveWithAnyArgs().PurgeAsync(default, default, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_skip_duty_progress_when_di_retention_runner_reports_target_failure()
    {
        // given — real RetentionRunner wired into IdempotencyRetentionService
        var store = Substitute.For<IIdempotencyRecordStore>();
        store.Info.Returns(new IdempotencyStoreInfo("PostgreSql", "db-1", PurgeDeletesRecords: true));
        store
            .PurgeAsync(TimeSpan.Zero, 1_000, Arg.Any<CancellationToken>())
            .Returns<ValueTask<int>>(_ => throw new InvalidOperationException("transient store outage"));

        var clock = new TimerSignalingFakeTimeProvider();
        var duty = Substitute.For<IClusterDuty>();
        duty.ShouldRun().Returns(true);
        var election = Substitute.For<IClusterDutyElection>();
        election.Declare(IdempotencyRetentionService.RetentionDuty, TimeSpan.FromMinutes(10)).Returns(duty);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IClusterDutyElection>(election);
        services.AddHeadlessIdempotency(setup =>
        {
            setup.RegisterExtension(new StubExtension(store));
            setup.ConfigureOptions(o => o.PurgeInterval = TimeSpan.FromMinutes(10));
        });

        await using var provider = services.BuildServiceProvider();
        var service = provider.GetServices<IHostedService>().OfType<IdempotencyRetentionService>().Single();

        // when
        await service.StartAsync(AbortToken);
        try
        {
            var delay = await clock.WaitForTimerAsync(AbortToken);
            clock.Advance(delay);
            await clock.WaitForTimerAsync(AbortToken);
        }
        finally
        {
            await service.StopAsync(AbortToken);
        }

        // then — failure isolated by RetentionRunner must NOT advance cluster duty progress
        await store.Received(1).PurgeAsync(TimeSpan.Zero, 1_000, Arg.Any<CancellationToken>());
        duty.DidNotReceive().RecordProgress();
    }

    [Fact]
    public async Task should_wait_without_spinning_when_purge_interval_reloads_above_max_timer_duration()
    {
        // given - runtime options reload sets PurgeInterval above uint.MaxValue - 1 ms (~49.71 days)
        _options.PurgeInterval = TimeSpan.FromDays(60);
        var purged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _store
            .PurgeAsync(TimeSpan.Zero, 2, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                purged.TrySetResult();
                return ValueTask.FromResult(0);
            });
        using var service = _Service();

        // when - service arms a chunked timer instead of throwing ArgumentOutOfRangeException in a tight loop
        await service.StartAsync(AbortToken);
        try
        {
            var firstDelay = await _time.WaitForTimerAsync(AbortToken);
            firstDelay.Should().BeLessThanOrEqualTo(TimeSpan.FromMilliseconds(uint.MaxValue - 1));
            _time.Advance(firstDelay);

            var secondDelay = await _time.WaitForTimerAsync(AbortToken);
            _time.Advance(secondDelay);

            await purged.Task.Bounded();
        }
        finally
        {
            await service.StopAsync(AbortToken);
        }

        // then
        await _store.Received(1).PurgeAsync(TimeSpan.Zero, 2, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_log_and_recover_when_options_current_value_throws_on_invalid_reload()
    {
        // given - first CurrentValue read throws OptionsValidationException, subsequent reads return valid options
        var reads = 0;
        var purged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _store
            .PurgeAsync(TimeSpan.Zero, 2, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                purged.TrySetResult();
                return ValueTask.FromResult(0);
            });
        var monitor = Substitute.For<IOptionsMonitor<IdempotentOperationsOptions>>();
        monitor.CurrentValue.Returns(_ =>
        {
            if (Interlocked.Increment(ref reads) == 1)
            {
                throw new OptionsValidationException(
                    string.Empty,
                    typeof(IdempotentOperationsOptions),
                    ["Invalid reload"]
                );
            }

            return _options;
        });
        using var service = new IdempotencyRetentionService(
            _store,
            monitor,
            _time,
            NullLogger<IdempotencyRetentionService>.Instance
        );

        // when
        await service.StartAsync(AbortToken);
        try
        {
            var backoff = await _time.WaitForTimerAsync(AbortToken);
            backoff.Should().Be(TimeSpan.FromMinutes(1));
            _time.Advance(backoff);

            var interval = await _time.WaitForTimerAsync(AbortToken);
            interval.Should().Be(_Interval);
            _time.Advance(interval);

            await purged.Task.Bounded();
        }
        finally
        {
            await service.StopAsync(AbortToken);
        }

        // then
        await _store.Received(1).PurgeAsync(TimeSpan.Zero, 2, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_back_off_without_purging_when_purge_interval_reloads_to_non_positive()
    {
        // given
        _options.PurgeInterval = TimeSpan.Zero;
        var purged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _store
            .PurgeAsync(TimeSpan.Zero, 2, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                purged.TrySetResult();
                return ValueTask.FromResult(0);
            });
        using var service = _Service();

        // when
        await service.StartAsync(AbortToken);
        try
        {
            var backoff = await _time.WaitForTimerAsync(AbortToken);
            backoff.Should().Be(TimeSpan.FromMinutes(1));
            _options.PurgeInterval = _Interval;
            _time.Advance(backoff);

            var interval = await _time.WaitForTimerAsync(AbortToken);
            interval.Should().Be(_Interval);
            _time.Advance(interval);

            await purged.Task.Bounded();
        }
        finally
        {
            await service.StopAsync(AbortToken);
        }

        // then
        await _store.Received(1).PurgeAsync(TimeSpan.Zero, 2, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_redeclare_live_duty_when_declare_fails_and_interval_reverts()
    {
        // given - shared store with cluster duty election whose Declare throws on a bad reloaded interval
        _store.Info.Returns(new IdempotencyStoreInfo("postgres", "db", PurgeDeletesRecords: true));
        var firstDutyDisposed = false;
        var firstDuty = Substitute.For<IClusterDuty>();
        firstDuty.ShouldRun().Returns(_ => firstDutyDisposed ? throw new ObjectDisposedException("duty") : true);
        firstDuty.When(x => x.Dispose()).Do(_ => firstDutyDisposed = true);

        var secondDuty = Substitute.For<IClusterDuty>();
        secondDuty.ShouldRun().Returns(true);

        var declareCalls = 0;
        var election = Substitute.For<IClusterDutyElection>();
        election
            .Declare(IdempotencyRetentionService.RetentionDuty, Arg.Any<TimeSpan>())
            .Returns(call =>
            {
                var iv = call.ArgAt<TimeSpan>(1);
                var count = Interlocked.Increment(ref declareCalls);
                if (count == 1)
                {
                    return firstDuty;
                }

                if (iv == TimeSpan.FromHours(2))
                {
                    throw new OverflowException("simulated declare overflow");
                }

                return secondDuty;
            });

        var purgeCount = 0;
        var secondPurged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _store
            .PurgeAsync(TimeSpan.Zero, 2, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref purgeCount) == 2)
                {
                    secondPurged.TrySetResult();
                }

                return ValueTask.FromResult(0);
            });
        using var service = _Service(election);

        // when - first purge succeeds, reload changes interval so Declare throws after disposing firstDuty, then reverts
        await service.StartAsync(AbortToken);
        try
        {
            var firstDelay = await _time.WaitForTimerAsync(AbortToken);
            _options.PurgeInterval = TimeSpan.FromHours(2);
            _time.Advance(firstDelay);

            var backoff = await _time.WaitForTimerAsync(AbortToken);
            backoff.Should().Be(TimeSpan.FromMinutes(1));
            _options.PurgeInterval = _Interval;
            _time.Advance(backoff);

            var recoveredDelay = await _time.WaitForTimerAsync(AbortToken);
            recoveredDelay.Should().Be(_Interval);
            _time.Advance(recoveredDelay);

            await secondPurged.Task.Bounded();
        }
        finally
        {
            await service.StopAsync(AbortToken);
        }

        // then - service re-declared a fresh duty instead of reusing the disposed firstDuty
        firstDutyDisposed.Should().BeTrue();
        declareCalls.Should().Be(3);
        secondDuty.Received(1).RecordProgress();
    }

    private IdempotencyRetentionService _Service(IClusterDutyElection? dutyElection = null)
    {
        var monitor = Substitute.For<IOptionsMonitor<IdempotentOperationsOptions>>();
        monitor.CurrentValue.Returns(_ =>
        {
            _loopStarted.TrySetResult();
            return _options;
        });

        return new IdempotencyRetentionService(
            _store,
            monitor,
            _time,
            NullLogger<IdempotencyRetentionService>.Instance,
            dutyElection
        );
    }

    private sealed class StubExtension(IIdempotencyRecordStore store) : IIdempotencyProviderOptionsExtension
    {
        public void AddServices(IServiceCollection services) => services.AddSingleton(store);
    }

    // The service's loop runs on its own thread, so its next delay may not exist when the test advances the clock, and
    // an advance made before the timer is armed is lost. The tests advance only after this reports the armed timer.
}
