// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using Headless.Context;
using Headless.Coordination;
using Headless.Coordination.Redis;
using Headless.Coordination.Redis.Scripts;
using Headless.Redis;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Tests;

[Collection(nameof(RedisMembershipFixture))]
public sealed class RedisMembershipLuaTests(RedisMembershipFixture fixture) : TestBase
{
    [Fact]
    public async Task should_not_materialize_a_known_entry_when_leaving_an_absent_identity()
    {
        // IMembershipStore contract: leave of an absent/pruned/superseded-and-swept identity is a no-op. The
        // unguarded leave script HSET a member payload here anyway — invisible to snapshots (the generation
        // filter hides it) but retained in :known for the whole RedisKnownNodeRetention window and pinning the
        // node's generation mirror against cleanup, a storage leak per phantom leave under restart churn.
        var cluster = _Cluster();
        var db = fixture.ConnectionMultiplexer.GetDatabase();
        await using var node = await fixture.CreateNodeAsync(cluster, "node-a", AbortToken);
        await node.Membership.RegisterAsync(AbortToken);
        var store = node.Services.GetRequiredService<IMembershipStore>();
        var knownKey = _KnownKey(cluster);

        var phantom = new NodeIdentity(new NodeId("never-registered"), new NodeIncarnation(7));
        await store.LeaveAsync(phantom, AbortToken);

        (await db.HashExistsAsync(knownKey, phantom.ToString()))
            .Should()
            .BeFalse("leave must not create a member payload for an identity the store has never seen");
    }

    [Fact]
    public async Task should_prune_known_state_without_deleting_generation_counter()
    {
        var cluster = _Cluster();
        var db = fixture.ConnectionMultiplexer.GetDatabase();
        await using var first = await fixture.CreateShortRetentionNodeAsync(cluster, "node-a", AbortToken);
        var firstIdentity = await first.Membership.RegisterAsync(AbortToken);
        var knownKey = _KnownKey(cluster);
        var liveKey = _LiveKey(cluster);
        var genMirrorKey = _GenMirrorKey(cluster);
        var genKey = _GenKey(cluster, firstIdentity.NodeId);

        var firstGeneration = firstIdentity.Incarnation.ToString();
        (await db.HashExistsAsync(knownKey, firstIdentity.ToString())).Should().BeTrue();
        (await db.HashGetAsync(genMirrorKey, firstIdentity.NodeId.Value)).ToString().Should().Be(firstGeneration);
        (await db.StringGetAsync(genKey)).ToString().Should().Be(firstGeneration);

        // The fixture's RedisKnownNodeRetention is clamped up to at least the node's
        // DeadThreshold + DeadRetentionWindow, so wait past the node's prune threshold for the :known prune.
        // real-wait: Redis TIME ages the node's beat, so only real time moves it into the band
        await TimeProvider.System.Delay(CoordinationFixtureExtensions.AfterShortPruneWait, AbortToken);
        (await first.Membership.GetLivenessSnapshotAsync(AbortToken)).Should().BeEmpty();

        (await db.HashExistsAsync(knownKey, firstIdentity.ToString())).Should().BeFalse();
        (await db.HashGetAsync(genMirrorKey, firstIdentity.NodeId.Value)).ToString().Should().Be(firstGeneration);
        (await db.SortedSetScoreAsync(liveKey, firstIdentity.ToString())).Should().BeNull();
        (await db.StringGetAsync(genKey)).ToString().Should().Be(firstGeneration);

        // The successor must still be alive when the live set is read, so no stall may age it out.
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
        (await db.HashGetAsync(genMirrorKey, firstIdentity.NodeId.Value))
            .ToString()
            .Should()
            .Be(secondIdentity.Incarnation.ToString());
        (await db.StringGetAsync(genKey)).ToString().Should().Be(secondIdentity.Incarnation.ToString());
    }

    [Fact]
    public async Task should_sweep_orphaned_generation_mirror_during_cleanup()
    {
        var cluster = _Cluster();
        var db = fixture.ConnectionMultiplexer.GetDatabase();
        await using var node = await fixture.CreateShortRetentionNodeAsync(cluster, "node-a", AbortToken);
        var identity = await node.Membership.RegisterAsync(AbortToken);
        var knownKey = _KnownKey(cluster);
        var genMirrorKey = _GenMirrorKey(cluster);
        var genKey = _GenKey(cluster, identity.NodeId);

        var generation = identity.Incarnation.ToString();
        (await db.HashExistsAsync(knownKey, identity.ToString())).Should().BeTrue();
        (await db.HashGetAsync(genMirrorKey, identity.NodeId.Value)).ToString().Should().Be(generation);
        (await db.StringGetAsync(genKey)).ToString().Should().Be(generation);

        // The fixture's RedisKnownNodeRetention is clamped up to at least the node's
        // DeadThreshold + DeadRetentionWindow, so wait past the node's prune threshold for the :known prune.
        // real-wait: Redis TIME ages the node's beat, so only real time moves it into the band
        await TimeProvider.System.Delay(CoordinationFixtureExtensions.AfterShortPruneWait, AbortToken);
        await node.Services.GetRequiredService<RedisMembershipStore>().CleanupAsync(AbortToken);

        (await db.HashExistsAsync(knownKey, identity.ToString())).Should().BeFalse();
        (await db.HashExistsAsync(genMirrorKey, identity.NodeId.Value)).Should().BeFalse();
        (await db.StringGetAsync(genKey)).ToString().Should().Be(generation);
    }

    [Fact]
    public async Task should_retain_generation_mirror_when_a_newer_incarnation_is_still_active_during_cleanup()
    {
        var cluster = _Cluster();
        var db = fixture.ConnectionMultiplexer.GetDatabase();

        // Incarnation 1 is expired past the prune threshold before incarnation 2 (same node-id) registers: an
        // expired member cannot be revived by a heartbeat, it must re-register. Its stored beat is written back in
        // time instead of waited out, so incarnation 2 keeps long thresholds and no stall can expire it too.
        await using var first = await fixture.CreateLongLivedNodeAsync(cluster, "node-a", AbortToken);
        var firstIdentity = await first.Membership.RegisterAsync(AbortToken);
        var knownKey = _KnownKey(cluster);
        var genMirrorKey = _GenMirrorKey(cluster);

        // An hour is far past DeadThreshold + DeadRetentionWindow, the age at which incarnation 2's store prunes.
        await _AgeBeatAsync(db, knownKey, firstIdentity, TimeSpan.FromHours(1));

        await using var second = await fixture.CreateLongLivedNodeAsync(cluster, "node-a", AbortToken);
        var secondIdentity = await second.Membership.RegisterAsync(AbortToken);

        secondIdentity.Incarnation.Value.Should().BeGreaterThan(firstIdentity.Incarnation.Value);
        (await db.HashExistsAsync(knownKey, firstIdentity.ToString())).Should().BeTrue();
        (await db.HashExistsAsync(knownKey, secondIdentity.ToString())).Should().BeTrue();
        (await db.HashGetAsync(genMirrorKey, firstIdentity.NodeId.Value))
            .ToString()
            .Should()
            .Be(secondIdentity.Incarnation.ToString());

        // Incarnation 2 is inside its liveness window, so its heartbeat is accepted and it survives the prune.
        (
            await second
                .Services.GetRequiredService<IMembershipStore>()
                .HeartbeatAsync(new MembershipHeartbeatRequest { Identity = secondIdentity }, AbortToken)
        )
            .Should()
            .BeTrue();

        await second.Services.GetRequiredService<RedisMembershipStore>().CleanupAsync(AbortToken);

        // Incarnation 1 is pruned, but the live incarnation 2 keeps the shared node-id's mirror in place.
        (await db.HashExistsAsync(knownKey, firstIdentity.ToString())).Should().BeFalse();
        (await db.HashExistsAsync(knownKey, secondIdentity.ToString())).Should().BeTrue();
        (await db.HashGetAsync(genMirrorKey, firstIdentity.NodeId.Value))
            .ToString()
            .Should()
            .Be(secondIdentity.Incarnation.ToString());
    }

    [Fact]
    public async Task should_not_return_retained_member_when_generation_mirror_advances_without_member_payload()
    {
        var cluster = _Cluster();
        var db = fixture.ConnectionMultiplexer.GetDatabase();
        await using var node = await fixture.CreateNodeAsync(cluster, "node-a", AbortToken);
        var identity = await node.Membership.RegisterAsync(AbortToken);
        var genMirrorKey = _GenMirrorKey(cluster);
        var genKey = _GenKey(cluster, identity.NodeId);

        _ = await db.StringIncrementAsync(genKey);
        _ = await db.HashSetAsync(
            genMirrorKey,
            identity.NodeId.Value,
            (identity.Incarnation.Value + 1).ToString(CultureInfo.InvariantCulture)
        );

        var snapshot = await node.Membership.GetLivenessSnapshotAsync(AbortToken);
        var staleAccepted = await node
            .Services.GetRequiredService<IMembershipStore>()
            .HeartbeatAsync(new MembershipHeartbeatRequest { Identity = identity }, AbortToken);

        snapshot.Should().NotContain(x => x.Identity == identity);
        staleAccepted.Should().BeFalse();
    }

    [Fact]
    public async Task should_repair_missing_generation_mirror_during_read()
    {
        var cluster = _Cluster();
        var db = fixture.ConnectionMultiplexer.GetDatabase();
        await using var node = await fixture.CreateLongLivedNodeAsync(cluster, "node-a", AbortToken);
        var identity = await node.Membership.RegisterAsync(AbortToken);
        var genMirrorKey = _GenMirrorKey(cluster);

        _ = await db.HashDeleteAsync(genMirrorKey, identity.NodeId.Value);

        var snapshot = await node.Membership.GetLivenessSnapshotAsync(AbortToken);

        snapshot.Should().ContainSingle(x => x.Identity == identity && x.State == NodeLivenessState.Alive);
        (await db.HashGetAsync(genMirrorKey, identity.NodeId.Value))
            .ToString()
            .Should()
            .Be(identity.Incarnation.ToString());
    }

    [Fact]
    public async Task should_treat_generation_prefix_node_ids_as_members_when_payload_is_json()
    {
        var cluster = _Cluster();
        await using var node = await fixture.CreateLongLivedNodeAsync(cluster, "__gen:node-a", AbortToken);
        var identity = await node.Membership.RegisterAsync(AbortToken);

        var snapshot = await node.Membership.GetLivenessSnapshotAsync(AbortToken);

        snapshot.Should().ContainSingle(x => x.Identity == identity && x.State == NodeLivenessState.Alive);
    }

    [Fact]
    public async Task should_not_collide_between_generation_prefix_node_id_and_node_id_containing_at_incarnation()
    {
        // A node named "__gen:a" with incarnation N has member key "__gen:a@N". A second node named "a@N" has
        // generation mirror "__gen:a@N" when mirrors share the :known hash. Both are valid NodeIds and must coexist
        // cleanly across reads, targeted reads, live reads, and leave.
        var cluster = _Cluster();
        await using var nodeB = await fixture.CreateLongLivedNodeAsync(cluster, "__gen:a", AbortToken);
        var identityB = await nodeB.Membership.RegisterAsync(AbortToken);

        await using var nodeA = await fixture.CreateLongLivedNodeAsync(
            cluster,
            $"a@{identityB.Incarnation.Value.ToString(CultureInfo.InvariantCulture)}",
            AbortToken
        );
        var identityA = await nodeA.Membership.RegisterAsync(AbortToken);

        var store = nodeA.Services.GetRequiredService<IMembershipStore>();

        var snapshot = await store.ReadLivenessAsync(AbortToken);
        var live = await store.ReadLiveNodesAsync(AbortToken);
        var stateA = await store.ReadNodeLivenessAsync(identityA, AbortToken);
        var stateB = await store.ReadNodeLivenessAsync(identityB, AbortToken);

        snapshot.Should().Contain(x => x.Identity == identityA && x.State == NodeLivenessState.Alive);
        snapshot.Should().Contain(x => x.Identity == identityB && x.State == NodeLivenessState.Alive);
        live.Should().Contain(identityA).And.Contain(identityB);
        stateA.Should().Be(NodeLivenessState.Alive);
        stateB.Should().Be(NodeLivenessState.Alive);

        await store.LeaveAsync(identityB, AbortToken);
        (await store.ReadNodeLivenessAsync(identityB, AbortToken)).Should().Be(NodeLivenessState.Dead);
        (await store.ReadNodeLivenessAsync(identityA, AbortToken)).Should().Be(NodeLivenessState.Alive);
    }

    [Fact]
    public async Task should_keep_left_node_dead_across_backward_clock_step_and_ignore_repeated_or_terminal_leaves()
    {
        var cluster = _Cluster();
        var db = fixture.ConnectionMultiplexer.GetDatabase();
        var knownKey = _KnownKey(cluster);

        // 1) Graceful leave must survive a backward Redis clock step (simulated by advancing stored last_beat_ms).
        await using var leftNode = await fixture.CreateLongLivedNodeAsync(cluster, "node-left", AbortToken);
        var leftIdentity = await leftNode.Membership.RegisterAsync(AbortToken);
        var store = leftNode.Services.GetRequiredService<IMembershipStore>();

        await store.LeaveAsync(leftIdentity, AbortToken);

        // Simulate a 10-second backward Redis clock step after leave: ageMs < hardMs, yet the node must stay Dead.
        await _AgeBeatAsync(db, knownKey, leftIdentity, TimeSpan.FromSeconds(-10));
        var snapshotAfterClockStep = await store.ReadLivenessAsync(AbortToken);
        snapshotAfterClockStep
            .Should()
            .ContainSingle(x => x.Identity == leftIdentity && x.State == NodeLivenessState.Dead);
        (await store.ReadNodeLivenessAsync(leftIdentity, AbortToken)).Should().Be(NodeLivenessState.Dead);

        // 2) Repeated leave must be a no-op and preserve last_beat_ms (not extend retention).
        await _AgeBeatAsync(db, knownKey, leftIdentity, TimeSpan.FromMinutes(1));
        var beforeRepeatLeave = JsonNode.Parse((await db.HashGetAsync(knownKey, leftIdentity.ToString())).ToString())![
            "last_beat_ms"
        ]!.GetValue<long>();

        await store.LeaveAsync(leftIdentity, AbortToken);

        var afterRepeatLeave = JsonNode.Parse((await db.HashGetAsync(knownKey, leftIdentity.ToString())).ToString())![
            "last_beat_ms"
        ]!.GetValue<long>();
        afterRepeatLeave.Should().Be(beforeRepeatLeave);

        // 3) Leave on an already-dead (by timeout) incarnation must be a no-op and preserve last_beat_ms.
        await using var deadNode = await fixture.CreateLongLivedNodeAsync(cluster, "node-dead", AbortToken);
        var deadIdentity = await deadNode.Membership.RegisterAsync(AbortToken);
        await _AgeBeatAsync(db, knownKey, deadIdentity, TimeSpan.FromMinutes(5));
        var beforeDeadLeave = JsonNode.Parse((await db.HashGetAsync(knownKey, deadIdentity.ToString())).ToString())![
            "last_beat_ms"
        ]!.GetValue<long>();

        await store.LeaveAsync(deadIdentity, AbortToken);

        var afterDeadLeave = JsonNode.Parse((await db.HashGetAsync(knownKey, deadIdentity.ToString())).ToString())![
            "last_beat_ms"
        ]!.GetValue<long>();
        afterDeadLeave.Should().Be(beforeDeadLeave);

        // 4) Leave on a superseded incarnation must be a no-op and preserve its stored last_beat_ms.
        await using var superseded = await fixture.CreateLongLivedNodeAsync(cluster, "node-sup", AbortToken);
        var supersededIdentity = await superseded.Membership.RegisterAsync(AbortToken);
        await using var current = await fixture.CreateLongLivedNodeAsync(cluster, "node-sup", AbortToken);
        _ = await current.Membership.RegisterAsync(AbortToken);
        await _AgeBeatAsync(db, knownKey, supersededIdentity, TimeSpan.FromMinutes(5));
        var beforeSupersededLeave = JsonNode.Parse(
            (await db.HashGetAsync(knownKey, supersededIdentity.ToString())).ToString()
        )!["last_beat_ms"]!.GetValue<long>();

        await store.LeaveAsync(supersededIdentity, AbortToken);

        var afterSupersededLeave = JsonNode.Parse(
            (await db.HashGetAsync(knownKey, supersededIdentity.ToString())).ToString()
        )!["last_beat_ms"]!.GetValue<long>();
        afterSupersededLeave.Should().Be(beforeSupersededLeave);
    }

    [Fact]
    public async Task should_load_coordination_scripts_additively_with_existing_redis_scripts()
    {
        var db = fixture.ConnectionMultiplexer.GetDatabase();
        using var loader = new HeadlessRedisScriptsLoader(fixture.ConnectionMultiplexer);
        var key = (RedisKey)("script-additive:" + Guid.NewGuid().ToString("N"));

        await loader.LoadAsync(
            [
                RedisMembershipHeartbeatScriptDefinition.Instance,
                RedisMembershipAllocateIncarnationScriptDefinition.Instance,
                RedisMembershipReadScriptDefinition.Instance,
                RedisMembershipLeaveScriptDefinition.Instance,
                RedisMembershipCleanupScriptDefinition.Instance,
                ExistingRedisScriptDefinition.Instance,
            ],
            AbortToken
        );

        var executed = await loader.EvaluateAsync(
            db,
            ExistingRedisScriptDefinition.Instance,
            new { key, value = "2" },
            AbortToken
        );

        ((int)executed).Should().Be(1);
        (await db.StringGetAsync(key)).ToString().Should().Be("2");

        await using var node = await fixture.CreateNodeAsync(_Cluster(), "node-a", AbortToken);
        var identity = await node.Membership.RegisterAsync(AbortToken);

        identity.NodeId.Should().Be(new NodeId("node-a"));
        identity.Incarnation.Value.Should().BePositive();
    }

    [Fact]
    public async Task should_return_dead_for_targeted_read_after_graceful_leave()
    {
        var cluster = _Cluster();
        await using var node = await fixture.CreateLongLivedNodeAsync(cluster, "node-a", AbortToken);
        var identity = await node.Membership.RegisterAsync(AbortToken);
        var store = node.Services.GetRequiredService<IMembershipStore>();

        await store.LeaveAsync(identity, AbortToken);

        (await store.ReadNodeLivenessAsync(identity, AbortToken)).Should().Be(NodeLivenessState.Dead);
    }

    [Fact]
    public async Task should_return_null_for_targeted_read_of_stale_and_unregistered_identities()
    {
        var cluster = _Cluster();
        await using var first = await fixture.CreateNodeAsync(cluster, "node-a", AbortToken);
        var firstIdentity = await first.Membership.RegisterAsync(AbortToken);

        await using var second = await fixture.CreateLongLivedNodeAsync(cluster, "node-a", AbortToken);
        var secondIdentity = await second.Membership.RegisterAsync(AbortToken);
        var store = second.Services.GetRequiredService<IMembershipStore>();
        var unregistered = new NodeIdentity(new NodeId("node-z"), new NodeIncarnation(1));

        (await store.ReadNodeLivenessAsync(firstIdentity, AbortToken)).Should().BeNull();
        (await store.ReadNodeLivenessAsync(unregistered, AbortToken)).Should().BeNull();
        (await store.ReadNodeLivenessAsync(secondIdentity, AbortToken)).Should().Be(NodeLivenessState.Alive);
    }

    [Fact]
    public async Task should_resolve_generation_via_gen_key_without_backfilling_mirror_on_targeted_read()
    {
        var cluster = _Cluster();
        var db = fixture.ConnectionMultiplexer.GetDatabase();
        await using var node = await fixture.CreateLongLivedNodeAsync(cluster, "node-a", AbortToken);
        var identity = await node.Membership.RegisterAsync(AbortToken);
        var store = node.Services.GetRequiredService<IMembershipStore>();
        var genMirrorKey = _GenMirrorKey(cluster);

        // Drop the generation mirror: the targeted read must fall back to the authoritative gen: key.
        _ = await db.HashDeleteAsync(genMirrorKey, identity.NodeId.Value);

        var state = await store.ReadNodeLivenessAsync(identity, AbortToken);

        state.Should().Be(NodeLivenessState.Alive);
        // Unlike the snapshot read, the targeted read is write-free: it must NOT repair the mirror.
        (await db.HashExistsAsync(genMirrorKey, identity.NodeId.Value)).Should().BeFalse();
    }

    [Fact]
    public async Task should_return_null_without_pruning_for_retention_expired_targeted_read()
    {
        var cluster = _Cluster();
        var db = fixture.ConnectionMultiplexer.GetDatabase();
        await using var node = await fixture.CreateShortRetentionNodeAsync(cluster, "node-a", AbortToken);
        var identity = await node.Membership.RegisterAsync(AbortToken);
        var store = node.Services.GetRequiredService<IMembershipStore>();
        var knownKey = _KnownKey(cluster);

        // Age past the operational prune window, then read the targeted path FIRST — before any snapshot or
        // cleanup tick could delete the member. The targeted path reports absence (null) without writing.
        // real-wait: Redis TIME ages the node's beat, so only real time moves it into the band
        await TimeProvider.System.Delay(CoordinationFixtureExtensions.AfterShortPruneWait, AbortToken);

        var state = await store.ReadNodeLivenessAsync(identity, AbortToken);

        state.Should().BeNull();
        // The retention-expired member must still be present in :known: the targeted read classifies, never prunes.
        (await db.HashExistsAsync(knownKey, identity.ToString())).Should().BeTrue();
    }

    [Fact]
    public async Task should_allocate_a_higher_incarnation_after_the_store_is_flushed()
    {
        // An INCR counter restarts at 1 after FLUSHALL, re-issuing node-a@1: rows an earlier process stamped with that
        // owner would then belong to the new process.
        var cluster = _Cluster();
        await using var first = await fixture.CreateNodeAsync(cluster, "node-a", AbortToken);
        var firstIdentity = await first.Membership.RegisterAsync(AbortToken);
        await using var second = await fixture.CreateNodeAsync(cluster, "node-a", AbortToken);
        var secondIdentity = await second.Membership.RegisterAsync(AbortToken);

        await fixture.FlushAllAsync(AbortToken);

        await using var third = await fixture.CreateNodeAsync(cluster, "node-a", AbortToken);
        var thirdIdentity = await third.Membership.RegisterAsync(AbortToken);

        thirdIdentity.Incarnation.Value.Should().BeGreaterThan(firstIdentity.Incarnation.Value);
        thirdIdentity.Incarnation.Value.Should().BeGreaterThan(secondIdentity.Incarnation.Value);
    }

    [Fact]
    public async Task should_allocate_a_higher_incarnation_after_the_generation_key_rolls_back()
    {
        // A lossy failover can promote a replica whose generation key is behind the primary's.
        var cluster = _Cluster();
        var db = fixture.ConnectionMultiplexer.GetDatabase();
        await using var first = await fixture.CreateNodeAsync(cluster, "node-a", AbortToken);
        var firstIdentity = await first.Membership.RegisterAsync(AbortToken);
        await using var second = await fixture.CreateNodeAsync(cluster, "node-a", AbortToken);
        var secondIdentity = await second.Membership.RegisterAsync(AbortToken);

        await db.StringSetAsync(_GenKey(cluster, firstIdentity.NodeId), "1");

        await using var third = await fixture.CreateNodeAsync(cluster, "node-a", AbortToken);
        var thirdIdentity = await third.Membership.RegisterAsync(AbortToken);

        thirdIdentity.Incarnation.Value.Should().BeGreaterThan(firstIdentity.Incarnation.Value);
        thirdIdentity.Incarnation.Value.Should().BeGreaterThan(secondIdentity.Incarnation.Value);
        (await db.HashGetAsync(_GenMirrorKey(cluster), thirdIdentity.NodeId.Value))
            .ToString()
            .Should()
            .Be(thirdIdentity.Incarnation.ToString(), "the generation mirror must hold the exact decimal");
    }

    [Fact]
    public async Task should_refuse_a_heartbeat_and_log_a_store_reset_when_the_generation_key_is_missing()
    {
        var cluster = _Cluster();
        var db = fixture.ConnectionMultiplexer.GetDatabase();
        var logs = new ConcurrentQueue<EventId>();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(new EventCapturingLoggerProvider(logs)));
        services.AddHeadlessHostIdentity(options => options.HostName = "node-a");
        services.AddHeadlessCoordination(setup =>
        {
            fixture.ConfigureProvider(services, setup);
            setup.DisableMembershipHeartbeat();
            setup.ConfigureOptions(options =>
            {
                options.ClusterName = cluster;
                options.HeartbeatInterval = CoordinationFixtureExtensions.HeartbeatInterval;
                options.SuspicionThreshold = CoordinationFixtureExtensions.SuspicionThreshold;
                options.DeadThreshold = CoordinationFixtureExtensions.DeadThreshold;
                options.DeadRetentionWindow = CoordinationFixtureExtensions.DeadRetentionWindow;
                options.MembershipLostBehavior = MembershipLostBehavior.StopMembershipOnly;
            });
        });
        await using var provider = services.BuildServiceProvider();

        foreach (var initializer in provider.GetServices<IHostedService>().OfType<IHostedLifecycleService>())
        {
            await initializer.StartingAsync(AbortToken);
        }

        var membership = provider.GetRequiredService<INodeMembership>();
        var identity = await membership.RegisterAsync(AbortToken);

        await db.KeyDeleteAsync(_GenKey(cluster, identity.NodeId));
        var accepted = await provider
            .GetRequiredService<IMembershipStore>()
            .HeartbeatAsync(new MembershipHeartbeatRequest { Identity = identity }, AbortToken);

        accepted.Should().BeFalse();
        logs.Should().ContainSingle(x => x.Name == "RedisCoordinationStoreReset");
    }

    private sealed class EventCapturingLoggerProvider(ConcurrentQueue<EventId> events) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName)
        {
            return new EventCapturingLogger(events);
        }

        public void Dispose() { }

        private sealed class EventCapturingLogger(ConcurrentQueue<EventId> events) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull
            {
                return null;
            }

            public bool IsEnabled(LogLevel logLevel)
            {
                return true;
            }

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter
            )
            {
                events.Enqueue(eventId);
            }
        }
    }

    // Writes a member's stored beat back in time, as if the node had stopped beating that long ago.
    private static async Task _AgeBeatAsync(IDatabase db, RedisKey knownKey, NodeIdentity identity, TimeSpan age)
    {
        var payload = JsonNode.Parse((await db.HashGetAsync(knownKey, identity.ToString())).ToString())!;
        payload["last_beat_ms"] = payload["last_beat_ms"]!.GetValue<long>() - (long)age.TotalMilliseconds;
        _ = await db.HashSetAsync(knownKey, identity.ToString(), payload.ToJsonString());
    }

    private static string _Cluster()
    {
        return "native-" + Guid.NewGuid().ToString("N");
    }

    private static RedisKey _KnownKey(string cluster)
    {
        return $"coordination:{{{cluster}}}:known";
    }

    private static RedisKey _LiveKey(string cluster)
    {
        return $"coordination:{{{cluster}}}:live";
    }

    private static RedisKey _GenMirrorKey(string cluster)
    {
        return $"coordination:{{{cluster}}}:gen-mirror";
    }

    private static RedisKey _GenKey(string cluster, NodeId nodeId)
    {
        return $"coordination:{{{cluster}}}:gen:{nodeId.Value}";
    }

    // Stands in for an arbitrary non-coordination Redis script to prove the loader warms coordination
    // scripts additively alongside scripts owned by other packages.
    private sealed class ExistingRedisScriptDefinition : RedisScriptDefinition
    {
        public static ExistingRedisScriptDefinition Instance { get; } = new();

        private ExistingRedisScriptDefinition()
            : base("return redis.call('set', @key, @value) and 1 or 0") { }
    }
}
