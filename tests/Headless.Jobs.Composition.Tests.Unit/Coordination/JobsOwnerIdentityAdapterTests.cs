// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Jobs;
using Headless.Jobs.Coordination;

namespace Tests.Coordination;

public sealed class JobsOwnerIdentityAdapterTests
{
    private static NodeIdentity _Identity(string node, long incarnation)
    {
        return new(new NodeId(node), new NodeIncarnation(incarnation));
    }

    [Fact]
    public void should_expose_the_cluster_qualified_owner_tag_when_registered()
    {
        var membership = new FakeNodeMembership { Identity = _Identity("node-a", 5) };
        var options = new SchedulerOptionsBuilder { NodeId = "machine-x" };
        var adapter = new JobsOwnerIdentityAdapter(membership, options);

        adapter.DisplayOwner.Should().Be("orders/node-a@5");
        adapter.TryGetStampOwner(out var owner).Should().BeTrue();
        owner.Should().Be("orders/node-a@5");
    }

    [Fact]
    public void should_refuse_stamp_and_fall_back_display_when_identity_null()
    {
        var membership = new FakeNodeMembership { Identity = null };
        var options = new SchedulerOptionsBuilder { NodeId = "machine-x" };
        var adapter = new JobsOwnerIdentityAdapter(membership, options);

        adapter.TryGetStampOwner(out var owner).Should().BeFalse();
        owner.Should().BeNull();

        // DisplayOwner must never throw on the logging/telemetry hot path; it returns the safe fallback.
        var display = adapter.DisplayOwner;
        display.Should().Be("machine-x");
    }

    [Fact]
    public void should_reflect_identity_transitions_without_caching_a_stale_owner()
    {
        var membership = new FakeNodeMembership { Identity = null };
        var options = new SchedulerOptionsBuilder { NodeId = "machine-x" };
        var adapter = new JobsOwnerIdentityAdapter(membership, options);

        adapter.TryGetStampOwner(out _).Should().BeFalse();

        membership.Identity = _Identity("node-a", 7);
        adapter.TryGetStampOwner(out var afterRegister).Should().BeTrue();
        afterRegister.Should().Be("orders/node-a@7");
        adapter.DisplayOwner.Should().Be("orders/node-a@7");

        membership.Identity = null;
        adapter.TryGetStampOwner(out _).Should().BeFalse();
        adapter.DisplayOwner.Should().Be("machine-x");
    }

    [Fact]
    public void should_surface_membership_lost_token_from_substrate()
    {
        using var cts = new CancellationTokenSource();
        var membership = new FakeNodeMembership { Identity = _Identity("node-a", 5), LostToken = cts.Token };
        var options = new SchedulerOptionsBuilder { NodeId = "machine-x" };
        var adapter = new JobsOwnerIdentityAdapter(membership, options);

        adapter.MembershipLostToken.IsCancellationRequested.Should().BeFalse();

        // On membership loss the token fires and the stamp gate closes.
        cts.Cancel();
        membership.Identity = null;

        adapter.MembershipLostToken.IsCancellationRequested.Should().BeTrue();
        adapter.TryGetStampOwner(out _).Should().BeFalse();
    }

    [Fact]
    public void default_owner_identity_uses_node_identifier_and_never_signals_loss()
    {
        var options = new SchedulerOptionsBuilder { NodeId = "machine-x" };
        var adapter = new DefaultJobsOwnerIdentity(options);

        adapter.DisplayOwner.Should().Be("machine-x");
        adapter.TryGetStampOwner(out var owner).Should().BeTrue();
        owner.Should().Be("machine-x");
        adapter.MembershipLostToken.Should().Be(CancellationToken.None);
        adapter.GetMembershipLostToken("machine-x").Should().Be(CancellationToken.None);
    }

    [Fact]
    public async Task default_owner_identity_always_holds_a_membership()
    {
        var adapter = new DefaultJobsOwnerIdentity(new SchedulerOptionsBuilder { NodeId = "machine-x" });

        (await adapter.WaitForMembershipAsync(CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public void should_give_a_claim_the_loss_token_of_the_incarnation_that_made_it()
    {
        using var current = new CancellationTokenSource();
        var membership = new FakeNodeMembership { Identity = _Identity("node-a", 6), LostToken = current.Token };
        var adapter = new JobsOwnerIdentityAdapter(membership, new SchedulerOptionsBuilder());

        adapter.GetMembershipLostToken("orders/node-a@6").Should().Be(current.Token);
        adapter.GetMembershipLostToken(claimOwner: null).Should().Be(current.Token);

        // The node lost incarnation 5 and rejoined as 6, so a run claimed as 5 is already lost.
        adapter.GetMembershipLostToken("orders/node-a@5").IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public void should_report_the_claim_lost_when_the_node_rejoins_while_its_token_is_read()
    {
        using var next = new CancellationTokenSource();
        var membership = new FakeNodeMembership { Identity = _Identity("node-a", 5), LostToken = next.Token };
        membership.OnLostTokenRead = () => membership.Identity = _Identity("node-a", 6);
        var adapter = new JobsOwnerIdentityAdapter(membership, new SchedulerOptionsBuilder());

        adapter.GetMembershipLostToken("orders/node-a@5").IsCancellationRequested.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_report_whether_the_node_can_hold_a_membership_again(bool rejoins)
    {
        var membership = new FakeNodeMembership { Identity = _Identity("node-a", 6), LostForGood = !rejoins };
        var adapter = new JobsOwnerIdentityAdapter(membership, new SchedulerOptionsBuilder());

        (await adapter.WaitForMembershipAsync(CancellationToken.None)).Should().Be(rejoins);
    }

    private sealed class FakeNodeMembership : INodeMembership
    {
        public NodeIdentity? Identity { get; set; }

        public string ClusterName => "orders";

        public CancellationToken LostToken { get; set; } = CancellationToken.None;

        public Action? OnLostTokenRead { get; set; }

        public bool LostForGood { get; init; }

        public CancellationToken LocalMembershipLostToken
        {
            get
            {
                OnLostTokenRead?.Invoke();

                return LostToken;
            }
        }

        public ValueTask<NodeIdentity> RegisterAsync(CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(Identity.GetValueOrDefault());
        }

        public ValueTask<NodeIdentity> WaitForRegistrationAsync(CancellationToken cancellationToken = default)
        {
            return LostForGood
                ? ValueTask.FromException<NodeIdentity>(new InvalidOperationException("membership lost"))
                : RegisterAsync(cancellationToken);
        }

        public ValueTask<bool> HeartbeatAsync(CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(true);
        }

        public ValueTask LeaveAsync(CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask<bool> IsAliveAsync(NodeIdentity identity, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(true);
        }

        public ValueTask<IReadOnlyList<NodeIdentity>> GetLiveNodesAsync(CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult<IReadOnlyList<NodeIdentity>>([]);
        }

        public ValueTask<IReadOnlyList<NodeLivenessSnapshot>> GetLivenessSnapshotAsync(
            CancellationToken cancellationToken = default
        )
        {
            return ValueTask.FromResult<IReadOnlyList<NodeLivenessSnapshot>>([]);
        }

        public async IAsyncEnumerable<NodeMembershipEvent> WatchAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default
        )
        {
            await Task.CompletedTask.ConfigureAwait(false);

            yield break;
        }
    }
}
