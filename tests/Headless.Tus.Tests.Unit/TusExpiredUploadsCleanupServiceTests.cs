// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.Tus;
using Headless.Tus.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Tests.Endpoint;
using tusdotnet.FileLocks;
using tusdotnet.Interfaces;
using tusdotnet.Stores;

namespace Tests;

/// <summary>A store that can expire uploads, as one type NSubstitute can stand in for.</summary>
public interface IExpiringTusStore : ITusStore, ITusExpirationStore;

/// <summary>A store that also names each upload it removes, as one type NSubstitute can stand in for.</summary>
public interface ILifecycleTusStore : IExpiringTusStore, ITusUploadLifecycleStore;

public sealed class TusExpiredUploadsCleanupServiceTests : TestBase
{
    private static readonly TimeSpan _Interval = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Advances fake time by one interval once the service has armed its interval timer, then waits for the signal.
    /// An advance that lands before the timer exists is lost, because the timer is created against the later time.
    /// </summary>
    private static async Task _AdvanceUntilAsync(TimerSignalingFakeTimeProvider timeProvider, Task signal)
    {
        await timeProvider.WhenTimersCreated(1).Bounded();
        timeProvider.Advance(_Interval);
        await signal.Bounded();
    }

    private static TusExpiredUploadsCleanupService _CreateService(
        ITusStore store,
        FakeTimeProvider timeProvider,
        ITusExpiredUploadsCleanupGate? gate = null,
        bool enabled = true,
        ILogger<TusExpiredUploadsCleanupService>? logger = null,
        TusMetrics? metrics = null,
        params TusEndpointRegistration[] endpoints
    )
    {
        // No endpoint is declared unless a scenario names one, so no observer is ever resolved.
        var lifecycle = new TusUploadLifecycle(
            store,
            new TusEndpointRegistry(endpoints),
            new TusTenantScope(Options.Create(new TusTenantScopingOptions()), Substitute.For<IServiceProvider>()),
            Substitute.For<IOptionsMonitor<TusUploadEndpointOptions>>(),
            Substitute.For<IServiceScopeFactory>(),
            timeProvider,
            NullLogger<TusUploadLifecycle>.Instance
        );

        return new TusExpiredUploadsCleanupService(
            store,
            Options.Create(new TusExpiredUploadsCleanupOptions { Interval = _Interval, Enabled = enabled }),
            timeProvider,
            lifecycle,
            metrics ?? TusTestMetrics.Create(),
            logger ?? NullLogger<TusExpiredUploadsCleanupService>.Instance,
            gate
        );
    }

    [Fact]
    public async Task should_remove_through_the_call_that_names_each_upload_when_the_store_has_one()
    {
        // given - a store with both the lifecycle capability and tusdotnet's expiration
        var store = Substitute.For<ILifecycleTusStore>();
        var firstPass = new TaskCompletionSource();
        store
            .RemoveExpiredUploadsAsync(
                Arg.Any<Func<TusExpiredUpload, CancellationToken, ValueTask>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(2)
            .AndDoes(_ => firstPass.TrySetResult());
        using var service = _CreateService(store, new FakeTimeProvider());

        // when
        await service.StartAsync(AbortToken);
        await firstPass.Task.Bounded();
        await service.StopAsync(AbortToken);

        // then - the call that names no upload is never made, so nothing is removed unobserved
        await store.DidNotReceive().RemoveExpiredFilesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_count_what_a_pass_removed_and_time_the_pass()
    {
        // given - a store that removes two expired uploads on the first pass
        var store = Substitute.For<ILifecycleTusStore>();
        var firstPass = new TaskCompletionSource();
        store
            .RemoveExpiredUploadsAsync(
                Arg.Any<Func<TusExpiredUpload, CancellationToken, ValueTask>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(2)
            .AndDoes(_ => firstPass.TrySetResult());
        var metrics = TusTestMetrics.Create(out var meterFactory);
        using var capture = new TusMeterCapture(meterFactory);
        using var service = _CreateService(store, new FakeTimeProvider(), metrics: metrics);

        // when
        await service.StartAsync(AbortToken);
        await firstPass.Task.Bounded();
        await Eventually.UntilAsync(
            () => capture.Of(TusMetrics.CleanupDurationName).Count == 1,
            cancellationToken: AbortToken
        );
        await service.StopAsync(AbortToken);

        // then
        var removed = capture.Of(TusMetrics.UploadsRemovedName).Should().ContainSingle().Subject;
        removed.Value.Should().Be(2);
        removed.Tag(TusMetrics.TagReason).Should().Be(TusMetrics.ReasonExpired);
        capture
            .Of(TusMetrics.CleanupDurationName)
            .Single()
            .Tag(TusMetrics.TagResult)
            .Should()
            .Be(TusMetrics.ResultSuccess);
    }

    [Fact]
    public async Task should_time_a_failed_pass_as_a_failure()
    {
        // given
        var store = Substitute.For<ILifecycleTusStore>();
        var firstPass = new TaskCompletionSource();
        store
            .RemoveExpiredUploadsAsync(
                Arg.Any<Func<TusExpiredUpload, CancellationToken, ValueTask>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns<int>(_ =>
            {
                firstPass.TrySetResult();

                throw new InvalidOperationException("The store is down.");
            });
        var metrics = TusTestMetrics.Create(out var meterFactory);
        using var capture = new TusMeterCapture(meterFactory);
        using var service = _CreateService(store, new FakeTimeProvider(), metrics: metrics);

        // when
        await service.StartAsync(AbortToken);
        await firstPass.Task.Bounded();
        await Eventually.UntilAsync(
            () => capture.Of(TusMetrics.CleanupDurationName).Count == 1,
            cancellationToken: AbortToken
        );
        await service.StopAsync(AbortToken);

        // then
        capture.Of(TusMetrics.UploadsRemovedName).Should().BeEmpty();
        capture
            .Of(TusMetrics.CleanupDurationName)
            .Single()
            .Tag(TusMetrics.TagResult)
            .Should()
            .Be(TusMetrics.ResultFailure);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_warn_once_at_start_when_observers_cannot_be_told_about_expired_uploads(bool observed)
    {
        // given - a store that removes expired uploads in one call that names none
        var store = Substitute.For<IExpiringTusStore>();
        var firstPass = new TaskCompletionSource();
        store.RemoveExpiredFilesAsync(Arg.Any<CancellationToken>()).Returns(0).AndDoes(_ => firstPass.TrySetResult());
        var endpoint = new TusEndpointRegistration(string.Empty);

        if (observed)
        {
            endpoint.Observers.Add(typeof(RecordingObserver));
        }

        var log = new CleanupLog();
        using var service = _CreateService(store, new FakeTimeProvider(), logger: log, endpoints: endpoint);

        // when
        await service.StartAsync(AbortToken);
        await firstPass.Task.Bounded();
        await service.StopAsync(AbortToken);

        // then - only an application that has an observer is told its observer misses these removals
        log.Events.Count(static id => id == 3311).Should().Be(observed ? 1 : 0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("acme")]
    public async Task should_tell_the_observer_before_removing_an_expired_upload(string? tenant)
    {
        // given - an expired unfinished upload on an observed endpoint
        var clock = new TimerSignalingFakeTimeProvider();
        var gate = new PausedCleanupGate();
        var observed = new ObserverLog();
        await using var host = await _StartFileSystemHostAsync(clock, gate, observed: observed);
        host.Tenant = tenant;
        var location = await host.CreateUploadAsync(uploadLength: 3, metadata: "filename Y2F0LnBuZw==");
        var fileId = TusEndpointTestHost.FileIdOf(location);
        await _Store(host).SetExpirationAsync(fileId, _LongAgo, AbortToken);

        // when
        gate.Resume();
        await clock.WhenTimersCreated(1).WaitAsync(AbortToken);

        // then - the observer was told who the upload belonged to, inside that tenant and with no request
        var call = observed.Removals.Should().ContainSingle().Which;
        call.Removal.FileId.Should().Be(fileId);
        call.Removal.Reason.Should().Be(TusUploadRemovalReason.Expired);
        call.Removal.OwnerKey.Should().Be(TusEndpointTestHost.DefaultUser);
        call.Removal.TenantId.Should().Be(tenant);
        call.Removal.Metadata.Should().ContainSingle().Which.Should().Be(KeyValuePair.Create("filename", "cat.png"));
        call.AmbientTenant.Should().Be(tenant);
        (await _Store(host).FileExistAsync(fileId, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_keep_an_expired_upload_until_the_observer_stops_throwing()
    {
        // given - two expired uploads, and an observer that cannot record a removal
        var clock = new TimerSignalingFakeTimeProvider();
        var gate = new PausedCleanupGate();
        var log = new CleanupLog();
        var observed = new ObserverLog { Failure = new InvalidOperationException("database is down") };
        await using var host = await _StartFileSystemHostAsync(clock, gate, log, observed: observed);
        var first = TusEndpointTestHost.FileIdOf(await host.CreateUploadAsync(uploadLength: 3));
        var second = TusEndpointTestHost.FileIdOf(await host.CreateUploadAsync(uploadLength: 3));
        await _Store(host).SetExpirationAsync(first, _LongAgo, AbortToken);
        await _Store(host).SetExpirationAsync(second, _LongAgo, AbortToken);

        // when - a pass runs
        gate.Resume();
        await clock.WhenTimersCreated(1).WaitAsync(AbortToken);

        // then - both were offered, so one upload's failure did not end the pass, and both are kept
        observed.Removals.Select(static call => call.Removal.FileId).Should().BeEquivalentTo([first, second]);
        (await _Store(host).FileExistAsync(first, AbortToken)).Should().BeTrue();
        (await _Store(host).FileExistAsync(second, AbortToken)).Should().BeTrue();
        log.Events.Should().Contain(3309);

        // when - the observer works again and the next pass runs
        observed.Failure = null;
        clock.Advance(_Interval);
        await log.Removed.WaitAsync(AbortToken);

        // then - each was offered a second time and removed
        observed.Removals.Should().HaveCount(4);
        (await _Store(host).FileExistAsync(first, AbortToken)).Should().BeFalse();
        (await _Store(host).FileExistAsync(second, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_remove_a_finished_upload_after_its_retention_and_tell_the_observer_first()
    {
        // given - an endpoint that keeps a finished upload for an hour, and two finished uploads
        var clock = new TimerSignalingFakeTimeProvider();
        var gate = new PausedCleanupGate();
        var observed = new ObserverLog();
        await using var host = await _StartFileSystemHostAsync(clock, gate, observed: observed, retention: _Retention);
        host.Tenant = "acme";
        var removed = TusEndpointTestHost.FileIdOf(await _UploadAsync(host));
        var kept = TusEndpointTestHost.FileIdOf(await _UploadAsync(host));
        var uploads = host.Services.GetRequiredService<ITusUploads>();

        // and the application kept one of them
        await (await uploads.FindUncheckedAsync(kept, AbortToken))!.KeepAsync(AbortToken);

        // when - the first pass runs after the hour
        clock.Advance(_Retention + TimeSpan.FromMinutes(1));
        gate.Resume();
        await clock.WhenTimersCreated(1).WaitAsync(AbortToken);

        // then - the observer was told about the other, in its tenant, while the application could still read it
        var call = observed.Removals.Should().ContainSingle().Which;
        call.Removal.FileId.Should().Be(removed);
        call.Removal.Reason.Should().Be(TusUploadRemovalReason.RetentionExpired);
        call.Removal.TenantId.Should().Be("acme");
        call.AmbientTenant.Should().Be("acme");
        call.FoundByTheApplication.Should().BeTrue();

        // and only that one is gone
        (await uploads.FindUncheckedAsync(removed, AbortToken)).Should().BeNull();
        (await uploads.FindUncheckedAsync(kept, AbortToken)).Should().NotBeNull();
    }

    [Fact]
    public async Task should_keep_a_finished_upload_whose_retention_has_not_passed()
    {
        // given
        var clock = new TimerSignalingFakeTimeProvider();
        var gate = new PausedCleanupGate();
        var observed = new ObserverLog();
        await using var host = await _StartFileSystemHostAsync(clock, gate, observed: observed, retention: _Retention);
        var fileId = TusEndpointTestHost.FileIdOf(await _UploadAsync(host));

        // when - a pass runs one minute before the hour is over
        clock.Advance(_Retention - TimeSpan.FromMinutes(1));
        gate.Resume();
        await clock.WhenTimersCreated(1).WaitAsync(AbortToken);

        // then
        observed.Removals.Should().BeEmpty();
        (await host.Services.GetRequiredService<ITusUploads>().FindUncheckedAsync(fileId, AbortToken))
            .Should()
            .NotBeNull();
    }

    [Fact]
    public async Task should_keep_a_finished_upload_past_its_retention_until_the_observer_stops_throwing()
    {
        // given
        var clock = new TimerSignalingFakeTimeProvider();
        var gate = new PausedCleanupGate();
        var log = new CleanupLog();
        var observed = new ObserverLog { Failure = new InvalidOperationException("database is down") };
        await using var host = await _StartFileSystemHostAsync(
            clock,
            gate,
            log,
            observed: observed,
            retention: _Retention
        );
        var fileId = TusEndpointTestHost.FileIdOf(await _UploadAsync(host));
        var uploads = host.Services.GetRequiredService<ITusUploads>();

        // when - a pass runs after the hour
        clock.Advance(_Retention + TimeSpan.FromMinutes(1));
        gate.Resume();
        await clock.WhenTimersCreated(1).WaitAsync(AbortToken);

        // then
        (await uploads.FindUncheckedAsync(fileId, AbortToken)).Should().NotBeNull();
        log.Events.Should().Contain(3309);

        // when - the observer works again and the next pass runs
        observed.Failure = null;
        clock.Advance(_Interval);
        await log.Removed.WaitAsync(AbortToken);

        // then
        (await uploads.FindUncheckedAsync(fileId, AbortToken)).Should().BeNull();
    }

    private static readonly TimeSpan _Retention = TimeSpan.FromHours(1);

    // The store judges expiry on the host's clock, a fake one that starts in 2000, so an instant before it is past.
    private static readonly DateTimeOffset _LongAgo = new(1999, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Creates an upload of three bytes, sends them, and returns its location.</summary>
    private static async Task<string> _UploadAsync(TusEndpointTestHost host)
    {
        var location = await host.CreateUploadAsync(uploadLength: 3);
        using var patch = await host.PatchAsync(location, [1, 2, 3], offset: 0);
        patch.StatusCode.Should().Be(HttpStatusCode.NoContent);

        return location;
    }

    [Fact]
    public async Task should_skip_the_pass_when_another_node_claimed_it()
    {
        // given
        var store = Substitute.For<IExpiringTusStore>();
        var gate = new _FakeGate(claims: false);

        var timeProvider = new FakeTimeProvider();
        using var service = _CreateService(store, timeProvider, gate);

        // when
        await service.StartAsync(AbortToken);
        await gate.Attempted.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await service.StopAsync(AbortToken);

        // then
        await store.DidNotReceive().RemoveExpiredFilesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_run_the_pass_and_hold_the_claim_for_most_of_the_interval_when_claimed()
    {
        // given
        var store = Substitute.For<IExpiringTusStore>();
        var firstPass = new TaskCompletionSource();
        store.RemoveExpiredFilesAsync(Arg.Any<CancellationToken>()).Returns(1).AndDoes(_ => firstPass.TrySetResult());
        var gate = new _FakeGate(claims: true);

        var timeProvider = new FakeTimeProvider();
        using var service = _CreateService(store, timeProvider, gate);

        // when
        await service.StartAsync(AbortToken);
        await firstPass.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await service.StopAsync(AbortToken);

        // then
        gate.HoldFor.Should().Be(_Interval - (_Interval / 10));
    }

    // A hand-written fake: the gate interface is internal, which NSubstitute's proxy assembly cannot see.
    private sealed class _FakeGate(bool claims) : ITusExpiredUploadsCleanupGate
    {
        private static readonly IAsyncDisposable _Claim = new _NoopClaim();

        public TaskCompletionSource Attempted { get; } = new();

        public TimeSpan? HoldFor { get; private set; }

        public Task<IAsyncDisposable?> TryClaimPassAsync(TimeSpan holdFor, CancellationToken cancellationToken)
        {
            HoldFor = holdFor;
            Attempted.TrySetResult();

            return Task.FromResult<IAsyncDisposable?>(claims ? _Claim : null);
        }

        private sealed class _NoopClaim : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Fact]
    public void should_resolve_without_a_gate_when_no_lock_provider_is_registered()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessTus(tus => tus.UseStore(Substitute.For<IExpiringTusStore>()));

        // when
        using var provider = services.BuildServiceProvider();

        // then
        provider.GetService<ITusExpiredUploadsCleanupGate>().Should().BeNull();
        provider
            .GetServices<Microsoft.Extensions.Hosting.IHostedService>()
            .Should()
            .ContainSingle(service => service is TusExpiredUploadsCleanupService);
    }

    [Theory]
    [InlineData(1L)] // 1 tick (< 1 ms, rejected by PeriodicTimer)
    [InlineData(60L * 24 * 60 * 60 * TimeSpan.TicksPerSecond)] // 60 days (> uint.MaxValue - 1 ms)
    public void should_reject_cleanup_intervals_outside_periodic_timer_range(long intervalTicks)
    {
        // given
        var validator = new TusExpiredUploadsCleanupOptionsValidator();
        var options = new TusExpiredUploadsCleanupOptions { Interval = TimeSpan.FromTicks(intervalTicks) };

        // when
        var result = validator.Validate(options);

        // then
        result.IsValid.Should().BeFalse();
        result
            .Errors.Should()
            .Contain(e =>
                string.Equals(
                    e.PropertyName,
                    nameof(TusExpiredUploadsCleanupOptions.Interval),
                    StringComparison.Ordinal
                )
            );
    }

    [Fact]
    public async Task should_end_without_a_pass_when_disabled()
    {
        // given
        var store = Substitute.For<IExpiringTusStore>();
        var timeProvider = new FakeTimeProvider();
        using var service = _CreateService(store, timeProvider, enabled: false);

        // when - the loop ends at once, so no interval has to pass
        await service.StartAsync(AbortToken);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then
        await store.DidNotReceive().RemoveExpiredFilesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_end_without_a_pass_when_the_store_cannot_expire_uploads()
    {
        // given - a store with no ITusExpirationStore, and a gate that would record a claim attempt
        var store = Substitute.For<ITusStore>();
        var gate = new _FakeGate(claims: true);
        var timeProvider = new FakeTimeProvider();
        using var service = _CreateService(store, timeProvider, gate);

        // when
        await service.StartAsync(AbortToken);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then - it never competed for the pass it could not run
        gate.HoldFor.Should().BeNull();
    }

    [Fact]
    public async Task should_run_a_cleanup_pass_immediately_at_startup()
    {
        // given
        var store = Substitute.For<IExpiringTusStore>();
        var firstPass = new TaskCompletionSource();
        store.RemoveExpiredFilesAsync(Arg.Any<CancellationToken>()).Returns(1).AndDoes(_ => firstPass.TrySetResult());

        var timeProvider = new FakeTimeProvider();
        using var service = _CreateService(store, timeProvider);

        // when - no time is advanced at all
        await service.StartAsync(AbortToken);
        await firstPass.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await service.StopAsync(AbortToken);

        // then - the startup pass ran without waiting for the first interval
        await store.Received().RemoveExpiredFilesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_remove_expired_uploads_each_interval()
    {
        // given - the startup pass satisfies call #1, so the interval loop is only proven by a
        // SECOND call that requires advancing fake time
        var store = Substitute.For<IExpiringTusStore>();
        var secondPass = new TaskCompletionSource();
        var calls = 0;
        store
            .RemoveExpiredFilesAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref calls) >= 2)
                {
                    secondPass.TrySetResult();
                }

                return 3;
            });

        var timeProvider = new TimerSignalingFakeTimeProvider();
        using var service = _CreateService(store, timeProvider);

        // when
        await service.StartAsync(AbortToken);
        await _AdvanceUntilAsync(timeProvider, secondPass.Task);
        await service.StopAsync(AbortToken);

        // then - startup pass + at least one interval-driven pass
        calls.Should().BeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task should_run_one_pass_when_the_clock_jumps_years_ahead()
    {
        // given - a service waiting out its first interval on a fake clock
        var store = Substitute.For<IExpiringTusStore>();
        var secondPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        store
            .RemoveExpiredFilesAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                switch (Interlocked.Increment(ref calls))
                {
                    case 2:
                        secondPass.TrySetResult();
                        break;
                    case 3:
                        thirdPass.TrySetResult();
                        break;
                }

                return 0;
            });
        var clock = new _TimerCountingTimeProvider();
        using var service = _CreateService(store, clock);
        await service.StartAsync(AbortToken);
        await clock.FirstTimer.Bounded();

        // when - the clock jumps ahead by many intervals at once, as a test host setting today's date does
        clock.Advance(TimeSpan.FromDays(365 * 25));

        // then - the intervals the jump passed over are not replayed one by one
        clock.Fired.Should().Be(1);
        await secondPass.Task.Bounded();

        // and the cadence continues from the new time
        await clock.SecondTimer.Bounded();
        clock.Advance(_Interval);
        await thirdPass.Task.Bounded();
        await service.StopAsync(AbortToken);
    }

    /// <summary>Counts how often the clock fires a timer, and signals when the first two are created.</summary>
    // create-timer: counts timer firings, which TimerSignalingFakeTimeProvider does not report.
    private sealed class _TimerCountingTimeProvider : FakeTimeProvider
    {
        private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _second = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _created;
        private int _fired;

        public Task FirstTimer => _first.Task;

        public Task SecondTimer => _second.Task;

        public int Fired => Volatile.Read(ref _fired);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(
                timerState =>
                {
                    Interlocked.Increment(ref _fired);
                    callback(timerState);
                },
                state,
                dueTime,
                period
            );
            (Interlocked.Increment(ref _created) == 1 ? _first : _second).TrySetResult();

            return timer;
        }
    }

    [Fact]
    public async Task should_keep_running_after_a_failed_pass()
    {
        // given - the first pass throws, the second succeeds
        var store = Substitute.For<IExpiringTusStore>();
        var secondPass = new TaskCompletionSource();
        var calls = 0;
        store
            .RemoveExpiredFilesAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                calls++;

                if (calls == 1)
                {
                    throw new InvalidOperationException("storage hiccup");
                }

                secondPass.TrySetResult();

                return 0;
            });

        var timeProvider = new TimerSignalingFakeTimeProvider();
        using var service = _CreateService(store, timeProvider);

        // when
        await service.StartAsync(AbortToken);
        await _AdvanceUntilAsync(timeProvider, secondPass.Task);
        await service.StopAsync(AbortToken);

        // then - the loop survived the failure
        calls.Should().BeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task should_keep_an_upload_completed_after_selection()
    {
        // given - an expired upload whose last bytes arrive between the pass selecting it and taking its lock
        var locks = new AfterSelectionLockProvider();
        var clock = new TimerSignalingFakeTimeProvider();
        var gate = new PausedCleanupGate();
        await using var host = await _StartFileSystemHostAsync(clock, gate, lockProvider: locks);
        byte[] content = [1, 2, 3];
        var location = await host.CreateUploadAsync(content.Length);
        var fileId = TusEndpointTestHost.FileIdOf(location);
        await _Store(host).SetExpirationAsync(fileId, DateTimeOffset.UnixEpoch, AbortToken);
        locks.AfterSelection = async id =>
        {
            await using var body = new MemoryStream(content);
            await _Store(host).AppendDataAsync(id, body, AbortToken);
        };

        // when
        gate.Resume();
        await clock.WhenTimersCreated(1).WaitAsync(AbortToken);

        // then - the finished upload is kept whole
        var upload = await host.Services.GetRequiredService<ITusUploads>().FindUncheckedAsync(fileId, AbortToken);
        upload.Should().NotBeNull();
        await using var stream = await upload!.OpenContentAsync(AbortToken);
        await using var output = new MemoryStream();
        await stream.CopyToAsync(output, AbortToken);
        output.ToArray().Should().Equal(content);
    }

    [Fact]
    public async Task should_keep_an_upload_refreshed_after_selection()
    {
        // given - an expired upload whose expiration moves ahead between selection and the lock
        var locks = new AfterSelectionLockProvider();
        var clock = new TimerSignalingFakeTimeProvider();
        var gate = new PausedCleanupGate();
        await using var host = await _StartFileSystemHostAsync(clock, gate, lockProvider: locks);
        var location = await host.CreateUploadAsync(uploadLength: 3);
        var fileId = TusEndpointTestHost.FileIdOf(location);
        await _Store(host).SetExpirationAsync(fileId, DateTimeOffset.UnixEpoch, AbortToken);
        locks.AfterSelection = id => _Store(host).SetExpirationAsync(id, DateTimeOffset.MaxValue, AbortToken);

        // when
        gate.Resume();
        await clock.WhenTimersCreated(1).WaitAsync(AbortToken);

        // then
        using var response = await host.HeadAsync(location);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await _Store(host).GetExpirationAsync(fileId, AbortToken)).Should().Be(DateTimeOffset.MaxValue);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(3L)]
    public async Task should_remove_an_expired_unfinished_upload(long? length)
    {
        // given - an upload with a declared or a deferred length, expired on the host's clock
        var clock = new TimerSignalingFakeTimeProvider();
        var gate = new PausedCleanupGate();
        await using var host = await _StartFileSystemHostAsync(clock, gate);
        var location = await host.CreateUploadAsync(length);
        var fileId = TusEndpointTestHost.FileIdOf(location);
        await _Store(host).SetExpirationAsync(fileId, _LongAgo, AbortToken);

        // when
        gate.Resume();
        await clock.WhenTimersCreated(1).WaitAsync(AbortToken);

        // then
        (await _Store(host).FileExistAsync(fileId, AbortToken)).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_share_the_endpoint_lock_and_retry_a_busy_upload(bool registerLockProvider)
    {
        // given - an expired upload whose lock a request holds, through the registered provider or the default one
        var provider = registerLockProvider ? new NamespacedLockProvider() : InMemoryFileLockProvider.Instance;
        var clock = new TimerSignalingFakeTimeProvider();
        var gate = new PausedCleanupGate();
        var log = new CleanupLog();
        await using var host = await _StartFileSystemHostAsync(
            clock,
            gate,
            log,
            registerLockProvider ? provider : null
        );
        var location = await host.CreateUploadAsync(uploadLength: 3);
        var fileId = TusEndpointTestHost.FileIdOf(location);
        var fileLock = await provider.AquireLock(fileId);
        (await fileLock.Lock()).Should().BeTrue();

        try
        {
            // the endpoint answers 423, so it takes the same lock
            using var response = await host.PatchAsync(location, [1, 2, 3], offset: 0);
            response.StatusCode.Should().Be(HttpStatusCode.Locked);
            await _Store(host).SetExpirationAsync(fileId, DateTimeOffset.UnixEpoch, AbortToken);

            // when - a pass runs while the lock is held
            gate.Resume();
            await clock.WhenTimersCreated(1).WaitAsync(AbortToken);

            // then - the upload is skipped
            (await _Store(host).FileExistAsync(fileId, AbortToken)).Should().BeTrue();
        }
        finally
        {
            await fileLock.ReleaseIfHeld();
        }

        // when, then - the next pass removes it
        clock.Advance(_Interval);
        await log.Removed.WaitAsync(AbortToken);
        (await _Store(host).FileExistAsync(fileId, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_skip_an_upload_removed_after_selection()
    {
        // given - an expired upload a request deletes between selection and the lock
        var locks = new AfterSelectionLockProvider();
        var clock = new TimerSignalingFakeTimeProvider();
        var gate = new PausedCleanupGate();
        var log = new CleanupLog();
        await using var host = await _StartFileSystemHostAsync(clock, gate, log, locks);
        var location = await host.CreateUploadAsync(uploadLength: 3);
        var fileId = TusEndpointTestHost.FileIdOf(location);
        await _Store(host).SetExpirationAsync(fileId, DateTimeOffset.UnixEpoch, AbortToken);
        locks.AfterSelection = id => _Store(host).DeleteFileAsync(id, AbortToken);

        // when
        gate.Resume();
        await clock.WhenTimersCreated(1).WaitAsync(AbortToken);

        // then - the pass counted nothing and failed nothing
        (await _Store(host).FileExistAsync(fileId, AbortToken)).Should().BeFalse();
        log.Removed.IsCompleted.Should().BeFalse();
        log.Failure.Should().BeNull();
    }

    [Fact]
    public async Task should_release_the_upload_lock_when_the_observer_fails()
    {
        // given - an expired upload, and an observer that cannot record a removal
        var clock = new TimerSignalingFakeTimeProvider();
        var gate = new PausedCleanupGate();
        var observed = new ObserverLog { Failure = new InvalidOperationException("database is down") };
        await using var host = await _StartFileSystemHostAsync(clock, gate, observed: observed);
        var location = await host.CreateUploadAsync(uploadLength: 3);
        var fileId = TusEndpointTestHost.FileIdOf(location);
        await _Store(host).SetExpirationAsync(fileId, DateTimeOffset.UnixEpoch, AbortToken);

        // when - a pass offers the upload and the observer throws
        gate.Resume();
        await clock.WhenTimersCreated(1).WaitAsync(AbortToken);
        observed.Removals.Should().ContainSingle();

        // then - a request can write to the upload again, so the pass released its lock
        await _Store(host).SetExpirationAsync(fileId, DateTimeOffset.MaxValue, AbortToken);
        using var response = await host.PatchAsync(location, [1, 2, 3], offset: 0);
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    private static TusFileSystemStore _Store(TusEndpointTestHost host) =>
        host.Services.GetRequiredService<TusFileSystemStore>();

    private static Task<TusEndpointTestHost> _StartFileSystemHostAsync(
        TimerSignalingFakeTimeProvider clock,
        PausedCleanupGate gate,
        CleanupLog? log = null,
        ITusFileLockProvider? lockProvider = null,
        ObserverLog? observed = null,
        TimeSpan? retention = null
    )
    {
        // The host hands its temporary directory only to the store it creates, which this host replaces with the
        // file-system store an application selects through UseFileSystem.
        string? root = null;

        return TusEndpointTestHost.StartAsync(
            new TusEndpointTestHostSetup
            {
                CreateStore = directory =>
                {
                    root = directory;

                    return new TusDiskStore(directory);
                },
                RegisterCurrentTenant = observed is not null,
                ConfigureTus = (tus, _) =>
                {
                    var endpoint = tus.UseFileSystem(options => options.BaseDirectoryPath = root!)
                        .AddUploadEndpoint(options =>
                        {
                            options.MaxSize = TusEndpointTestHost.DefaultMaxSize;
                            options.FinishedUploadRetention = retention;
                        });

                    if (observed is not null)
                    {
                        endpoint.ObserveWith<RecordingObserver>();
                    }
                },
                ConfigureServices = services =>
                {
                    if (observed is not null)
                    {
                        services.AddSingleton(observed);
                    }

                    services.AddSingleton<TimeProvider>(clock);
                    services.AddSingleton<ITusExpiredUploadsCleanupGate>(gate);

                    if (log is not null)
                    {
                        services.AddSingleton<ILogger<TusExpiredUploadsCleanupService>>(log);
                    }

                    if (lockProvider is not null)
                    {
                        services.AddSingleton(lockProvider);
                    }
                },
            },
            AbortToken
        );
    }

    private sealed class PausedCleanupGate : ITusExpiredUploadsCleanupGate
    {
        private static readonly IAsyncDisposable _Claim = new _NoopClaim();
        private readonly TaskCompletionSource<IAsyncDisposable?> _resume = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public void Resume() => _resume.SetResult(_Claim);

        public Task<IAsyncDisposable?> TryClaimPassAsync(TimeSpan holdFor, CancellationToken cancellationToken) =>
            _resume.Task.WaitAsync(cancellationToken);

        private sealed class _NoopClaim : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// The default upload lock, which runs <see cref="AfterSelection"/> once, when the pass asks for the lock of
    /// the upload it selected: the instant a request could change the upload before the pass checks it again.
    /// </summary>
    private sealed class AfterSelectionLockProvider : ITusFileLockProvider
    {
        private int _fired;

        public Func<string, Task>? AfterSelection { get; set; }

        public async Task<ITusFileLock> AquireLock(string fileId)
        {
            if (AfterSelection is { } action && Interlocked.Exchange(ref _fired, 1) == 0)
            {
                await action(fileId);
            }

            return await InMemoryFileLockProvider.Instance.AquireLock(fileId);
        }
    }

    private sealed class NamespacedLockProvider : ITusFileLockProvider
    {
        // A distinct key makes a mistaken fallback to the default provider observable.
        public Task<ITusFileLock> AquireLock(string fileId) =>
            InMemoryFileLockProvider.Instance.AquireLock($"test-{fileId}");
    }

    private sealed class CleanupLog : ILogger<TusExpiredUploadsCleanupService>
    {
        private readonly TaskCompletionSource _removed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly System.Collections.Concurrent.ConcurrentQueue<int> _events = new();

        public Task Removed => _removed.Task;

        /// <summary>The id of every event logged so far.</summary>
        public IReadOnlyList<int> Events => [.. _events];

        public Exception? Failure { get; private set; }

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
            _events.Enqueue(eventId.Id);

            if (eventId.Id == 3260)
            {
                _removed.TrySetResult();
            }

            if (logLevel == LogLevel.Error)
            {
                Failure = exception;
            }
        }
    }
}
