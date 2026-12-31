// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using Headless.Checks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Dashboard;

/// <summary>
/// The dashboard nodes this node forwards to: the entries of service discovery, read when a request first needs them
/// and kept for a few seconds, and what the last forwarded call to each found.
/// </summary>
/// <remarks>
/// <para>
/// Discovery is never called at startup. A request for a node name discovery does not list resolves to nothing, so
/// a <c>?node=</c> value or a stream topic can never send a call to an address the caller chose. This node's own
/// entry is left out, so it never forwards to itself.
/// </para>
/// <para>
/// Entries with the same name, such as the instances of one Consul service, are one node, tried in order.
/// </para>
/// </remarks>
internal sealed class PeerDirectory(
    IServiceProvider services,
    IOptions<HeadlessDashboardOptions> options,
    TimeProvider timeProvider,
    ILogger<PeerDirectory> logger
) : IDisposable
{
    /// <summary>
    /// How long one discovery answer is used before discovery is asked again. A peer that leaves discovery is seen at
    /// most this long plus one change-reader poll later, and its views must go stale within 5 seconds, so it stays
    /// well under 4 seconds.
    /// </summary>
    internal static readonly TimeSpan DiscoveryLifetime = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Real-time I/O ceiling for one service discovery read, so a hung discovery backend cannot monopolize the refresh
    /// lock forever. Internal so tests can shorten it without real waits.
    /// </summary>
    internal TimeSpan DiscoveryTimeout { get; set; } = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<string, PeerStatus> _status = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private ImmutableArray<CurrentNodeIdentity> _localIdentities = services.GetService<CurrentNodeIdentity>()
        is { } identity
        ? [identity]
        : [];
    private DiscoverySnapshot _snapshot = new(
        Peers: null,
        ReadAt: default,
        DiscoveryState: "Discovery has not been read yet."
    );

    /// <summary>
    /// Registers an additional local node identity (such as a module's configured NodeName or membership node id)
    /// so this node recognizes calls addressed to it and never calls itself as a peer.
    /// </summary>
    /// <remarks>
    /// Module factories run while <c>MapHeadlessDashboard</c> maps endpoints (through
    /// <see cref="DashboardManifestProvider"/> and <see cref="DashboardModuleCatalog"/>), so every module's identity is
    /// registered before any forwarded call can reach a module endpoint.
    /// </remarks>
    internal void AddLocalName(CurrentNodeIdentity identity)
    {
        Argument.IsNotNull(identity);
        ImmutableInterlocked.Update(ref _localIdentities, static (current, next) => current.Add(next), identity);
    }

    /// <summary>Gets a value indicating whether forwarding is on and a discovery provider is registered.</summary>
    public bool IsEnabled =>
        options.Value.Forwarding.IsEnabled && services.GetService<INodeDiscoveryProvider>() is not null;

    /// <summary>Gets what the last discovery read found, for the "No node reachable" state.</summary>
    public string DiscoveryState => Volatile.Read(ref _snapshot).DiscoveryState;

    /// <summary>Returns the peers discovery lists now, without this node.</summary>
    public async Task<IReadOnlyList<DiscoveredPeer>> GetPeersAsync(CancellationToken cancellationToken)
    {
        if (!IsEnabled)
        {
            return [];
        }

        var snapshot = Volatile.Read(ref _snapshot);

        if (snapshot.Peers is { } cached && timeProvider.GetUtcNow() - snapshot.ReadAt < DiscoveryLifetime)
        {
            return cached;
        }

        // While one caller is already refreshing discovery, serve other callers the last answer instead of stalling
        // them behind the refresh lock. Without a last answer yet, wait for the first read.
        if (snapshot.Peers is not null)
        {
            if (!await _refresh.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            {
                return snapshot.Peers;
            }
        }
        else
        {
            await _refresh.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var current = Volatile.Read(ref _snapshot);

            if (current.Peers is { } fresh && timeProvider.GetUtcNow() - current.ReadAt < DiscoveryLifetime)
            {
                return fresh;
            }

            var next = await _ReadAsync(current.Peers, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _snapshot, next);

            // A node that left discovery has no state to report any more.
            var nextPeers = next.Peers!;
            foreach (var name in _status.Keys)
            {
                if (!nextPeers.Any(peer => string.Equals(peer.Name, name, StringComparison.Ordinal)))
                {
                    _status.TryRemove(name, out _);
                }
            }

            return nextPeers;
        }
        finally
        {
            _refresh.Release();
        }
    }

    /// <summary>Returns the peer named <paramref name="node"/>, or <see langword="null"/> when discovery lists none.</summary>
    public async Task<DiscoveredPeer?> FindAsync(string? node, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(node) || IsLocal(node))
        {
            return null;
        }

        var peers = await GetPeersAsync(cancellationToken).ConfigureAwait(false);

        return peers.FirstOrDefault(peer => string.Equals(peer.Name, node, StringComparison.Ordinal));
    }

    /// <summary>Returns whether <paramref name="node"/> names this node.</summary>
    public bool IsLocal(string node)
    {
        if (string.IsNullOrEmpty(node))
        {
            return false;
        }

        foreach (var identity in _localIdentities)
        {
            if (identity.Name is { Length: > 0 } localName && string.Equals(node, localName, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Records what a forwarded call to <paramref name="node"/> found.</summary>
    public void Report(string node, PeerState state)
    {
        _status[node] = new PeerStatus(state, timeProvider.GetUtcNow());
    }

    /// <summary>Returns what the last forwarded call to <paramref name="node"/> found, or null before the first.</summary>
    public PeerStatus? StatusOf(string node) => _status.GetValueOrDefault(node);

    public void Dispose() => _refresh.Dispose();

    private async Task<DiscoverySnapshot> _ReadAsync(
        IReadOnlyList<DiscoveredPeer>? previousPeers,
        CancellationToken cancellationToken
    )
    {
        var discovery = services.GetRequiredService<INodeDiscoveryProvider>();
        IList<DashboardNode> nodes;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(DiscoveryTimeout);

        try
        {
            nodes = await discovery.GetNodesAsync(cancellationToken: timeout.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            // Discovery being down or timing out must not fail the request that asked for peers: keep the last answer.
            logger.DiscoveryFailed(e);
            var failureState = "Service discovery did not answer (" + e.GetType().Name + ").";

            return new DiscoverySnapshot(previousPeers ?? [], timeProvider.GetUtcNow(), failureState);
        }

        // A provider may return normally after its caller cancelled, with whatever it had by then. Storing that would
        // show every other caller, such as the watch that replaced a stopped one, that live peers are gone.
        cancellationToken.ThrowIfCancellationRequested();

        var peers = new List<DiscoveredPeer>();
        var unusable = new List<string>();

        foreach (
            var group in nodes
                .Where(node => !IsLocal(node.Name))
                .GroupBy(static node => node.Name, StringComparer.Ordinal)
        )
        {
            var callable = group
                .Select(static node => (Node: node, Uri: _AddressOf(node)))
                .Where(static entry => entry.Uri is not null)
                .ToArray();

            if (callable.Length > 0)
            {
                peers.Add(
                    new DiscoveredPeer(group.Key, [.. callable.Select(static entry => entry.Uri!)])
                    {
                        Instances = [.. callable.Select(static entry => _InstanceOf(entry.Node))],
                    }
                );
            }
            else
            {
                unusable.Add(group.Key);
            }
        }

        var listedCount = peers.Count + unusable.Count;
        var discoveryState = listedCount switch
        {
            0 => "Service discovery lists no other node.",
            _ when unusable.Count == 0 => string.Create(
                CultureInfo.InvariantCulture,
                $"Service discovery lists {listedCount} node(s)."
            ),
            _ => string.Create(
                CultureInfo.InvariantCulture,
                $"Service discovery lists {listedCount} node(s); it gave no usable address for {string.Join(", ", unusable)}."
            ),
        };

        return new DiscoverySnapshot(peers, timeProvider.GetUtcNow(), discoveryState);
    }

    private sealed record DiscoverySnapshot(
        IReadOnlyList<DiscoveredPeer>? Peers,
        DateTimeOffset ReadAt,
        string DiscoveryState
    );

    private static DiscoveredPeerInstance _InstanceOf(DashboardNode node) =>
        new(
            node.Address,
            node.Port,
            node.Tags?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? []
        );

    private static Uri? _AddressOf(DashboardNode node)
    {
        if (string.IsNullOrWhiteSpace(node.Address) || node.Port is < 0 or > ushort.MaxValue)
        {
            return null;
        }

        if (!Uri.TryCreate(node.Address, UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (
            (
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
                && !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal)
            ) || string.IsNullOrWhiteSpace(uri.Host)
        )
        {
            return null;
        }

        // Drop user info so credentials never enter request URIs and empty-username forms do not throw later.
        var builder = new UriBuilder(uri) { UserName = string.Empty, Password = string.Empty };

        if (node.Port > 0)
        {
            builder.Port = node.Port;
        }

        return builder.Uri;
    }
}

internal static partial class PeerDirectoryLog
{
    [LoggerMessage(
        EventId = 2150,
        EventName = "MessagingDashboardDiscoveryFailed",
        Level = LogLevel.Warning,
        Message = "The Messaging dashboard could not read service discovery; peers are shown from the last answer"
    )]
    public static partial void DiscoveryFailed(this ILogger logger, Exception exception);
}
