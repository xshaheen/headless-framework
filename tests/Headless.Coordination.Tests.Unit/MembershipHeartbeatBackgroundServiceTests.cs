// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class MembershipHeartbeatBackgroundServiceTests : TestBase
{
    [Fact]
    public async Task should_fault_after_five_registration_attempts_by_default()
    {
        // given
        var store = new FakeMembershipStore { ThrowOnRegister = true };
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var (sut, _, _) = _CreateSut(store, timeProvider: timeProvider);
        using var serviceLifetime = sut;

        // when
        await sut.StartAsync(AbortToken);
        await _AdvanceRegistrationRetriesAsync(timeProvider);

        // then
        var act = () => sut.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("registration unavailable");
        store.AllocateIncarnationCalls.Should().Be(5);
    }

    [Fact]
    public async Task should_stop_membership_loop_without_faulting_host_when_registration_fails_and_configured()
    {
        // given
        var store = new FakeMembershipStore { ThrowOnRegister = true };
        var options = new CoordinationOptions { MembershipLostBehavior = MembershipLostBehavior.StopMembershipOnly };
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var (sut, _, membership) = _CreateSut(store, options, timeProvider);
        using var serviceLifetime = sut;

        // when
        await sut.StartAsync(AbortToken);
        await _AdvanceRegistrationRetriesAsync(timeProvider);
        await sut.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then
        store.AllocateIncarnationCalls.Should().Be(5);
        membership.Identity.Should().BeNull();
    }

    [Fact]
    public async Task should_stop_registering_and_log_once_when_membership_is_lost_between_registration_attempts()
    {
        // given: the first attempt fails on a store error, then another caller registers and the node fences itself
        // before the retry fires
        var store = new FakeMembershipStore { FailingRegistrations = 1 };
        var timeProvider = new TimerSignalingFakeTimeProvider();
        using var logs = new RecordingLoggerProvider();
        var logger = logs.CreateLogger<MembershipHeartbeatBackgroundService>();
        var (sut, _, membership) = _CreateSut(store, timeProvider: timeProvider, logger: logger);
        using var serviceLifetime = sut;
        await sut.StartAsync(AbortToken);
        var retryDelay = await timeProvider.WaitForTimerAsync(AbortToken);
        var identity = await membership.RegisterAsync(AbortToken);
        // The registration also releases the beat loop, and its first beat renews the lease. Reject the next beat to
        // lose membership before the retry fires.
        await sut.WaitForCycleAsync(1, AbortToken).Bounded();
        store.HeartbeatAccepted = false;
        (await membership.HeartbeatAsync(AbortToken)).Should().BeFalse();
        identity.Should().NotBe(default(NodeIdentity));
        var allocationsBeforeRetry = store.AllocateIncarnationCalls;

        // when
        timeProvider.Advance(retryDelay);
        await sut.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then: the retry made no further attempt, warned for no refusal, and reported the loss once
        store.AllocateIncarnationCalls.Should().Be(allocationsBeforeRetry);
        logs.Entries.Should().ContainSingle(e => e.EventId.Name == "MembershipRegistrationRetry");
        logs.Entries.Should()
            .ContainSingle(e =>
                e.EventId.Name == "MembershipRegistrationRefusedAfterLoss" && e.Level == LogLevel.Critical
            );
        membership.Identity.Should().BeNull();
    }

    [Fact]
    public async Task should_not_read_liveness_when_local_heartbeat_is_rejected()
    {
        // given
        var store = new FakeMembershipStore { HeartbeatAccepted = false };
        var (sut, _, membership) = _CreateSut(store);
        await membership.RegisterAsync(AbortToken);
        var remote = new NodeIdentity(new NodeId("remote"), new NodeIncarnation(1));
        store.EnqueueSnapshot(
            new NodeLivenessSnapshot(
                remote,
                NodeLivenessState.Alive,
                null,
                new Dictionary<string, string>(StringComparer.Ordinal),
                DateTimeOffset.UnixEpoch
            )
        );

        // when
        await sut.RunOnceAsync(AbortToken);

        // then
        store.Heartbeats.Should().ContainSingle();
        membership.Identity.Should().BeNull();
        store.ReadLivenessCalls.Should().Be(0);
    }

    [Fact]
    public async Task should_self_fence_after_heartbeat_failures_reach_the_dead_threshold()
    {
        var options = new CoordinationOptions
        {
            HeartbeatInterval = TimeSpan.FromSeconds(1),
            SuspicionThreshold = TimeSpan.FromSeconds(2),
            DeadThreshold = TimeSpan.FromSeconds(3),
            SelfFenceMargin = TimeSpan.Zero,
        };
        var store = new FakeMembershipStore { ThrowOnHeartbeat = true };
        var (sut, timeProvider, membership) = _CreateSut(store, options);
        await membership.RegisterAsync(AbortToken);

        await sut.RunOnceAsync(AbortToken);
        membership.Identity.Should().NotBeNull();

        timeProvider.Advance(options.DeadThreshold);
        await sut.RunOnceAsync(AbortToken);

        membership.Identity.Should().BeNull();
        membership.LocalMembershipLostToken.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task should_reset_the_self_fence_budget_when_a_heartbeat_succeeds()
    {
        var options = new CoordinationOptions
        {
            HeartbeatInterval = TimeSpan.FromSeconds(1),
            SuspicionThreshold = TimeSpan.FromSeconds(2),
            DeadThreshold = TimeSpan.FromSeconds(3),
            SelfFenceMargin = TimeSpan.Zero,
        };
        var store = new FakeMembershipStore { ThrowOnHeartbeat = true };
        var (sut, timeProvider, membership) = _CreateSut(store, options);
        await membership.RegisterAsync(AbortToken);

        // Fail once inside the budget, then recover: the accepted heartbeat must reset the deadline.
        await sut.RunOnceAsync(AbortToken);
        timeProvider.Advance(TimeSpan.FromSeconds(2));
        store.ThrowOnHeartbeat = false;
        await sut.RunOnceAsync(AbortToken);

        // Without the reset-on-success write this failure lands 4s after register (> DeadThreshold) and fences.
        store.ThrowOnHeartbeat = true;
        timeProvider.Advance(TimeSpan.FromSeconds(2));
        await sut.RunOnceAsync(AbortToken);

        membership.Identity.Should().NotBeNull();
        membership.LocalMembershipLostToken.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task should_measure_the_self_fence_from_before_a_slow_but_successful_beat()
    {
        // The store stamps LastBeat mid-call and peers classify Dead from LastBeat + DeadThreshold. Anchoring
        // the local fence to the beat's RETURN grants this node overhang equal to the call's latency — a slow
        // 2s success used to reset the full 3s budget, letting the node keep ownership-sensitive work running
        // while peers already reclaimed it. The fence must be measured from BEFORE the call.
        var options = new CoordinationOptions
        {
            HeartbeatInterval = TimeSpan.FromSeconds(1),
            SuspicionThreshold = TimeSpan.FromSeconds(2),
            DeadThreshold = TimeSpan.FromSeconds(3),
            SelfFenceMargin = TimeSpan.Zero,
        };
        var store = new FakeMembershipStore { BlockOnHeartbeat = true };
        var (sut, timeProvider, membership) = _CreateSut(store, options);
        await membership.RegisterAsync(AbortToken);

        // Slow-but-successful beat: 2s in-call (inside the 3s budget), then accepted.
        var slowBeat = sut.RunOnceAsync(AbortToken);
        timeProvider.Advance(TimeSpan.FromSeconds(2));
        store.HeartbeatRelease.TrySetResult();
        await slowBeat.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // 1s later the PRE-CALL anchor is 3s old — the budget is spent even though the last success returned
        // only 1s ago. A return-anchored fence would still see 2s of budget here and keep the node alive.
        store.BlockOnHeartbeat = false;
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await sut.RunOnceAsync(AbortToken);

        membership.Identity.Should().BeNull();
        membership.LocalMembershipLostToken.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task should_self_fence_when_heartbeat_call_hangs_past_the_dead_threshold()
    {
        var options = new CoordinationOptions
        {
            HeartbeatInterval = TimeSpan.FromSeconds(1),
            SuspicionThreshold = TimeSpan.FromSeconds(2),
            DeadThreshold = TimeSpan.FromSeconds(3),
            SelfFenceMargin = TimeSpan.Zero,
        };
        var store = new FakeMembershipStore { BlockOnHeartbeat = true };
        var (sut, timeProvider, membership) = _CreateSut(store, options);
        await membership.RegisterAsync(AbortToken);

        var heartbeat = sut.RunOnceAsync(AbortToken);
        timeProvider.Advance(options.DeadThreshold);
        await heartbeat.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        store.HeartbeatRelease.TrySetResult();

        membership.Identity.Should().BeNull();
        membership.LocalMembershipLostToken.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task should_not_fail_stop_a_freshly_renewed_lease_when_the_beat_timeout_fires_late()
    {
        // given: a beat succeeds and renews the lease right before the fence deadline, and the per-beat timeout fires
        // as the renewal completes so WaitAsync surfaces OperationCanceledException after _lease was already renewed
        var options = new CoordinationOptions
        {
            HeartbeatInterval = TimeSpan.FromSeconds(1),
            SuspicionThreshold = TimeSpan.FromSeconds(2),
            DeadThreshold = TimeSpan.FromSeconds(3),
            SelfFenceMargin = TimeSpan.Zero,
            MembershipLostBehavior = MembershipLostBehavior.StopApplication,
        };
        var store = new FakeMembershipStore { BlockOnHeartbeat = true };
        var timeProvider = new AdvanceOnRenewalTimerTimeProvider();
        var (sut, _, membership) = _CreateSut(store, options, timeProvider);
        var identity = await membership.RegisterAsync(AbortToken);

        // Advance to 2s (1s left on the 3s budget), start the beat, then let it land at 2.5s (within budget).
        // When HeartbeatAsync re-arms the fence timer for the renewed lease (new deadline 5s), the hook advances the
        // clock by 0.5s to 3.0s so the old beat's timeoutCts fires before HeartbeatAsync's task returns to WaitAsync.
        timeProvider.Advance(TimeSpan.FromSeconds(2));
        var beat = sut.RunOnceAsync(AbortToken);
        await store.WaitForHeartbeatsAsync(1).Bounded();
        timeProvider.Advance(TimeSpan.FromSeconds(0.5));
        timeProvider.AdvanceOnNextChange(TimeSpan.FromSeconds(0.5));
        store.HeartbeatRelease.TrySetResult();

        // when
        await beat.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then: the renewed lease is untouched and the healthy host stays a member
        membership.Identity.Should().Be(identity);
        membership.LocalMembershipLostToken.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task should_not_self_fence_for_liveness_read_failures_while_heartbeats_succeed()
    {
        var options = new CoordinationOptions
        {
            HeartbeatInterval = TimeSpan.FromSeconds(1),
            SuspicionThreshold = TimeSpan.FromSeconds(2),
            DeadThreshold = TimeSpan.FromSeconds(3),
            SelfFenceMargin = TimeSpan.Zero,
        };
        var store = new FakeMembershipStore { ThrowOnRead = true };
        var (sut, timeProvider, membership) = _CreateSut(store, options);
        await membership.RegisterAsync(AbortToken);

        // Beat every interval for longer than DeadThreshold while every liveness read fails.
        for (var i = 0; i < 4; i++)
        {
            timeProvider.Advance(options.HeartbeatInterval);
            await sut.RunOnceAsync(AbortToken);
        }

        membership.Identity.Should().NotBeNull();
        membership.LocalMembershipLostToken.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task should_swallow_leave_failure_during_stop()
    {
        // given
        var store = new FakeMembershipStore { ThrowOnLeave = true };
        var (sut, _, membership) = _CreateSut(store);
        await membership.RegisterAsync(AbortToken);

        // when
        var act = () => sut.StopAsync(AbortToken);

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_bound_graceful_leave_during_stop()
    {
        // given
        var store = new FakeMembershipStore { BlockOnLeave = true };
        var (sut, timeProvider, membership) = _CreateSut(store);
        await membership.RegisterAsync(AbortToken);

        // when
        var stopTask = sut.StopAsync(AbortToken);

        // The leave budget's timer is created before the leave call reaches the store; advancing earlier would miss it.
        await store.LeaveEntered.Bounded();
        timeProvider.Advance(TimeSpan.FromSeconds(5));

        // then
        await stopTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        store.Leaves.Should().BeEmpty();
    }

    [Fact]
    public async Task should_retry_registration_on_the_real_clock_when_the_app_clock_never_advances()
    {
        // given
        var store = new FakeMembershipStore { FailingRegistrations = 1 };
        var (sut, _, membership) = _CreateSut(store, realTimeProvider: TimeProvider.System);
        using var serviceLifetime = sut;

        // when
        await sut.StartAsync(AbortToken);

        // then
        await membership.WaitForRegistrationAsync(AbortToken).Bounded();

        membership.Identity.Should().NotBeNull();
        store.AllocateIncarnationCalls.Should().Be(2);
        await sut.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_bound_graceful_leave_on_the_real_clock_when_the_app_clock_never_advances()
    {
        // given
        var store = new FakeMembershipStore { BlockOnLeave = true };
        var (sut, _, membership) = _CreateSut(store, realTimeProvider: TimeProvider.System);
        await membership.RegisterAsync(AbortToken);

        // when
        var stopTask = sut.StopAsync(AbortToken);

        // then
        await stopTask.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        store.Leaves.Should().BeEmpty();
    }

    [Fact]
    public async Task should_beat_during_a_slow_host_startup_and_not_fence()
    {
        // given: the Jobs startup gate registers in StartingAsync, then another service's StartingAsync runs longer
        // than DeadThreshold before any StartAsync. The loop must already be beating from that registration.
        var options = new CoordinationOptions
        {
            HeartbeatInterval = TimeSpan.FromSeconds(1),
            SuspicionThreshold = TimeSpan.FromSeconds(2),
            DeadThreshold = TimeSpan.FromSeconds(4),
            SelfFenceMargin = TimeSpan.FromSeconds(1),
            MembershipLostBehavior = MembershipLostBehavior.StopMembershipOnly,
        };
        var store = new FakeMembershipStore();
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var (sut, _, membership) = _CreateSut(store, options, timeProvider);
        using var serviceLifetime = sut;

        // when
        await sut.StartingAsync(AbortToken);
        await membership.RegisterAsync(AbortToken);

        // Advance one interval only once the loop has beaten and parked on its next delay. Moving the fake clock while
        // a starved loop has not parked yet would carry it past the fence deadline with no beat in between, which is
        // a fence the real loop would never see.
        for (var interval = 0; interval < 10; interval++)
        {
            await timeProvider.WaitForTimerAsync(options.HeartbeatInterval, AbortToken);
            timeProvider.Advance(options.HeartbeatInterval);
        }

        await timeProvider.WaitForTimerAsync(options.HeartbeatInterval, AbortToken);

        // then: 10s of startup, well past DeadThreshold, and the loop kept the node a member
        store.Heartbeats.Should().HaveCountGreaterThan(10);
        membership.Identity.Should().NotBeNull();
        membership.LocalMembershipLostToken.IsCancellationRequested.Should().BeFalse();
        await sut.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_not_register_from_the_loop_started_in_starting_async()
    {
        // given
        var store = new FakeMembershipStore();
        var (sut, timeProvider, membership) = _CreateSut(store);
        using var serviceLifetime = sut;

        // when
        await sut.StartingAsync(AbortToken);
        timeProvider.Advance(TimeSpan.FromMinutes(1));
        // real-wait: a negative check; a loop that does not register raises nothing to await
        await Task.Delay(50, AbortToken);

        // then: registration belongs to the startup gate or to StartAsync, never to the loop
        store.AllocateIncarnationCalls.Should().Be(0);
        membership.Identity.Should().BeNull();
        await sut.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_fail_startup_without_retrying_when_the_store_refuses_registration()
    {
        // given
        var store = new FakeMembershipStore { UpsertAccepted = false };
        var (sut, _, membership) = _CreateSut(store);
        using var serviceLifetime = sut;

        // when
        await sut.StartAsync(AbortToken);

        // then
        var act = () => sut.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await act.Should().ThrowAsync<MembershipRegistrationRejectedException>();
        store.AllocateIncarnationCalls.Should().Be(1);
        membership.Identity.Should().BeNull();
    }

    [Fact]
    public async Task should_not_register_a_second_incarnation_after_fencing_during_startup()
    {
        // given: registered in StartingAsync, then fenced before StartAsync runs
        var options = new CoordinationOptions
        {
            HeartbeatInterval = TimeSpan.FromSeconds(1),
            SuspicionThreshold = TimeSpan.FromSeconds(2),
            DeadThreshold = TimeSpan.FromSeconds(3),
            SelfFenceMargin = TimeSpan.Zero,
            MembershipLostBehavior = MembershipLostBehavior.StopMembershipOnly,
        };
        var store = new FakeMembershipStore { ThrowOnHeartbeat = true };
        var (sut, timeProvider, membership) = _CreateSut(store, options);
        using var serviceLifetime = sut;
        await sut.StartingAsync(AbortToken);
        await membership.RegisterAsync(AbortToken);
        timeProvider.Advance(options.DeadThreshold);
        await _WaitForCancellationAsync(membership.LocalMembershipLostToken);

        // when
        await sut.StartAsync(AbortToken);
        await sut.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then
        store.AllocateIncarnationCalls.Should().Be(1);
        membership.Identity.Should().BeNull();
    }

    [Fact]
    public async Task should_keep_beating_and_not_leave_until_drain_participants_complete()
    {
        // given
        var store = new FakeMembershipStore();
        var participant = new ControlledDrainParticipant();
        var options = new CoordinationOptions();
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var (sut, _, membership) = _CreateSut(store, options, timeProvider, participants: [participant]);
        using var serviceLifetime = sut;
        await sut.StartingAsync(AbortToken);
        await membership.RegisterAsync(AbortToken);
        await store.WaitForHeartbeatsAsync(1).Bounded();

        // when
        var stop = sut.StopAsync(AbortToken);
        await participant.Called.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        var beatsAtStop = store.Heartbeats.Count;
        await _AdvanceBeatsAsync(timeProvider, options.HeartbeatInterval, store, beatsAtStop + 3);

        // then: three more beats while draining, still a member, not left
        stop.IsCompleted.Should().BeFalse();
        store.Leaves.Should().BeEmpty();
        membership.Identity.Should().NotBeNull();

        participant.Complete();
        await stop.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        store.Leaves.Should().ContainSingle();
    }

    [Fact]
    public async Task should_keep_beating_through_stop_and_leave_in_stopped_when_the_host_calls_the_lifecycle_hooks()
    {
        // given
        var store = new FakeMembershipStore();
        var participant = new ControlledDrainParticipant();
        var options = new CoordinationOptions();
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var (sut, _, membership) = _CreateSut(store, options, timeProvider, participants: [participant]);
        using var serviceLifetime = sut;
        await sut.StartingAsync(AbortToken);
        await sut.StartAsync(AbortToken);
        await membership.RegisterAsync(AbortToken);
        await store.WaitForHeartbeatsAsync(1).Bounded();

        // when: the host's stop phase returns without waiting for any participant
        await sut.StoppingAsync(AbortToken);
        await sut.StopAsync(AbortToken).WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        var beatsAfterStop = store.Heartbeats.Count;
        await _AdvanceBeatsAsync(timeProvider, options.HeartbeatInterval, store, beatsAfterStop + 2);

        // then: still a member, and StoppedAsync is what waits for the drain
        store.Leaves.Should().BeEmpty();
        var stopped = sut.StoppedAsync(AbortToken);
        await participant.Called.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        stopped.IsCompleted.Should().BeFalse();

        participant.Complete();
        await stopped.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        store.Leaves.Should().ContainSingle();
        membership.Identity.Should().BeNull();
    }

    [Fact]
    public async Task should_leave_in_stopped_when_the_earlier_stop_phase_already_spent_the_host_token()
    {
        // given: a sequential stop whose earlier StopAsync calls used up the shutdown timeout
        var store = new FakeMembershipStore();
        var participant = new ControlledDrainParticipant();
        using var logs = new RecordingLoggerProvider();
        var logger = logs.CreateLogger<MembershipHeartbeatBackgroundService>();
        var (sut, _, membership) = _CreateSut(store, participants: [participant], logger: logger);
        using var serviceLifetime = sut;
        await sut.StartingAsync(AbortToken);
        await sut.StartAsync(AbortToken);
        await membership.RegisterAsync(AbortToken);
        await store.WaitForHeartbeatsAsync(1).Bounded();
        using var stopToken = new CancellationTokenSource();
        await sut.StoppingAsync(stopToken.Token);
        await sut.StopAsync(stopToken.Token).WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await stopToken.CancelAsync();

        // when
        await sut.StoppedAsync(stopToken.Token).WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then: the drain wait is cut short, and the leave still reaches the store on its own budget
        store.Leaves.Should().ContainSingle();
        membership.Identity.Should().BeNull();
        logs.Entries.Should().ContainSingle(e => e.EventId.Name == "DrainWaitCutShort");
    }

    [Fact]
    public async Task should_leave_and_log_when_the_stop_token_cuts_the_drain_wait_short()
    {
        // given: a participant that never drains and ignores the token
        var store = new FakeMembershipStore();
        var participant = new ControlledDrainParticipant { IgnoreCancellation = true };
        using var logs = new RecordingLoggerProvider();
        var logger = logs.CreateLogger<MembershipHeartbeatBackgroundService>();
        var (sut, _, membership) = _CreateSut(store, participants: [participant], logger: logger);
        using var serviceLifetime = sut;
        await membership.RegisterAsync(AbortToken);
        using var stopToken = new CancellationTokenSource();

        // when
        var stop = sut.StopAsync(stopToken.Token);
        await participant.Called.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await stopToken.CancelAsync();
        await stop.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then: the leave still reached the store although the host token was spent
        store.Leaves.Should().ContainSingle();
        logs.Entries.Should().ContainSingle(e => e.EventId.Name == "DrainWaitCutShort");
    }

    [Fact]
    public async Task should_leave_when_a_drain_participant_throws()
    {
        // given
        var store = new FakeMembershipStore();
        var failing = new ControlledDrainParticipant();
        var healthy = new ControlledDrainParticipant();
        using var logs = new RecordingLoggerProvider();
        var logger = logs.CreateLogger<MembershipHeartbeatBackgroundService>();
        var (sut, _, membership) = _CreateSut(store, participants: [failing, healthy], logger: logger);
        using var serviceLifetime = sut;
        await membership.RegisterAsync(AbortToken);

        // when
        var stop = sut.StopAsync(AbortToken);
        failing.Fail(new InvalidOperationException("drain failed"));
        await healthy.Called.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        store.Leaves.Should().BeEmpty("the healthy participant still holds the node");
        healthy.Complete();
        await stop.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then
        store.Leaves.Should().ContainSingle();
        logs.Entries.Should().ContainSingle(e => e.EventId.Name == "DrainParticipantFailed");
    }

    [Fact]
    public async Task should_leave_at_once_when_no_drain_participant_is_registered()
    {
        // given
        var store = new FakeMembershipStore();
        var (sut, _, membership) = _CreateSut(store);
        using var serviceLifetime = sut;
        await membership.RegisterAsync(AbortToken);

        // when
        await sut.StopAsync(AbortToken).WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then
        store.Leaves.Should().ContainSingle();
        membership.Identity.Should().BeNull();
    }

    [Fact]
    public async Task should_await_an_in_flight_heartbeat_loop_before_leaving_on_shutdown()
    {
        // given: the beat loop is actively inside a liveness read when lifecycle shutdown runs
        var store = new FakeMembershipStore { BlockOnRead = true };
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var (sut, _, membership) = _CreateSut(store, timeProvider: timeProvider);
        using var serviceLifetime = sut;
        await sut.StartingAsync(AbortToken);
        await sut.StartAsync(AbortToken);
        await membership.RegisterAsync(AbortToken);
        await store.ReadEntered.Bounded();

        // when: lifecycle stop reaches StoppedAsync while the loop's read is still in flight
        await sut.StoppingAsync(AbortToken);
        await sut.StopAsync(AbortToken).WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        var stopped = sut.StoppedAsync(AbortToken);
        await timeProvider.WaitForTimerAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then: neither LeaveAsync nor StoppedAsync completes while the in-flight loop is still running
        stopped.IsCompleted.Should().BeFalse();
        store.Leaves.Should().BeEmpty();

        store.ReadRelease.TrySetResult();
        await stopped.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        store.Leaves.Should().ContainSingle();
        store.LeaveObservedReadInFlight.Should().BeFalse();
        membership.Identity.Should().BeNull();
    }

    private static async Task _WaitForCancellationAsync(CancellationToken token)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = token.UnsafeRegister(
            static state => ((TaskCompletionSource)state!).TrySetResult(),
            cancelled
        );

        await cancelled.Task.Bounded();
    }

    private static (
        MembershipHeartbeatBackgroundService Sut,
        FakeTimeProvider TimeProvider,
        MembershipService Membership
    ) _CreateSut(
        FakeMembershipStore store,
        CoordinationOptions? options = null,
        FakeTimeProvider? timeProvider = null,
        TimeProvider? realTimeProvider = null,
        IReadOnlyList<INodeDrainParticipant>? participants = null,
        ILogger<MembershipHeartbeatBackgroundService>? logger = null
    )
    {
        var coordinationOptions = options ?? new CoordinationOptions();
        var source = new MembershipEventSource(NullLogger<MembershipEventSource>.Instance, new FakeTimeProvider());

        // The returned fake is the real-time clock the beats and the fence run on; the app clock stays frozen, so a
        // test that steps the fake proves the membership ignores the app clock.
        timeProvider ??= new FakeTimeProvider();
        var realTime = realTimeProvider ?? timeProvider;
        var membership = new MembershipService(
            store,
            new StaticNodeIdProvider(new NodeId("local")),
            coordinationOptions,
            source,
            new FakeTimeProvider(),
            realTime,
            new FakeHostApplicationLifetime(),
            NullLogger<MembershipService>.Instance
        );
        membership.EnableSelfFence();
        var sut = new MembershipHeartbeatBackgroundService(
            membership,
            source,
            coordinationOptions,
            realTime,
            participants ?? [],
            logger ?? NullLogger<MembershipHeartbeatBackgroundService>.Instance
        );

        return (sut, timeProvider, membership);
    }

    private static async Task _AdvanceRegistrationRetriesAsync(TimerSignalingFakeTimeProvider timeProvider)
    {
        // Wait for each retry timer to exist before advancing; background startup may be delayed on CI.
        for (var i = 0; i < 4; i++)
        {
            var delay = await timeProvider.WaitForTimerAsync(AbortToken);
            timeProvider.Advance(delay);
        }
    }

    /// <summary>
    /// Releases beats one at a time: each park is the loop waiting out one interval after a beat, so advancing once per
    /// park runs exactly one more beat and never moves the clock before the loop's timer exists.
    /// </summary>
    private static async Task _AdvanceBeatsAsync(
        TimerSignalingFakeTimeProvider timeProvider,
        TimeSpan interval,
        FakeMembershipStore store,
        int targetHeartbeats
    )
    {
        var beats = targetHeartbeats - store.Heartbeats.Count;

        for (var i = 0; i < beats; i++)
        {
            await timeProvider.WaitForTimerAsync(interval, AbortToken);
            timeProvider.Advance(interval);
        }

        await store.WaitForHeartbeatsAsync(targetHeartbeats).Bounded();
    }

    private sealed class ControlledDrainParticipant : INodeDrainParticipant
    {
        private readonly TaskCompletionSource _called = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IgnoreCancellation { get; init; }

        public Task Called => _called.Task;

        public void Complete() => _drained.TrySetResult();

        public void Fail(Exception exception) => _drained.TrySetException(exception);

        public Task WaitUntilDrainedAsync(CancellationToken cancellationToken)
        {
            _called.TrySetResult();

            return IgnoreCancellation ? _drained.Task : _drained.Task.WaitAsync(cancellationToken);
        }
    }

    // create-timer: intercepts ITimer.Change on fence re-arm to fire the beat timeout synchronously before HeartbeatAsync returns
    private sealed class AdvanceOnRenewalTimerTimeProvider : FakeTimeProvider
    {
        private TimeSpan? _pendingAdvance;

        public void AdvanceOnNextChange(TimeSpan delta) => _pendingAdvance = delta;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            return new InterceptingTimer(this, base.CreateTimer(callback, state, dueTime, period));
        }

        private void _OnTimerChanged()
        {
            if (_pendingAdvance is { } delta)
            {
                _pendingAdvance = null;
                Advance(delta);
            }
        }

        private sealed class InterceptingTimer(AdvanceOnRenewalTimerTimeProvider owner, ITimer inner) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                var result = inner.Change(dueTime, period);
                owner._OnTimerChanged();

                return result;
            }

            public void Dispose() => inner.Dispose();

            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }

    private sealed class StaticNodeIdProvider(NodeId nodeId) : INodeIdProvider
    {
        public ValueTask<NodeId> GetNodeIdAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            return ValueTask.FromResult(nodeId);
        }
    }
}
