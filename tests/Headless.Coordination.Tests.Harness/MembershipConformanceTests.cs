// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public abstract class MembershipConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : ICoordinationFixture
{
    /// <summary>Gets the provider name the fixture's store reports in the cluster summary.</summary>
    protected abstract string ExpectedProviderName { get; }

    [Fact]
    public virtual void should_report_the_provider_name_in_the_cluster_summary()
    {
        // Resolving the summary reads options only, so no host, heartbeat, or schema is needed.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessCoordination(setup =>
        {
            fixture.ConfigureProvider(services, setup);
            setup.DisableMembershipHeartbeat();
        });
        using var provider = services.BuildServiceProvider();

        var summary = provider.GetRequiredService<CoordinationClusterSummary>();

        summary.ProviderName.Should().Be(ExpectedProviderName);
        summary.MembershipHeartbeatEnabled.Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_register_and_appear_in_live_set()
    {
        var cluster = _Cluster();
        await using var node = await fixture.CreateLongLivedNodeAsync(cluster, "node-a", AbortToken);

        var identity = await node.Membership.RegisterAsync(AbortToken);
        var live = await node.Membership.GetLiveNodesAsync(AbortToken);
        var snapshot = await node.Membership.GetLivenessSnapshotAsync(AbortToken);

        identity.NodeId.Value.Should().Be("node-a");
        node.Membership.Identity.Should().Be(identity);
        live.Should().Equal([identity]);
        snapshot.Should().ContainSingle(x => x.Identity == identity && x.State == NodeLivenessState.Alive);
    }

    [Fact]
    public virtual async Task should_register_a_node_at_the_maximum_cluster_name_and_node_id_lengths()
    {
        // Both key parts at their limits: SQL Server caps a clustered key at 900 bytes, and every membership row is
        // keyed by the cluster name and the node id together.
        var prefix = _Cluster();
        var cluster = prefix + new string('c', CoordinationOptions.ClusterNameMaxLength - prefix.Length);
        var nodeId = new string('n', NodeId.MaxLength);
        await using var node = await fixture.CreateLongLivedNodeAsync(cluster, nodeId, AbortToken);

        var identity = await node.Membership.RegisterAsync(AbortToken);
        var beat = await node.Membership.HeartbeatAsync(AbortToken);
        var snapshot = await node.Membership.GetLivenessSnapshotAsync(AbortToken);

        identity.NodeId.Value.Should().HaveLength(NodeId.MaxLength);
        beat.Should().BeTrue();
        snapshot.Should().ContainSingle(x => x.Identity == identity && x.State == NodeLivenessState.Alive);
    }

    [Fact]
    public virtual async Task should_keep_node_alive_after_heartbeat()
    {
        var cluster = _Cluster();
        await using var node = await fixture.CreateNodeAsync(cluster, "node-a", AbortToken);
        var identity = await node.Membership.RegisterAsync(AbortToken);

        // Stay below the suspicion threshold so the node is unambiguously still alive when we beat.
        // real-wait: the store's own clock ages the node (Redis TIME, PostgreSQL clock_timestamp, SQL Server SYSUTCDATETIME, SQLite now); no fake clock moves it
        await TimeProvider.System.Delay(CoordinationFixtureExtensions.SuspicionThreshold * 0.8, AbortToken);
        var accepted = await node.Membership.HeartbeatAsync(AbortToken);
        var live = await node.Membership.GetLiveNodesAsync(AbortToken);

        accepted.Should().BeTrue();
        live.Should().Equal([identity]);
    }

    [Fact]
    public virtual async Task should_report_the_last_heartbeat_in_the_snapshot()
    {
        // The beat is stamped by the store's clock, not the test's, so it is bracketed by two reads of that same clock.
        var cluster = _Cluster();
        await using var node = await fixture.CreateLongLivedNodeAsync(cluster, "node-a", AbortToken);
        var identity = await node.Membership.RegisterAsync(AbortToken);

        // real-wait: the store stamps each beat with its own clock (Redis TIME, PostgreSQL clock_timestamp, SQL Server SYSUTCDATETIME, SQLite now); a second beat must land later on it
        await TimeProvider.System.Delay(CoordinationFixtureExtensions.HeartbeatInterval, AbortToken);
        var before = await fixture.ReadStoreClockAsync(AbortToken);
        var firstAccepted = await node.Membership.HeartbeatAsync(AbortToken);
        var after = await fixture.ReadStoreClockAsync(AbortToken);
        var first = await node.Membership.GetLivenessSnapshotAsync(AbortToken);

        // real-wait: the store stamps each beat with its own clock (Redis TIME, PostgreSQL clock_timestamp, SQL Server SYSUTCDATETIME, SQLite now); a second beat must land later on it
        await TimeProvider.System.Delay(CoordinationFixtureExtensions.HeartbeatInterval, AbortToken);
        var secondAccepted = await node.Membership.HeartbeatAsync(AbortToken);
        var second = await node.Membership.GetLivenessSnapshotAsync(AbortToken);

        firstAccepted.Should().BeTrue();
        secondAccepted.Should().BeTrue();
        var firstBeat = first.Should().ContainSingle(x => x.Identity == identity).Which.LastHeartbeatAt;
        firstBeat.Should().BeOnOrAfter(before).And.BeOnOrBefore(after);
        second.Should().ContainSingle(x => x.Identity == identity).Which.LastHeartbeatAt.Should().BeAfter(firstBeat);
    }

    [Fact]
    public virtual async Task should_return_dead_snapshot_before_retention_prune()
    {
        var cluster = _Cluster();
        await using var node = await fixture.CreateNodeAsync(cluster, "node-a", AbortToken);
        var identity = await node.Membership.RegisterAsync(AbortToken);

        // real-wait: the store's own clock ages the node (Redis TIME, PostgreSQL clock_timestamp, SQL Server SYSUTCDATETIME, SQLite now); no fake clock moves it
        await TimeProvider.System.Delay(CoordinationFixtureExtensions.DeadButRetainedWait, AbortToken);

        var live = await node.Membership.GetLiveNodesAsync(AbortToken);
        var snapshot = await node.Membership.GetLivenessSnapshotAsync(AbortToken);

        live.Should().NotContain(identity);
        snapshot.Should().ContainSingle(x => x.Identity == identity && x.State == NodeLivenessState.Dead);
    }

    [Fact]
    public virtual async Task should_remove_from_live_set_on_graceful_leave()
    {
        var cluster = _Cluster();
        await using var node = await fixture.CreateLongLivedNodeAsync(cluster, "node-a", AbortToken);
        var identity = await node.Membership.RegisterAsync(AbortToken);

        await node.Membership.LeaveAsync(AbortToken);

        var live = await node.Membership.GetLiveNodesAsync(AbortToken);
        var snapshot = await node.Membership.GetLivenessSnapshotAsync(AbortToken);

        live.Should().NotContain(identity);
        snapshot.Should().ContainSingle(x => x.Identity == identity && x.State == NodeLivenessState.Dead);
    }

    [Fact]
    public virtual async Task should_allocate_unique_increasing_incarnations_for_same_node_id()
    {
        // Successive restarts of one node: each registration supersedes the previous one. The SPI promises strictly
        // increasing incarnations, not a dense sequence: Redis seeds them from its server clock so they keep rising
        // across a store reset. (Concurrent registrations of one node id are the duplicate-NodeId race, which the
        // store refuses; concurrent allocation is covered separately.)
        var cluster = _Cluster();
        var identities = new List<NodeIdentity>();

        for (var i = 0; i < 6; i++)
        {
            await using var node = await fixture.CreateNodeAsync(cluster, "node-a", AbortToken);
            identities.Add(await node.Membership.RegisterAsync(AbortToken));
        }

        identities.Select(x => x.NodeId.Value).Should().OnlyContain(x => x == "node-a");
        identities.Select(x => x.Incarnation.Value).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
    }

    [Fact]
    public virtual async Task should_allocate_distinct_incarnations_for_concurrent_allocations()
    {
        const int racers = 32;
        await using var node = await fixture.CreateNodeAsync(_Cluster(), "node-a", AbortToken);
        var store = node.Services.GetRequiredService<IMembershipStore>();
        using var start = new SemaphoreSlim(0, racers);

        // Every racer waits on one gate, so the first allocation of the new node races the rest instead of landing
        // alone ahead of them.
        var allocations = Enumerable
            .Range(0, racers)
            .Select(async _ =>
            {
                await start.WaitAsync(AbortToken).Bounded();

                return await store.AllocateIncarnationAsync(new NodeId("racer"), AbortToken);
            })
            .ToArray();
        start.Release(racers);

        var incarnations = await Task.WhenAll(allocations);

        incarnations.Should().HaveCount(racers).And.OnlyHaveUniqueItems(static x => x.Value);
        incarnations.Should().OnlyContain(static x => x.Value > 0);
    }

    [Fact]
    public virtual async Task should_refuse_upsert_for_a_superseded_incarnation_without_writing_liveness()
    {
        // A duplicate NodeId racing registration: the first process's incarnation is superseded before its
        // descriptor write lands, and the store must say so instead of silently dropping the write.
        await using var node = await fixture.CreateLongLivedNodeAsync(_Cluster(), "node-a", AbortToken);
        var store = node.Services.GetRequiredService<IMembershipStore>();
        var nodeId = new NodeId("duplicate");
        var superseded = new NodeIdentity(nodeId, await store.AllocateIncarnationAsync(nodeId, AbortToken));
        var current = new NodeIdentity(nodeId, await store.AllocateIncarnationAsync(nodeId, AbortToken));

        var supersededAccepted = await store.UpsertDescriptorAsync(_Descriptor(superseded), AbortToken);
        var currentAccepted = await store.UpsertDescriptorAsync(_Descriptor(current), AbortToken);

        supersededAccepted.Should().BeFalse();
        currentAccepted.Should().BeTrue();
        (await store.ReadNodeLivenessAsync(superseded, AbortToken)).Should().BeNull();
        (await store.ReadLiveNodesAsync(AbortToken)).Should().Equal([current]);
        (await store.ReadLivenessAsync(AbortToken)).Should().NotContain(x => x.Identity == superseded);
    }

    private static NodeDescriptor _Descriptor(NodeIdentity identity)
    {
        return new NodeDescriptor
        {
            Identity = identity,
            HostName = "conformance-host",
            Role = null,
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal),
        };
    }

    [Fact]
    public virtual async Task should_filter_operational_reads_to_current_generation()
    {
        var cluster = _Cluster();
        await using var first = await fixture.CreateNodeAsync(cluster, "node-a", AbortToken);
        var firstIdentity = await first.Membership.RegisterAsync(AbortToken);

        // real-wait: the store's own clock ages the node (Redis TIME, PostgreSQL clock_timestamp, SQL Server SYSUTCDATETIME, SQLite now); no fake clock moves it
        await TimeProvider.System.Delay(CoordinationFixtureExtensions.DeadButRetainedWait, AbortToken);

        await using var second = await fixture.CreateLongLivedNodeAsync(cluster, "node-a", AbortToken);
        var secondIdentity = await second.Membership.RegisterAsync(AbortToken);

        var live = await second.Membership.GetLiveNodesAsync(AbortToken);
        var snapshot = await second.Membership.GetLivenessSnapshotAsync(AbortToken);

        secondIdentity.Incarnation.Value.Should().BeGreaterThan(firstIdentity.Incarnation.Value);
        live.Should().Equal([secondIdentity]);
        snapshot.Should().ContainSingle(x => x.Identity == secondIdentity && x.State == NodeLivenessState.Alive);
        snapshot.Should().NotContain(x => x.Identity == firstIdentity);
    }

    [Fact]
    public virtual async Task should_reject_stale_and_impossible_heartbeats_with_generation_guard()
    {
        var cluster = _Cluster();
        await using var first = await fixture.CreateLongLivedNodeAsync(cluster, "node-a", AbortToken);
        var firstIdentity = await first.Membership.RegisterAsync(AbortToken);

        await using var second = await fixture.CreateLongLivedNodeAsync(cluster, "node-a", AbortToken);
        var secondIdentity = await second.Membership.RegisterAsync(AbortToken);
        var store = second.Services.GetRequiredService<IMembershipStore>();
        var impossibleIdentity = new NodeIdentity(
            secondIdentity.NodeId,
            new NodeIncarnation(secondIdentity.Incarnation.Value + 1)
        );

        var staleAccepted = await store.HeartbeatAsync(
            new MembershipHeartbeatRequest { Identity = firstIdentity },
            AbortToken
        );
        var impossibleAccepted = await store.HeartbeatAsync(
            new MembershipHeartbeatRequest { Identity = impossibleIdentity },
            AbortToken
        );
        var currentAccepted = await store.HeartbeatAsync(
            new MembershipHeartbeatRequest { Identity = secondIdentity },
            AbortToken
        );
        var live = await second.Membership.GetLiveNodesAsync(AbortToken);

        staleAccepted.Should().BeFalse();
        impossibleAccepted.Should().BeFalse();
        currentAccepted.Should().BeTrue();
        live.Should().Equal([secondIdentity]);
    }

    [Fact]
    public virtual async Task should_reject_heartbeat_for_dead_current_incarnation()
    {
        var cluster = _Cluster();
        await using var node = await fixture.CreateNodeAsync(cluster, "node-a", AbortToken);
        var identity = await node.Membership.RegisterAsync(AbortToken);
        var store = node.Services.GetRequiredService<IMembershipStore>();

        // real-wait: the store's own clock ages the node (Redis TIME, PostgreSQL clock_timestamp, SQL Server SYSUTCDATETIME, SQLite now); no fake clock moves it
        await TimeProvider.System.Delay(CoordinationFixtureExtensions.DeadButRetainedWait, AbortToken);

        (await store.HeartbeatAsync(new MembershipHeartbeatRequest { Identity = identity }, AbortToken))
            .Should()
            .BeFalse();
    }

    [Fact]
    public virtual async Task should_reject_heartbeat_after_graceful_leave()
    {
        var cluster = _Cluster();
        await using var node = await fixture.CreateNodeAsync(cluster, "node-a", AbortToken);
        var identity = await node.Membership.RegisterAsync(AbortToken);
        var store = node.Services.GetRequiredService<IMembershipStore>();
        await store.LeaveAsync(identity, AbortToken);

        (await store.HeartbeatAsync(new MembershipHeartbeatRequest { Identity = identity }, AbortToken))
            .Should()
            .BeFalse();
    }

    [Fact]
    public virtual async Task should_reject_heartbeat_after_current_incarnation_is_pruned()
    {
        var cluster = _Cluster();
        await using var node = await fixture.CreateShortRetentionNodeAsync(cluster, "node-a", AbortToken);
        var identity = await node.Membership.RegisterAsync(AbortToken);
        var store = node.Services.GetRequiredService<IMembershipStore>();

        // real-wait: the store's own clock ages the node (Redis TIME, PostgreSQL clock_timestamp, SQL Server SYSUTCDATETIME, SQLite now); no fake clock moves it
        await TimeProvider.System.Delay(CoordinationFixtureExtensions.AfterShortPruneWait, AbortToken);
        (await node.Membership.GetLivenessSnapshotAsync(AbortToken)).Should().BeEmpty();

        (await store.HeartbeatAsync(new MembershipHeartbeatRequest { Identity = identity }, AbortToken))
            .Should()
            .BeFalse();
    }

    [Fact]
    public virtual async Task should_reject_stale_heartbeat_after_retained_state_is_pruned()
    {
        var cluster = _Cluster();
        await using var first = await fixture.CreateShortRetentionNodeAsync(cluster, "node-a", AbortToken);
        var firstIdentity = await first.Membership.RegisterAsync(AbortToken);

        // real-wait: the store's own clock ages the node (Redis TIME, PostgreSQL clock_timestamp, SQL Server SYSUTCDATETIME, SQLite now); no fake clock moves it
        await TimeProvider.System.Delay(CoordinationFixtureExtensions.AfterShortPruneWait, AbortToken);
        (await first.Membership.GetLivenessSnapshotAsync(AbortToken)).Should().BeEmpty();

        // The successor must still be alive when the live set is read, so its thresholds are long.
        await using var second = await fixture.CreateLongLivedNodeAsync(cluster, "node-a", AbortToken);
        var secondIdentity = await second.Membership.RegisterAsync(AbortToken);
        var store = second.Services.GetRequiredService<IMembershipStore>();

        var staleAccepted = await store.HeartbeatAsync(
            new MembershipHeartbeatRequest { Identity = firstIdentity },
            AbortToken
        );
        var live = await second.Membership.GetLiveNodesAsync(AbortToken);

        secondIdentity.Incarnation.Value.Should().BeGreaterThan(firstIdentity.Incarnation.Value);
        staleAccepted.Should().BeFalse();
        live.Should().Equal([secondIdentity]);
    }

    [Fact]
    public virtual async Task should_isolate_generation_and_reads_by_cluster()
    {
        var firstCluster = _Cluster();
        var secondCluster = _Cluster();
        await using var first = await fixture.CreateLongLivedNodeAsync(firstCluster, "node-a", AbortToken);
        await using var second = await fixture.CreateLongLivedNodeAsync(secondCluster, "node-a", AbortToken);

        var firstIdentity = await first.Membership.RegisterAsync(AbortToken);
        var secondIdentity = await second.Membership.RegisterAsync(AbortToken);
        var firstLive = await first.Membership.GetLiveNodesAsync(AbortToken);
        var secondLive = await second.Membership.GetLiveNodesAsync(AbortToken);

        // The same node id in another cluster has its own generation, so registering there supersedes nothing here.
        var firstStillCurrent = await first.Membership.HeartbeatAsync(AbortToken);

        firstIdentity.NodeId.Should().Be(new NodeId("node-a"));
        secondIdentity.NodeId.Should().Be(new NodeId("node-a"));
        firstStillCurrent.Should().BeTrue();
        firstLive.Should().Equal([firstIdentity]);
        secondLive.Should().Equal([secondIdentity]);
    }

    [Fact]
    public virtual async Task should_publish_local_lost_event_when_incarnation_is_superseded()
    {
        var cluster = _Cluster();
        await using var first = await fixture.CreateNodeAsync(cluster, "node-a", AbortToken);
        var firstIdentity = await first.Membership.RegisterAsync(AbortToken);
        using var watcherCts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        watcherCts.CancelAfter(TimeSpan.FromSeconds(2));
        await using var watcher = first.Membership.WatchAsync(watcherCts.Token).GetAsyncEnumerator(watcherCts.Token);

        await using var second = await fixture.CreateNodeAsync(cluster, "node-a", AbortToken);
        _ = await second.Membership.RegisterAsync(AbortToken);

        var accepted = await first.Membership.HeartbeatAsync(AbortToken);
        var hasEvent = await watcher.MoveNextAsync();

        accepted.Should().BeFalse();
        hasEvent.Should().BeTrue();
        watcher.Current.Should().BeOfType<LocalMembershipLost>().Which.Identity.Should().Be(firstIdentity);
    }

    [Fact]
    public virtual async Task should_return_ordered_live_nodes()
    {
        var cluster = _Cluster();
        await using var nodeB = await fixture.CreateLongLivedNodeAsync(cluster, "node-b", AbortToken);
        await using var nodeA = await fixture.CreateLongLivedNodeAsync(cluster, "node-a", AbortToken);

        var identityB = await nodeB.Membership.RegisterAsync(AbortToken);
        var identityA = await nodeA.Membership.RegisterAsync(AbortToken);

        var live = await nodeB.Membership.GetLiveNodesAsync(AbortToken);

        live.Should().Equal([identityA, identityB]);
    }

    [Fact]
    public virtual async Task should_fail_stop_when_local_incarnation_is_superseded()
    {
        var cluster = _Cluster();
        await using var first = await fixture.CreateLongLivedNodeAsync(cluster, "node-a", AbortToken);
        var firstIdentity = await first.Membership.RegisterAsync(AbortToken);

        await using var second = await fixture.CreateLongLivedNodeAsync(cluster, "node-a", AbortToken);
        var secondIdentity = await second.Membership.RegisterAsync(AbortToken);

        var accepted = await first.Membership.HeartbeatAsync(AbortToken);
        var live = await second.Membership.GetLiveNodesAsync(AbortToken);

        secondIdentity.Incarnation.Value.Should().BeGreaterThan(firstIdentity.Incarnation.Value);
        accepted.Should().BeFalse();
        first.Membership.LocalMembershipLostToken.IsCancellationRequested.Should().BeTrue();
        live.Should().Equal([secondIdentity]);
    }

    [Fact]
    public virtual async Task should_register_a_higher_incarnation_after_a_loss_when_configured_to_rejoin()
    {
        var cluster = _Cluster();
        await using var node = await fixture.CreateNodeAsync(
            cluster,
            "node-a",
            MembershipLostBehavior.Rejoin,
            schema: null,
            CoordinationFixtureExtensions.UseLongThresholds,
            AbortToken
        );
        var lost = await node.Membership.RegisterAsync(AbortToken);
        var lostToken = node.Membership.LocalMembershipLostToken;

        await using var other = await fixture.CreateLongLivedNodeAsync(cluster, "node-a", AbortToken);
        var otherIdentity = await other.Membership.RegisterAsync(AbortToken);
        var accepted = await node.Membership.HeartbeatAsync(AbortToken);
        await other.Membership.LeaveAsync(AbortToken);

        var rejoined = await node.Membership.RegisterAsync(AbortToken);

        var store = node.Services.GetRequiredService<IMembershipStore>();
        var lostBeat = await store.HeartbeatAsync(new MembershipHeartbeatRequest { Identity = lost }, AbortToken);
        var live = await node.Membership.GetLiveNodesAsync(AbortToken);

        accepted.Should().BeFalse();
        lostToken.IsCancellationRequested.Should().BeTrue();
        rejoined.Incarnation.Value.Should().BeGreaterThan(otherIdentity.Incarnation.Value);
        node.Membership.Identity.Should().Be(rejoined);
        node.Membership.LocalMembershipLostToken.IsCancellationRequested.Should().BeFalse();
        node.Lifetime.StopApplicationCalled.Should().BeFalse();
        lostBeat.Should().BeFalse();
        live.Should().Equal([rejoined]);
    }

    [Fact]
    public virtual async Task should_stop_application_when_self_heartbeat_is_rejected()
    {
        var cluster = _Cluster();
        await using var first = await fixture.CreateNodeAsync(
            cluster,
            "node-a",
            MembershipLostBehavior.StopApplication,
            cancellationToken: AbortToken
        );
        var firstIdentity = await first.Membership.RegisterAsync(AbortToken);

        await using var second = await fixture.CreateNodeAsync(cluster, "node-a", AbortToken);
        var secondIdentity = await second.Membership.RegisterAsync(AbortToken);

        var accepted = await first.Membership.HeartbeatAsync(AbortToken);

        secondIdentity.Incarnation.Value.Should().BeGreaterThan(firstIdentity.Incarnation.Value);
        accepted.Should().BeFalse();
        first.Lifetime.StopApplicationCalled.Should().BeTrue();
    }

    [Fact]
    public virtual async Task should_not_evict_current_incarnation_when_prior_incarnation_leaves()
    {
        var cluster = _Cluster();
        await using var first = await fixture.CreateLongLivedNodeAsync(cluster, "node-a", AbortToken);
        var firstIdentity = await first.Membership.RegisterAsync(AbortToken);

        await using var second = await fixture.CreateLongLivedNodeAsync(cluster, "node-a", AbortToken);
        var secondIdentity = await second.Membership.RegisterAsync(AbortToken);

        // Leaving the superseded (prior) incarnation must not remove the current generation from the live set.
        var firstStore = first.Services.GetRequiredService<IMembershipStore>();
        await firstStore.LeaveAsync(firstIdentity, AbortToken);

        var live = await second.Membership.GetLiveNodesAsync(AbortToken);
        var snapshot = await second.Membership.GetLivenessSnapshotAsync(AbortToken);

        secondIdentity.Incarnation.Value.Should().BeGreaterThan(firstIdentity.Incarnation.Value);
        live.Should().Equal([secondIdentity]);
        snapshot.Should().ContainSingle(x => x.Identity == secondIdentity && x.State == NodeLivenessState.Alive);
    }

    [Fact]
    public virtual async Task should_treat_leave_of_a_never_registered_identity_as_a_no_op()
    {
        // IMembershipStore contract: leave "must be a no-op when the identity is already terminal, superseded,
        // or absent". The relational providers are UPDATE-only and always honored this; the Redis leave script
        // previously CREATED a member payload for an absent identity, retaining a phantom entry for the whole
        // RedisKnownNodeRetention window and pinning its generation mirror against cleanup.
        var cluster = _Cluster();
        await using var node = await fixture.CreateLongLivedNodeAsync(cluster, "node-a", AbortToken);
        var identity = await node.Membership.RegisterAsync(AbortToken);
        var store = node.Services.GetRequiredService<IMembershipStore>();

        var phantom = new NodeIdentity(new NodeId("never-registered"), new NodeIncarnation(7));
        await store.LeaveAsync(phantom, AbortToken);

        var snapshot = await node.Membership.GetLivenessSnapshotAsync(AbortToken);
        snapshot.Should().NotContain(x => x.Identity == phantom, "leave must not materialize an absent identity");
        (await node.Membership.GetLiveNodesAsync(AbortToken)).Should().Equal([identity]);
    }

    [Fact]
    public virtual async Task should_read_targeted_node_liveness_across_states()
    {
        var cluster = _Cluster();
        await using var node = await fixture.CreateNodeAsync(cluster, "node-a", AbortToken);
        var identity = await node.Membership.RegisterAsync(AbortToken);
        var store = node.Services.GetRequiredService<IMembershipStore>();

        // Alive immediately after register.
        (await store.ReadNodeLivenessAsync(identity, AbortToken)).Should().Be(NodeLivenessState.Alive);

        // Aged into the suspicion band -> Suspected.
        // real-wait: the store's own clock ages the node (Redis TIME, PostgreSQL clock_timestamp, SQL Server SYSUTCDATETIME, SQLite now); no fake clock moves it
        await TimeProvider.System.Delay(CoordinationFixtureExtensions.SuspectedWait, AbortToken);
        (await store.ReadNodeLivenessAsync(identity, AbortToken)).Should().Be(NodeLivenessState.Suspected);

        // Aged past the dead threshold but still inside the retention window -> Dead.
        // real-wait: the store's own clock ages the node (Redis TIME, PostgreSQL clock_timestamp, SQL Server SYSUTCDATETIME, SQLite now); no fake clock moves it
        await TimeProvider.System.Delay(
            CoordinationFixtureExtensions.DeadButRetainedWait - CoordinationFixtureExtensions.SuspectedWait,
            AbortToken
        );
        (await store.ReadNodeLivenessAsync(identity, AbortToken)).Should().Be(NodeLivenessState.Dead);
    }

    [Fact]
    public virtual async Task should_read_dead_targeted_state_after_graceful_leave()
    {
        var cluster = _Cluster();
        await using var node = await fixture.CreateLongLivedNodeAsync(cluster, "node-a", AbortToken);
        var identity = await node.Membership.RegisterAsync(AbortToken);
        var store = node.Services.GetRequiredService<IMembershipStore>();

        await node.Membership.LeaveAsync(AbortToken);

        (await store.ReadNodeLivenessAsync(identity, AbortToken)).Should().Be(NodeLivenessState.Dead);
    }

    [Fact]
    public virtual async Task should_read_null_targeted_state_for_superseded_incarnation()
    {
        var cluster = _Cluster();
        await using var first = await fixture.CreateLongLivedNodeAsync(cluster, "node-a", AbortToken);
        var firstIdentity = await first.Membership.RegisterAsync(AbortToken);

        await using var second = await fixture.CreateLongLivedNodeAsync(cluster, "node-a", AbortToken);
        var secondIdentity = await second.Membership.RegisterAsync(AbortToken);
        var store = second.Services.GetRequiredService<IMembershipStore>();

        secondIdentity.Incarnation.Value.Should().BeGreaterThan(firstIdentity.Incarnation.Value);
        // The superseded prior incarnation is not current-generation -> absent (null).
        (await store.ReadNodeLivenessAsync(firstIdentity, AbortToken)).Should().BeNull();
        (await store.ReadNodeLivenessAsync(secondIdentity, AbortToken)).Should().Be(NodeLivenessState.Alive);
    }

    [Fact]
    public virtual async Task should_read_null_without_pruning_for_retention_expired_node()
    {
        var cluster = _Cluster();
        await using var node = await fixture.CreateShortRetentionNodeAsync(cluster, "node-a", AbortToken);
        var identity = await node.Membership.RegisterAsync(AbortToken);
        var store = node.Services.GetRequiredService<IMembershipStore>();

        // Age past the retention window, then read the TARGETED path first — before any snapshot read, whose
        // prune side effect would delete the row and mask a divergence. The targeted path must reproduce the
        // snapshot's post-prune "absent" view by returning null, never by classifying the row as Dead.
        // real-wait: the store's own clock ages the node (Redis TIME, PostgreSQL clock_timestamp, SQL Server SYSUTCDATETIME, SQLite now); no fake clock moves it
        await TimeProvider.System.Delay(CoordinationFixtureExtensions.AfterShortPruneWait, AbortToken);

        var targeted = await store.ReadNodeLivenessAsync(identity, AbortToken);

        targeted.Should().BeNull();
        // The snapshot (read after) agrees the node is absent — and only now is the row eligible to be pruned.
        var snapshot = await node.Membership.GetLivenessSnapshotAsync(AbortToken);
        snapshot.Should().NotContain(x => x.Identity == identity);
    }

    [Fact]
    public virtual async Task should_agree_between_targeted_read_and_snapshot()
    {
        // Within the retention window the targeted read must equal the snapshot's per-identity state across every
        // classification — Alive, Suspected, and Dead-but-retained — and null exactly when the identity is absent
        // from the snapshot. Pinning each band to its expected literal stops the agreement assertion from passing
        // vacuously when both paths classify the same wrong state.
        //
        // The store classifies on the database clock, which a test cannot fake. So each band gets its own node,
        // configured so the band's far edge sits an hour past its near edge: the test only ever waits for at least
        // a short time to pass, and a stall of any realistic length under suite load cannot carry a row out of its
        // band, or past the retention cutoff that would make both reads null. The short threshold keeps the test
        // fast; each wait past it carries a 3x margin for the database clock's resolution and for a container clock
        // whose rate differs slightly from the host's.
        var shortThreshold = TimeSpan.FromMilliseconds(200);
        var aliveBand = await _ReadBothAsync(
            options =>
            {
                options.SuspicionThreshold = TimeSpan.FromHours(1);
                options.DeadThreshold = TimeSpan.FromHours(2);
                options.DeadRetentionWindow = TimeSpan.FromHours(1);
            },
            wait: TimeSpan.Zero
        );

        aliveBand.Targeted.Should().Be(aliveBand.Snapshot);
        aliveBand.Targeted.Should().Be(NodeLivenessState.Alive);
        aliveBand.Absent.Should().Be(aliveBand.AbsentInSnapshot);
        aliveBand.Absent.Should().BeNull();

        var suspectedBand = await _ReadBothAsync(
            options =>
            {
                options.HeartbeatInterval = shortThreshold / 4;
                options.SuspicionThreshold = shortThreshold;
                options.DeadThreshold = TimeSpan.FromHours(1);
                options.DeadRetentionWindow = TimeSpan.FromHours(1);
            },
            wait: shortThreshold * 3
        );

        suspectedBand.Targeted.Should().Be(suspectedBand.Snapshot);
        suspectedBand.Targeted.Should().Be(NodeLivenessState.Suspected);

        // Dead by beat age, not by leaving, still inside the retention window.
        var deadBand = await _ReadBothAsync(
            options =>
            {
                options.HeartbeatInterval = shortThreshold / 8;
                options.SuspicionThreshold = shortThreshold / 2;
                options.DeadThreshold = shortThreshold;
                options.DeadRetentionWindow = TimeSpan.FromHours(1);
            },
            wait: shortThreshold * 3
        );

        deadBand.Targeted.Should().Be(deadBand.Snapshot);
        deadBand.Targeted.Should().Be(NodeLivenessState.Dead);
    }

    [Fact]
    public virtual async Task should_derive_is_alive_from_targeted_read()
    {
        var cluster = _Cluster();
        await using var first = await fixture.CreateNodeAsync(cluster, "node-a", AbortToken);
        var firstIdentity = await first.Membership.RegisterAsync(AbortToken);

        await using var second = await fixture.CreateNodeAsync(cluster, "node-a", AbortToken);
        var secondIdentity = await second.Membership.RegisterAsync(AbortToken);

        // The current incarnation is alive; the superseded prior incarnation is not.
        (await second.Membership.IsAliveAsync(secondIdentity, AbortToken)).Should().BeTrue();
        (await second.Membership.IsAliveAsync(firstIdentity, AbortToken)).Should().BeFalse();

        // IsAliveAsync maps every non-Alive targeted state to false, not just absence. As the current-generation
        // node ages out of the alive band its targeted state becomes Suspected, then Dead — both derive false
        // (only Alive is true), so this pins the derivation beyond the superseded/absent case above.
        // real-wait: the store's own clock ages the node (Redis TIME, PostgreSQL clock_timestamp, SQL Server SYSUTCDATETIME, SQLite now); no fake clock moves it
        await TimeProvider.System.Delay(CoordinationFixtureExtensions.SuspectedWait, AbortToken);
        (await second.Membership.IsAliveAsync(secondIdentity, AbortToken)).Should().BeFalse();

        // real-wait: the store's own clock ages the node (Redis TIME, PostgreSQL clock_timestamp, SQL Server SYSUTCDATETIME, SQLite now); no fake clock moves it
        await TimeProvider.System.Delay(
            CoordinationFixtureExtensions.DeadButRetainedWait - CoordinationFixtureExtensions.SuspectedWait,
            AbortToken
        );
        (await second.Membership.IsAliveAsync(secondIdentity, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_round_trip_endpoints_in_liveness_snapshot()
    {
        var cluster = _Cluster();
        await using var node = await fixture.CreateNodeAsync(
            cluster,
            "node-endpoints",
            MembershipLostBehavior.StopMembershipOnly,
            schema: null,
            configure: options =>
            {
                CoordinationFixtureExtensions.UseLongThresholds(options);
                options.Endpoints["headless.dashboard"] = "https://node-endpoints.internal:5001";
                options.Endpoints["grpc"] = "https://node-endpoints.internal:5002";
            },
            AbortToken
        );

        var identity = await node.Membership.RegisterAsync(AbortToken);
        var snapshot = await node.Membership.GetLivenessSnapshotAsync(AbortToken);

        var entry = snapshot.Should().ContainSingle(x => x.Identity == identity).Subject;
        entry.Endpoints.Should().ContainKey("headless.dashboard");
        entry.Endpoints["headless.dashboard"].Should().Be("https://node-endpoints.internal:5001");
        entry.Endpoints.Should().ContainKey("grpc");
        entry.Endpoints["grpc"].Should().Be("https://node-endpoints.internal:5002");

        // Heartbeat must preserve endpoints.
        (await node.Membership.HeartbeatAsync(AbortToken)).Should().BeTrue();
        var afterBeat = await node.Membership.GetLivenessSnapshotAsync(AbortToken);
        var entryAfterBeat = afterBeat.Should().ContainSingle(x => x.Identity == identity).Subject;
        entryAfterBeat.Endpoints["headless.dashboard"].Should().Be("https://node-endpoints.internal:5001");
    }

    [Fact]
    public virtual async Task should_keep_the_current_duty_ages_when_a_superseded_incarnation_beats()
    {
        // given a node id whose first incarnation published ages before a newer incarnation replaced it
        await using var node = await fixture.CreateLongLivedNodeAsync(_Cluster(), "node-a", AbortToken);
        var store = node.Services.GetRequiredService<IMembershipStore>();
        var nodeId = new NodeId("duty-fenced");
        var superseded = new NodeIdentity(nodeId, await store.AllocateIncarnationAsync(nodeId, AbortToken));
        (await store.UpsertDescriptorAsync(_Descriptor(superseded), AbortToken)).Should().BeTrue();
        (await store.HeartbeatAsync(_DutyBeat(superseded, "a", 1), AbortToken)).Should().BeTrue();
        var current = new NodeIdentity(nodeId, await store.AllocateIncarnationAsync(nodeId, AbortToken));
        (await store.UpsertDescriptorAsync(_Descriptor(current), AbortToken)).Should().BeTrue();
        (await store.HeartbeatAsync(_DutyBeat(current, "a", 2), AbortToken)).Should().BeTrue();

        // when
        var accepted = await store.HeartbeatAsync(_DutyBeat(superseded, "b", 3), AbortToken);

        // then
        accepted.Should().BeFalse();
        var snapshot = await store.ReadLivenessAsync(AbortToken);
        snapshot.Should().NotContain(x => x.Identity == superseded);
        snapshot
            .Should()
            .ContainSingle(x => x.Identity == current)
            .Which.DutyAges.Should()
            .Equal(new Dictionary<string, TimeSpan>(StringComparer.Ordinal) { ["a"] = TimeSpan.FromSeconds(2) });
    }

    private static MembershipHeartbeatRequest _DutyBeat(NodeIdentity identity, string duty, int ageSeconds)
    {
        return new MembershipHeartbeatRequest
        {
            Identity = identity,
            DutyAges = new Dictionary<string, TimeSpan>(StringComparer.Ordinal)
            {
                [duty] = TimeSpan.FromSeconds(ageSeconds),
            },
        };
    }

    [Fact]
    public virtual async Task should_round_trip_duty_ages_through_the_heartbeat()
    {
        // given
        var cluster = _Cluster();
        await using var node = await fixture.CreateLongLivedNodeAsync(cluster, "node-duties", AbortToken);
        var identity = await node.Membership.RegisterAsync(AbortToken);
        var store = node.Services.GetRequiredService<IMembershipStore>();

        // then: a registered node publishes no duty until its first heartbeat
        (await node.Membership.GetLivenessSnapshotAsync(AbortToken))
            .Should()
            .ContainSingle(x => x.Identity == identity)
            .Which.DutyAges.Should()
            .BeEmpty();

        // when
        var accepted = await store.HeartbeatAsync(
            new MembershipHeartbeatRequest
            {
                Identity = identity,
                DutyAges = new Dictionary<string, TimeSpan>(StringComparer.Ordinal)
                {
                    ["jobs.stall-reclaim"] = TimeSpan.FromMilliseconds(1500),
                    ["messaging.collector:audit"] = TimeSpan.Zero,
                },
            },
            AbortToken
        );

        // then
        accepted.Should().BeTrue();
        var published = (await node.Membership.GetLivenessSnapshotAsync(AbortToken))
            .Should()
            .ContainSingle(x => x.Identity == identity)
            .Subject;
        published
            .DutyAges.Should()
            .BeEquivalentTo(
                new Dictionary<string, TimeSpan>(StringComparer.Ordinal)
                {
                    ["jobs.stall-reclaim"] = TimeSpan.FromMilliseconds(1500),
                    ["messaging.collector:audit"] = TimeSpan.Zero,
                }
            );

        // when: the next heartbeat replaces the map rather than merging into it
        await store.HeartbeatAsync(
            new MembershipHeartbeatRequest
            {
                Identity = identity,
                DutyAges = new Dictionary<string, TimeSpan>(StringComparer.Ordinal)
                {
                    ["jobs.stall-reclaim"] = TimeSpan.FromMilliseconds(250),
                },
            },
            AbortToken
        );

        // then
        (await node.Membership.GetLivenessSnapshotAsync(AbortToken))
            .Should()
            .ContainSingle(x => x.Identity == identity)
            .Which.DutyAges.Should()
            .Equal(
                new Dictionary<string, TimeSpan>(StringComparer.Ordinal)
                {
                    ["jobs.stall-reclaim"] = TimeSpan.FromMilliseconds(250),
                }
            );

        // when: a heartbeat that declares nothing clears the map
        await store.HeartbeatAsync(new MembershipHeartbeatRequest { Identity = identity }, AbortToken);

        // then
        (await node.Membership.GetLivenessSnapshotAsync(AbortToken))
            .Should()
            .ContainSingle(x => x.Identity == identity)
            .Which.DutyAges.Should()
            .BeEmpty();
    }

    private static string _Cluster()
    {
        return "conformance-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
    }

    private async Task<BandReads> _ReadBothAsync(Action<CoordinationOptions> configure, TimeSpan wait)
    {
        await using var node = await fixture.CreateNodeAsync(
            _Cluster(),
            "node-a",
            MembershipLostBehavior.StopMembershipOnly,
            schema: null,
            configure,
            AbortToken
        );
        var identity = await node.Membership.RegisterAsync(AbortToken);
        var store = node.Services.GetRequiredService<IMembershipStore>();
        var unregistered = new NodeIdentity(new NodeId("node-z"), new NodeIncarnation(1));

        if (wait > TimeSpan.Zero)
        {
            // real-wait: the store's own clock ages the node (Redis TIME, PostgreSQL clock_timestamp, SQL Server SYSUTCDATETIME, SQLite now); no fake clock moves it
            await TimeProvider.System.Delay(wait, AbortToken);
        }

        var snapshot = await node.Membership.GetLivenessSnapshotAsync(AbortToken);
        var targeted = await store.ReadNodeLivenessAsync(identity, AbortToken);
        var absent = await store.ReadNodeLivenessAsync(unregistered, AbortToken);

        return new BandReads(
            targeted,
            snapshot.FirstOrDefault(x => x.Identity == identity)?.State,
            absent,
            snapshot.FirstOrDefault(x => x.Identity == unregistered)?.State
        );
    }

    private sealed record BandReads(
        NodeLivenessState? Targeted,
        NodeLivenessState? Snapshot,
        NodeLivenessState? Absent,
        NodeLivenessState? AbsentInSnapshot
    );
}
