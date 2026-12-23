// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>
/// <see cref="MembershipLostBehavior.Rejoin"/>: a node that lost its membership registers a higher incarnation in the
/// same process, while the lost incarnation, its token, and its fence stay dead.
/// </summary>
public sealed class MembershipRejoinTests : TestBase
{
    private static readonly NodeId _Node = new("local");
    private static readonly TimeSpan _HeartbeatInterval = TimeSpan.FromSeconds(0.5);
    private static readonly TimeSpan _DeadThreshold = TimeSpan.FromSeconds(3);

    // DeadThreshold minus the one-second margin.
    private static readonly TimeSpan _FenceBudget = TimeSpan.FromSeconds(2);

    [Fact]
    public async Task should_register_a_higher_incarnation_with_its_own_token_after_a_rejected_heartbeat()
    {
        // given
        await using var node = new Node();
        var first = await node.Membership.RegisterAsync(AbortToken);
        var firstToken = node.Membership.LocalMembershipLostToken;
        node.Store.HeartbeatAccepted = false;
        (await node.Membership.HeartbeatAsync(AbortToken)).Should().BeFalse();
        firstToken.IsCancellationRequested.Should().BeTrue();
        node.Membership.Identity.Should().BeNull();
        node.Membership.LocalMembershipLostToken.Should().Be(firstToken);
        node.RecoverStore();

        // when
        var second = await node.Membership.TryRejoinAsync(AbortToken);

        // then
        second.Should().Be(new NodeIdentity(_Node, new NodeIncarnation(2)));
        node.Membership.Identity.Should().Be(second);
        var secondToken = node.Membership.LocalMembershipLostToken;
        secondToken.IsCancellationRequested.Should().BeFalse();
        firstToken.IsCancellationRequested.Should().BeTrue();
        node.Lifetime.StopApplicationCalled.Should().BeFalse();

        // and: a late loss of the old incarnation cannot take the new one down
        await node.Membership.FailStopAsync(first);
        node.Membership.Identity.Should().Be(second);
        secondToken.IsCancellationRequested.Should().BeFalse();
        (await node.Membership.HeartbeatAsync(AbortToken)).Should().BeTrue();
        node.Store.Heartbeats[^1].Should().Be(second!.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_not_supersede_a_fenced_incarnation_before_its_dead_threshold(bool registerDirectly)
    {
        // given: the node fenced itself one margin before its peers may reclaim its work
        await using var node = new Node();
        node.Membership.EnableSelfFence();
        await node.Membership.RegisterAsync(AbortToken);
        var lost = node.Membership.LocalMembershipLostToken;
        node.Clock.Advance(_FenceBudget);
        await _WaitForCancellationAsync(lost);
        node.RecoverStore();

        // when
        var rejoin = registerDirectly
            ? node.Membership.RegisterAsync(AbortToken).AsTask()
            : _RejoinedAsync(node.Membership);
        await node.Clock.WaitForTimerAsync(_DeadThreshold - _FenceBudget, AbortToken);

        // then
        node.Store.AllocateIncarnationCalls.Should().Be(1);
        node.Clock.Advance(_DeadThreshold - _FenceBudget);
        (await rejoin.Bounded()).Incarnation.Should().Be(new NodeIncarnation(2));
    }

    [Theory]
    [InlineData(5, NodeLivenessState.Alive, false)]
    [InlineData(5, NodeLivenessState.Suspected, false)]
    [InlineData(5, NodeLivenessState.Dead, true)]
    [InlineData(1, NodeLivenessState.Alive, true)]
    public async Task should_rejoin_only_while_no_other_process_holds_the_node_id(
        long observedIncarnation,
        NodeLivenessState observedState,
        bool rejoins
    )
    {
        // given
        await using var node = new Node();
        await node.LoseByRejectionAsync();
        node.Store.EnqueueSnapshot(_Snapshot(observedIncarnation, observedState));

        // when
        var identity = await node.Membership.TryRejoinAsync(AbortToken);

        // then
        identity.HasValue.Should().Be(rejoins);
        node.Store.AllocateIncarnationCalls.Should().Be(rejoins ? 2 : 1);
    }

    [Fact]
    public async Task should_complete_the_registration_wait_at_once_only_while_registered()
    {
        // given
        await using var node = new Node();
        var beforeRegistration = node.Membership.WaitForRegistrationAsync(AbortToken).AsTask();
        beforeRegistration.IsCompleted.Should().BeFalse();

        // when
        var first = await node.Membership.RegisterAsync(AbortToken);

        // then
        (await beforeRegistration.Bounded()).Should().Be(first);
        node.Membership.WaitForRegistrationAsync(AbortToken).IsCompletedSuccessfully.Should().BeTrue();

        // and: a loss opens a new wait, which the rejoin completes with the new incarnation
        await node.LoseByRejectionAsync();
        var afterLoss = node.Membership.WaitForRegistrationAsync(AbortToken).AsTask();
        afterLoss.IsCompleted.Should().BeFalse();
        var second = await node.Membership.TryRejoinAsync(AbortToken);
        (await afterLoss.Bounded()).Should().Be(second!.Value);
    }

    [Fact]
    public async Task should_cancel_the_registration_wait()
    {
        // given
        await using var node = new Node();
        using var cts = new CancellationTokenSource();
        var wait = node.Membership.WaitForRegistrationAsync(cts.Token).AsTask();

        // when
        await cts.CancelAsync();

        // then
        var act = () => wait;
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData(MembershipLostBehavior.StopApplication)]
    [InlineData(MembershipLostBehavior.StopMembershipOnly)]
    public async Task should_fail_the_registration_wait_when_the_loss_is_final(MembershipLostBehavior behavior)
    {
        // given
        await using var node = new Node(behavior);
        await node.LoseByRejectionAsync();

        // when
        var act = async () => await node.Membership.WaitForRegistrationAsync(AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task should_publish_the_loss_and_stop_the_host_when_a_token_callback_throws()
    {
        // given
        await using var node = new Node(MembershipLostBehavior.StopApplication);
        var identity = await node.Membership.RegisterAsync(AbortToken);
        await using var registration = node.Membership.LocalMembershipLostToken.Register(static () =>
            throw new InvalidOperationException("observer failure")
        );

        // when
        await node.LoseByRejectionAsync();

        // then
        node.Events.GetEntries()
            .Select(static entry => entry.Event)
            .Should()
            .ContainSingle(e => e == new LocalMembershipLost(identity));
        node.Lifetime.StopApplicationCalled.Should().BeTrue();
    }

    [Fact]
    public async Task should_rejoin_and_beat_again_once_the_store_answers()
    {
        // given: a beating node whose store goes away for longer than its fence budget
        await using var node = new Node();
        await node.Service.StartingAsync(AbortToken);
        await node.Service.StartAsync(AbortToken);
        await node.Clock.WaitForTimerAsync(_HeartbeatInterval, AbortToken);
        var lost = node.Membership.LocalMembershipLostToken;
        node.Store.ThrowOnHeartbeat = true;
        node.Store.ThrowOnRegister = true;
        node.Clock.Advance(_FenceBudget);
        await _WaitForCancellationAsync(lost);

        // when: the first attempt still fails, and the store is back for the second, longer-delayed one
        node.Clock.Advance(await _NextBackoffAsync(node, nominalSeconds: 1));
        var secondDelay = await _NextBackoffAsync(node, nominalSeconds: 2);
        node.Store.AllocateIncarnationCalls.Should().Be(2);
        node.RecoverStore();
        var beats = node.Store.Heartbeats.Count;
        node.Clock.Advance(secondDelay);
        await node.Store.WaitForHeartbeatsAsync(beats + 1).Bounded();

        // then
        var rejoined = new NodeIdentity(_Node, new NodeIncarnation(2));
        node.Membership.Identity.Should().Be(rejoined);
        node.Store.Heartbeats[^1].Should().Be(rejoined);
        node.Lifetime.StopApplicationCalled.Should().BeFalse();
        node.Logs.Entries.Should().ContainSingle(e => e.EventId.Name == "MembershipRejoinFailed");
        node.Logs.Entries.Should().ContainSingle(e => e.EventId.Name == "MembershipRejoined");
        node.Service.ExecuteTask!.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task should_keep_waiting_while_another_process_holds_the_node_id()
    {
        // given: the first beat is refused because a second process registered with this node id
        await using var node = new Node();
        node.Store.HeartbeatAccepted = false;
        await node.Service.StartAsync(AbortToken);
        var firstDelay = await _NextBackoffAsync(node, nominalSeconds: 1);
        node.RecoverStore();
        node.Store.EnqueueSnapshot(_Snapshot(incarnation: 7, NodeLivenessState.Alive));

        // when
        node.Clock.Advance(firstDelay);
        var secondDelay = await _NextBackoffAsync(node, nominalSeconds: 2);

        // then: it registered nothing, and takes the node id back once the other process is gone
        node.Store.AllocateIncarnationCalls.Should().Be(1);
        node.Logs.Entries.Should().ContainSingle(e => e.EventId.Name == "MembershipRejoinBlocked");
        node.Clock.Advance(secondDelay);
        (await node.Membership.WaitForRegistrationAsync(AbortToken).AsTask().Bounded())
            .Incarnation.Should()
            .Be(new NodeIncarnation(2));
    }

    [Fact]
    public async Task should_not_rejoin_once_the_host_stops()
    {
        // given
        await using var node = new Node();
        node.Store.HeartbeatAccepted = false;
        await node.Service.StartingAsync(AbortToken);
        await node.Service.StartAsync(AbortToken);
        var delay = await _NextBackoffAsync(node, nominalSeconds: 1);
        node.RecoverStore();

        // when
        await node.Service.StoppingAsync(AbortToken);
        await node.Service.StopAsync(AbortToken);
        await node.Service.StoppedAsync(AbortToken);
        node.Clock.Advance(delay);

        // then
        await node.Service.ExecuteTask!.Bounded();
        node.Store.AllocateIncarnationCalls.Should().Be(1);
        node.Membership.Identity.Should().BeNull();
    }

    [Fact]
    public async Task should_leave_instead_of_rejoining_when_the_host_stops_during_the_registration()
    {
        // given: a rejoin that has reached the store
        await using var node = new Node();
        node.Store.HeartbeatAccepted = false;
        await node.Service.StartingAsync(AbortToken);
        await node.Service.StartAsync(AbortToken);
        var delay = await _NextBackoffAsync(node, nominalSeconds: 1);
        node.RecoverStore();
        node.Store.BlockOnAllocate = true;
        node.Clock.Advance(delay);
        await Eventually.UntilAsync(() => node.Store.AllocateIncarnationCalls == 2, cancellationToken: AbortToken);
        var registered = node.Membership.WaitForRegistrationAsync(AbortToken).AsTask();

        // when
        await node.Service.StoppingAsync(AbortToken);
        await node.Service.StopAsync(AbortToken);
        var stopped = node.Service.StoppedAsync(AbortToken);
        stopped.IsCompleted.Should().BeFalse("the stop waits for the registration to settle");
        node.Store.AllocateRelease.SetResult();
        await stopped.Bounded();

        // then: no worker was told to resume, and no incarnation is left alive in the store
        registered.IsCompleted.Should().BeFalse();
        node.Membership.Identity.Should().BeNull();
        node.Store.Leaves.Should().Equal(new NodeIdentity(_Node, new NodeIncarnation(2)));
    }

    [Fact]
    public async Task should_not_register_when_the_host_stops_while_the_fenced_incarnation_is_waited_out()
    {
        // given
        await using var node = new Node();
        node.Membership.EnableSelfFence();
        await node.Membership.RegisterAsync(AbortToken);
        var lost = node.Membership.LocalMembershipLostToken;
        node.Clock.Advance(_FenceBudget);
        await _WaitForCancellationAsync(lost);
        node.RecoverStore();
        var rejoin = node.Membership.RegisterAsync(AbortToken).AsTask();
        await node.Clock.WaitForTimerAsync(_DeadThreshold - _FenceBudget, AbortToken);

        // when
        node.Membership.StopRegistering();

        // then
        var act = async () => await rejoin.Bounded();
        await act.Should().ThrowAsync<OperationCanceledException>();
        node.Store.AllocateIncarnationCalls.Should().Be(1);
    }

    [Fact]
    public async Task should_not_register_before_the_lost_incarnation_was_told_to_stop()
    {
        // given: work of the lost incarnation that has not finished handling the loss
        await using var node = new Node();
        await node.Membership.RegisterAsync(AbortToken);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = node.Membership.LocalMembershipLostToken.Register(() =>
            release.Task.Wait(AbortToken)
        );
        node.Store.HeartbeatAccepted = false;
        var beat = node.Membership.HeartbeatAsync(AbortToken).AsTask();
        node.RecoverStore();

        // when
        var rejoin = node.Membership.RegisterAsync(AbortToken).AsTask();

        // then
        var lostTokenCancelled = node.Membership.LocalMembershipLostToken.IsCancellationRequested;
        var allocations = node.Store.AllocateIncarnationCalls;
        release.TrySetResult();
        (await rejoin.Bounded()).Incarnation.Should().Be(new NodeIncarnation(2));
        (await beat.Bounded()).Should().BeFalse();
        lostTokenCancelled.Should().BeTrue();
        allocations.Should().Be(1);
    }

    [Theory]
    [InlineData(MembershipLostBehavior.StopApplication, false)]
    [InlineData(MembershipLostBehavior.StopMembershipOnly, false)]
    [InlineData(MembershipLostBehavior.Rejoin, false)]
    [InlineData(MembershipLostBehavior.Rejoin, true)]
    public async Task should_leave_when_the_host_stops_during_the_first_registration(
        MembershipLostBehavior behavior,
        bool leaveFails
    )
    {
        // given
        await using var node = new Node(behavior);
        node.Store.BlockOnAllocate = true;
        node.Store.ThrowOnLeave = leaveFails;
        await node.Service.StartingAsync(AbortToken);
        await node.Service.StartAsync(AbortToken);
        await Eventually.UntilAsync(() => node.Store.AllocateIncarnationCalls == 1, cancellationToken: AbortToken);

        // when
        await node.Service.StoppingAsync(AbortToken);
        await node.Service.StopAsync(AbortToken);
        var stopped = node.Service.StoppedAsync(AbortToken);
        stopped.IsCompleted.Should().BeFalse("the stop waits for the registration to settle");
        node.Store.AllocateRelease.SetResult();
        await stopped.Bounded();

        // then: the node never became a member, and a leave the store refused is reported
        node.Membership.HasRegistered.Should().BeFalse();
        node.Store.LeaveEntered.IsCompleted.Should().BeTrue();
        node.Store.Leaves.Should().HaveCount(leaveFails ? 0 : 1);
        node.Logs.Entries.Where(e => string.Equals(e.EventId.Name, "LeaveOnShutdownFailed", StringComparison.Ordinal))
            .Should()
            .HaveCount(leaveFails ? 1 : 0);
    }

    [Fact]
    public async Task should_not_report_a_rejoin_when_another_caller_registers_after_the_startup_attempts()
    {
        // given: the startup attempts are spent, and the next one waits out its back-off
        await using var node = new Node();
        node.Store.FailingRegistrations = 5;
        await node.Service.StartAsync(AbortToken);
        await _SpendStartupAttemptsAsync(node);
        var delay = await _NextBackoffAsync(node, nominalSeconds: 1);

        // when
        await node.Membership.RegisterAsync(AbortToken);
        await node.Store.WaitForHeartbeatsAsync(1).Bounded();
        await node.Clock.WaitForTimerAsync(_HeartbeatInterval, AbortToken);
        node.Clock.Advance(delay);
        await node.Store.WaitForHeartbeatsAsync(2).Bounded();

        // then
        node.Logs.Entries.Should().NotContain(e => e.EventId.Name == "MembershipRejoined");
        node.Store.AllocateIncarnationCalls.Should().Be(6);
        node.Service.ExecuteTask!.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task should_keep_registering_past_the_startup_attempts_until_the_store_answers()
    {
        // given: the five startup attempts and the first one after them fail
        await using var node = new Node();
        node.Store.FailingRegistrations = 6;
        await node.Service.StartAsync(AbortToken);

        // when
        await _SpendStartupAttemptsAsync(node);
        node.Clock.Advance(await _NextBackoffAsync(node, nominalSeconds: 1));
        node.Clock.Advance(await _NextBackoffAsync(node, nominalSeconds: 2));

        // then
        await node.Membership.WaitForRegistrationAsync(AbortToken).AsTask().Bounded();
        node.Store.AllocateIncarnationCalls.Should().Be(7);
        node.Logs.Entries.Should().NotContain(e => e.EventId.Name == "MembershipRejoined", "nothing was lost");
        node.Service.ExecuteTask!.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task should_leave_a_loss_during_startup_registration_to_the_rejoin()
    {
        // given: the startup attempt fails, another caller registers, and the store refuses that node's first beat
        await using var node = new Node();
        node.Store.FailingRegistrations = 1;
        node.Store.HeartbeatAccepted = false;
        await node.Service.StartAsync(AbortToken);
        await node.Clock.WaitForTimerAsync(TimeSpan.FromMilliseconds(200), AbortToken);
        await node.Membership.RegisterAsync(AbortToken);
        var delay = await _NextBackoffAsync(node, nominalSeconds: 1);

        // when: the startup retry comes due while another process holds the node id and the store answers
        node.RecoverStore();
        node.Store.EnqueueSnapshot(_Snapshot(incarnation: 7, NodeLivenessState.Alive));
        node.Clock.Advance(TimeSpan.FromMilliseconds(200));
        node.Clock.Advance(delay);
        var secondDelay = await _NextBackoffAsync(node, nominalSeconds: 2);

        // then: the startup path registers nothing, so the other process keeps the node id
        node.Store.AllocateIncarnationCalls.Should().Be(2);
        node.Logs.Entries.Should().ContainSingle(e => e.EventId.Name == "MembershipRejoinBlocked");

        // and: the beat loop alone registers the next incarnation once that process is gone
        node.Clock.Advance(secondDelay);
        await node.Membership.WaitForRegistrationAsync(AbortToken).AsTask().Bounded();
        node.Store.AllocateIncarnationCalls.Should().Be(3);
        node.Logs.Entries.Should().ContainSingle(e => e.EventId.Name == "MembershipRegistrationRetry");
        node.Logs.Entries.Should().NotContain(e => e.EventId.Name == "MembershipRegistrationRefusedAfterLoss");
        node.Service.ExecuteTask!.IsCompleted.Should().BeFalse();
    }

    private static async Task _SpendStartupAttemptsAsync(Node node)
    {
        foreach (var delay in new[] { 200, 400, 800, 1600 })
        {
            await node.Clock.WaitForTimerAsync(TimeSpan.FromMilliseconds(delay), AbortToken);
            node.Clock.Advance(TimeSpan.FromMilliseconds(delay));
        }
    }

    // ReconnectBackoff jitters each delay: one second up to 1.25, and every later one down to three quarters.
    private static Task<TimeSpan> _NextBackoffAsync(Node node, int nominalSeconds)
    {
        var (from, to) = nominalSeconds == 1 ? (1d, 1.25d) : (nominalSeconds * 0.75, (double)nominalSeconds);

        return node.Clock.WaitForTimerAsync(
            due => due >= TimeSpan.FromSeconds(from) && due < TimeSpan.FromSeconds(to),
            AbortToken
        );
    }

    private static async Task<NodeIdentity> _RejoinedAsync(MembershipService membership)
    {
        return (await membership.TryRejoinAsync(AbortToken))!.Value;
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

    private static NodeLivenessSnapshot _Snapshot(long incarnation, NodeLivenessState state)
    {
        return new NodeLivenessSnapshot(
            new NodeIdentity(_Node, new NodeIncarnation(incarnation)),
            state,
            null,
            new Dictionary<string, string>(StringComparer.Ordinal),
            DateTimeOffset.UnixEpoch
        );
    }

    /// <summary>One process's membership and heartbeat service on a stepped real-time clock.</summary>
    private sealed class Node : IAsyncDisposable
    {
        public Node(MembershipLostBehavior behavior = MembershipLostBehavior.Rejoin)
        {
            var options = new CoordinationOptions
            {
                HeartbeatInterval = _HeartbeatInterval,
                SuspicionThreshold = TimeSpan.FromSeconds(1.5),
                DeadThreshold = _DeadThreshold,
                SelfFenceMargin = _DeadThreshold - _FenceBudget,
                MembershipLostBehavior = behavior,
            };
            Events = new MembershipEventSource(NullLogger<MembershipEventSource>.Instance, new FakeTimeProvider());
            Membership = new MembershipService(
                Store,
                new StaticNodeIdProvider(),
                options,
                Events,
                new FakeTimeProvider(),
                Clock,
                Lifetime,
                Logs.CreateLogger<MembershipService>()
            );
            Service = new MembershipHeartbeatBackgroundService(
                Membership,
                Events,
                options,
                Clock,
                [],
                Logs.CreateLogger<MembershipHeartbeatBackgroundService>()
            );
        }

        public FakeMembershipStore Store { get; } = new();

        public TimerSignalingFakeTimeProvider Clock { get; } = new();

        public FakeHostApplicationLifetime Lifetime { get; } = new();

        public RecordingLoggerProvider Logs { get; } = new();

        public MembershipEventSource Events { get; }

        public MembershipService Membership { get; }

        public MembershipHeartbeatBackgroundService Service { get; }

        /// <summary>Registers if needed, then loses the membership to a beat the store refuses.</summary>
        public async Task LoseByRejectionAsync()
        {
            await Membership.RegisterAsync(AbortToken);
            Store.HeartbeatAccepted = false;
            (await Membership.HeartbeatAsync(AbortToken)).Should().BeFalse();
            RecoverStore();
        }

        /// <summary>Lets the store answer again; the next incarnation it allocates is 2.</summary>
        public void RecoverStore()
        {
            Store.NextIncarnation = new NodeIncarnation(2);
            Store.HeartbeatAccepted = true;
            Store.ThrowOnHeartbeat = false;
            Store.ThrowOnRegister = false;
        }

        public async ValueTask DisposeAsync()
        {
            await Service.StopAsync(CancellationToken.None);
            Service.Dispose();
            Membership.Dispose();
            Logs.Dispose();
        }
    }

    private sealed class StaticNodeIdProvider : INodeIdProvider
    {
        public ValueTask<NodeId> GetNodeIdAsync(CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(_Node);
        }
    }
}
