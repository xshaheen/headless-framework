// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Dashboard;
using Headless.Dashboard.Coordination;
using Headless.Testing.Tests;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Tests;

public sealed class CoordinationNodeDiscoveryProviderTests : TestBase
{
    private static readonly DateTimeOffset _Now = new(2026, 4, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task should_return_only_live_peers_with_valid_dashboard_endpoint()
    {
        var localIdentity = new NodeIdentity(new NodeId("node-local"), new NodeIncarnation(1));
        var peerStandard = new NodeIdentity(new NodeId("node-a"), new NodeIncarnation(2));
        var peerSubpath = new NodeIdentity(new NodeId("node-b"), new NodeIncarnation(1));
        var peerSuspected = new NodeIdentity(new NodeId("node-suspected"), new NodeIncarnation(1));
        var peerDead = new NodeIdentity(new NodeId("node-dead"), new NodeIncarnation(1));
        var peerNoEndpoint = new NodeIdentity(new NodeId("node-no-ep"), new NodeIncarnation(1));
        var peerBadEndpoint = new NodeIdentity(new NodeId("node-bad-ep"), new NodeIncarnation(1));

        var snapshots = new[]
        {
            _Snapshot(localIdentity, NodeLivenessState.Alive, "https://local.internal:5001", role: "worker"),
            _Snapshot(peerStandard, NodeLivenessState.Alive, "https://node-a.internal:5001", role: "worker"),
            _Snapshot(peerSubpath, NodeLivenessState.Alive, "https://node-b.internal:5001/sub/"),
            _Snapshot(peerSuspected, NodeLivenessState.Suspected, "https://node-suspected.internal:5001"),
            _Snapshot(peerDead, NodeLivenessState.Dead, "https://node-dead.internal:5001"),
            _Snapshot(peerNoEndpoint, NodeLivenessState.Alive, endpoint: null),
            _Snapshot(peerBadEndpoint, NodeLivenessState.Alive, endpoint: "ftp://bad.internal:21"),
        };

        var membership = Substitute.For<INodeMembership>();
        membership.Identity.Returns(localIdentity);
        membership
            .GetLivenessSnapshotAsync(Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IReadOnlyList<NodeLivenessSnapshot>>(snapshots));

        var provider = new CoordinationNodeDiscoveryProvider(
            membership,
            Options.Create(new CoordinationDiscoveryOptions { AdvertisedAddress = "https://local.internal:5001" })
        );

        var nodes = await provider.GetNodesAsync(cancellationToken: AbortToken);

        nodes.Should().HaveCount(2);
        nodes[0].Id.Should().Be("node-a");
        nodes[0].Name.Should().Be("node-a");
        nodes[0].Address.Should().Be("https://node-a.internal");
        nodes[0].Port.Should().Be(5001);
        nodes[0].Tags.Should().Be("worker");

        nodes[1].Id.Should().Be("node-b");
        nodes[1].Name.Should().Be("node-b");
        nodes[1].Address.Should().Be("https://node-b.internal:5001/sub");
        nodes[1].Port.Should().Be(0);
        nodes[1].Tags.Should().BeEmpty();
    }

    [Fact]
    public async Task should_exclude_node_matching_current_node_identity()
    {
        var peerA = new NodeIdentity(new NodeId("node-a"), new NodeIncarnation(1));
        var peerB = new NodeIdentity(new NodeId("node-b"), new NodeIncarnation(1));

        var membership = Substitute.For<INodeMembership>();
        membership.Identity.Returns((NodeIdentity?)null);
        membership
            .GetLivenessSnapshotAsync(Arg.Any<CancellationToken>())
            .Returns(
                ValueTask.FromResult<IReadOnlyList<NodeLivenessSnapshot>>([
                    _Snapshot(peerA, NodeLivenessState.Alive, "https://node-a.internal:5001"),
                    _Snapshot(peerB, NodeLivenessState.Alive, "https://node-b.internal:5001"),
                ])
            );

        var provider = new CoordinationNodeDiscoveryProvider(
            membership,
            Options.Create(new CoordinationDiscoveryOptions { AdvertisedAddress = "https://node-a.internal:5001" }),
            new CurrentNodeIdentity("node-a")
        );

        var nodes = await provider.GetNodesAsync(cancellationToken: AbortToken);

        nodes.Should().ContainSingle(n => n.Name == "node-b");
    }

    [Fact]
    public async Task should_resolve_single_node_by_name_with_custom_endpoint_key()
    {
        var peer = new NodeIdentity(new NodeId("node-a"), new NodeIncarnation(3));
        var snapshot = new NodeLivenessSnapshot(
            peer,
            NodeLivenessState.Alive,
            Role: null,
            Metadata: new Dictionary<string, string>(StringComparer.Ordinal),
            LastHeartbeatAt: _Now
        )
        {
            Endpoints = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["custom.dashboard"] = "http://node-a.internal:8080",
            },
        };

        var membership = Substitute.For<INodeMembership>();
        membership
            .GetLivenessSnapshotAsync(Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IReadOnlyList<NodeLivenessSnapshot>>([snapshot]));

        var provider = new CoordinationNodeDiscoveryProvider(
            membership,
            Options.Create(
                new CoordinationDiscoveryOptions
                {
                    AdvertisedAddress = "http://local.internal:8080",
                    EndpointKey = "custom.dashboard",
                }
            )
        );

        var found = await provider.GetNodeAsync("node-a", cancellationToken: AbortToken);
        var missing = await provider.GetNodeAsync("node-missing", cancellationToken: AbortToken);

        found.Should().NotBeNull();
        found!.Address.Should().Be("http://node-a.internal");
        found.Port.Should().Be(8080);
        missing.Should().BeNull();
    }

    [Fact]
    public async Task should_name_a_peer_by_node_id_so_the_name_survives_a_restart()
    {
        var local = new NodeIdentity(new NodeId("node-local"), new NodeIncarnation(5));
        var localBeforeRestart = new NodeIdentity(new NodeId("node-local"), new NodeIncarnation(4));
        var peerAfterRestart = new NodeIdentity(new NodeId("node-a"), new NodeIncarnation(9));

        var membership = Substitute.For<INodeMembership>();
        membership.Identity.Returns(local);
        membership
            .GetLivenessSnapshotAsync(Arg.Any<CancellationToken>())
            .Returns(
                ValueTask.FromResult<IReadOnlyList<NodeLivenessSnapshot>>([
                    _Snapshot(local, NodeLivenessState.Alive, "https://local.internal:5001"),
                    _Snapshot(localBeforeRestart, NodeLivenessState.Alive, "https://local-old.internal:5001"),
                    _Snapshot(peerAfterRestart, NodeLivenessState.Alive, "https://node-a.internal:5001"),
                ])
            );

        var provider = new CoordinationNodeDiscoveryProvider(
            membership,
            Options.Create(new CoordinationDiscoveryOptions { AdvertisedAddress = "https://local.internal:5001" })
        );

        var nodes = await provider.GetNodesAsync(cancellationToken: AbortToken);
        var found = await provider.GetNodeAsync("node-a", cancellationToken: AbortToken);

        nodes.Should().ContainSingle().Which.Name.Should().Be("node-a");
        found.Should().NotBeNull();
    }

    private static NodeLivenessSnapshot _Snapshot(
        NodeIdentity identity,
        NodeLivenessState state,
        string? endpoint,
        string? role = null
    )
    {
        var endpoints = new Dictionary<string, string>(StringComparer.Ordinal);
        if (endpoint is not null)
        {
            endpoints[CoordinationDiscoveryOptions.DefaultEndpointKey] = endpoint;
        }

        return new NodeLivenessSnapshot(
            identity,
            state,
            role,
            new Dictionary<string, string>(StringComparer.Ordinal),
            _Now
        )
        {
            Endpoints = endpoints,
        };
    }
}
