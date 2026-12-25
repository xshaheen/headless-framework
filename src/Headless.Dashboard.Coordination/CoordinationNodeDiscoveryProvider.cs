// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Microsoft.Extensions.Options;

namespace Headless.Dashboard.Coordination;

/// <summary>
/// Resolves peer dashboard nodes from Coordination membership by reading live members' published dashboard endpoints.
/// </summary>
internal sealed class CoordinationNodeDiscoveryProvider(
    INodeMembership membership,
    IOptions<CoordinationDiscoveryOptions> options,
    CurrentNodeIdentity? currentNodeIdentity = null
) : INodeDiscoveryProvider
{
    public async Task<IList<DashboardNode>> GetNodesAsync(
        string? ns = null,
        CancellationToken cancellationToken = default
    )
    {
        var snapshots = await membership.GetLivenessSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var endpointKey = options.Value.EndpointKey;
        var localNodeId = membership.Identity?.NodeId.Value;
        var localName = currentNodeIdentity?.Name;
        var nodes = new List<DashboardNode>();

        foreach (var snapshot in snapshots)
        {
            if (snapshot.State != NodeLivenessState.Alive)
            {
                continue;
            }

            // A peer is named by its node id, not its node@incarnation identity: the incarnation changes on every
            // restart, and Messaging embeds the node name in each object id, so an id copied before a restart must
            // still name the same node. Two live incarnations of one node id are one node with two addresses.
            var nodeName = snapshot.Identity.NodeId.Value;

            if (
                string.Equals(nodeName, localNodeId, StringComparison.Ordinal)
                || string.Equals(nodeName, localName, StringComparison.Ordinal)
            )
            {
                continue;
            }

            if (
                !snapshot.Endpoints.TryGetValue(endpointKey, out var rawAddress)
                || !_TryParseEndpoint(rawAddress, out var address, out var port)
            )
            {
                continue;
            }

            nodes.Add(
                new DashboardNode
                {
                    Id = nodeName,
                    Name = nodeName,
                    Address = address,
                    Port = port,
                    Tags = snapshot.Role ?? string.Empty,
                }
            );
        }

        return nodes;
    }

    public async Task<DashboardNode?> GetNodeAsync(
        string nodeName,
        string? ns = null,
        CancellationToken cancellationToken = default
    )
    {
        var nodes = await GetNodesAsync(ns, cancellationToken).ConfigureAwait(false);

        return nodes.FirstOrDefault(node => string.Equals(node.Name, nodeName, StringComparison.Ordinal));
    }

    private static bool _TryParseEndpoint(string? rawAddress, out string address, out int port)
    {
        address = string.Empty;
        port = 0;

        if (
            !Uri.TryCreate(rawAddress, UriKind.Absolute, out var uri)
            || (
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            )
            || string.IsNullOrWhiteSpace(uri.Host)
        )
        {
            return false;
        }

        if (string.IsNullOrEmpty(uri.AbsolutePath) || string.Equals(uri.AbsolutePath, "/", StringComparison.Ordinal))
        {
            address = $"{uri.Scheme}://{uri.Host}";
            port = uri.Port;
        }
        else
        {
            address = uri.AbsoluteUri.TrimEnd('/');
            port = 0;
        }

        return true;
    }
}
