// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tests;

public sealed class MembershipHeartbeatSignalTests : TestBase
{
    [Fact]
    public async Task should_increment_completed_cycles_and_wake_waiters_when_triggered()
    {
        // given
        var store = new FakeMembershipStore();
        var (sut, _, membership, _) = _CreateSut(store);
        using var lifetime = sut;
        await membership.RegisterAsync(AbortToken);

        sut.CompletedCycles.Should().Be(0);
        var waitTask = sut.WaitForNextCycleAsync(AbortToken);
        waitTask.IsCompleted.Should().BeFalse();

        // when
        var triggeredCycle = await sut.TriggerAsync(AbortToken);
        var observedCycle = await waitTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then
        triggeredCycle.Should().Be(1);
        observedCycle.Should().Be(1);
        sut.CompletedCycles.Should().Be(1);
        store.Heartbeats.Should().ContainSingle();
    }

    [Fact]
    public async Task should_return_immediately_when_target_cycle_already_completed()
    {
        // given
        var store = new FakeMembershipStore();
        var (sut, _, membership, _) = _CreateSut(store);
        using var lifetime = sut;
        await membership.RegisterAsync(AbortToken);
        await sut.TriggerAsync(AbortToken);
        await sut.TriggerAsync(AbortToken);

        // when
        var observed = await sut.WaitForCycleAsync(1, AbortToken);

        // then
        observed.Should().Be(2);
    }

    [Fact]
    public async Task should_reject_non_positive_target_cycle()
    {
        // given
        var store = new FakeMembershipStore();
        var (sut, _, _, _) = _CreateSut(store);
        using var lifetime = sut;

        // when
        var act = () => sut.WaitForCycleAsync(0, AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task should_cancel_wait_when_caller_token_fires()
    {
        // given
        var store = new FakeMembershipStore();
        var (sut, _, _, _) = _CreateSut(store);
        using var lifetime = sut;
        using var cts = new CancellationTokenSource();

        // when
        var act = async () =>
        {
            var waitTask = sut.WaitForNextCycleAsync(cts.Token);
            await cts.CancelAsync();
            await waitTask;
        };

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_publish_peer_departure_on_triggered_cycle_without_waiting_on_clock()
    {
        // given
        var store = new FakeMembershipStore();
        var (sut, _, membership, eventSource) = _CreateSut(store);
        using var lifetime = sut;
        var local = await membership.RegisterAsync(AbortToken);
        var peer = new NodeIdentity(new NodeId("peer-1"), new NodeIncarnation(1));

        store.EnqueueSnapshot(
            new NodeLivenessSnapshot(
                local,
                NodeLivenessState.Alive,
                null,
                new Dictionary<string, string>(StringComparer.Ordinal),
                DateTimeOffset.UnixEpoch
            ),
            new NodeLivenessSnapshot(
                peer,
                NodeLivenessState.Alive,
                null,
                new Dictionary<string, string>(StringComparer.Ordinal),
                DateTimeOffset.UnixEpoch
            )
        );
        await sut.TriggerAsync(AbortToken);

        // Peer leaves: next snapshot only contains local node.
        store.EnqueueSnapshot(
            new NodeLivenessSnapshot(
                local,
                NodeLivenessState.Alive,
                null,
                new Dictionary<string, string>(StringComparer.Ordinal),
                DateTimeOffset.UnixEpoch
            )
        );

        // when
        var cycle = await sut.TriggerAsync(AbortToken);

        // then
        cycle.Should().Be(2);
        eventSource.GetEntries().Select(e => e.Event).Should().ContainEquivalentOf(new NodeLeft(peer));
        membership.Identity.Should().Be(local);
    }

    [Fact]
    public async Task should_advance_completed_cycles_when_background_loop_ticks_on_fake_clock()
    {
        // given
        var options = new CoordinationOptions
        {
            HeartbeatInterval = TimeSpan.FromSeconds(5),
            SuspicionThreshold = TimeSpan.FromSeconds(15),
            DeadThreshold = TimeSpan.FromSeconds(30),
        };
        var store = new FakeMembershipStore();
        var (sut, timeProvider, membership, _) = _CreateSut(store, options);
        using var lifetime = sut;

        // when
        await sut.StartingAsync(AbortToken);
        await sut.StartAsync(AbortToken);

        // First cycle runs immediately after registration.
        var firstCycle = await sut.WaitForCycleAsync(1, AbortToken).WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // The loop reports a cycle before it creates the timer for the next one, and an advance made in between is lost.
        var secondWait = sut.WaitForNextCycleAsync(AbortToken);
        await timeProvider.WhenTimerCreated(options.HeartbeatInterval).Bounded();
        timeProvider.Advance(options.HeartbeatInterval);
        var secondCycle = await secondWait.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        await sut.StoppingAsync(AbortToken);
        await sut.StopAsync(AbortToken);
        await sut.StoppedAsync(AbortToken);

        // then
        firstCycle.Should().BeGreaterThanOrEqualTo(1);
        secondCycle.Should().BeGreaterThan(firstCycle);
        membership.Identity.Should().BeNull();
    }

    private static (
        MembershipHeartbeatBackgroundService Service,
        TimerSignalingFakeTimeProvider TimeProvider,
        MembershipService Membership,
        MembershipEventSource EventSource
    ) _CreateSut(FakeMembershipStore store, CoordinationOptions? options = null)
    {
        options ??= new CoordinationOptions();
        var timeProvider = new TimerSignalingFakeTimeProvider(new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero));
        var eventSource = new MembershipEventSource(NullLogger<MembershipEventSource>.Instance, timeProvider);
        var membership = new MembershipService(
            store,
            new FixedNodeIdProvider(new NodeId("local-node")),
            options,
            eventSource,
            timeProvider,
            timeProvider,
            new FakeHostApplicationLifetime(),
            NullLogger<MembershipService>.Instance
        );
        var service = new MembershipHeartbeatBackgroundService(
            membership,
            eventSource,
            options,
            timeProvider,
            [],
            NullLogger<MembershipHeartbeatBackgroundService>.Instance
        );

        return (service, timeProvider, membership, eventSource);
    }

    private sealed class FixedNodeIdProvider(NodeId nodeId) : INodeIdProvider
    {
        public ValueTask<NodeId> GetNodeIdAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(nodeId);
    }
}
