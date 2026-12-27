// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Dashboard;

/// <summary>
/// Represents a discovered messaging node in the dashboard federation.
/// Each node serves its own Messaging module, which the dashboard reaches through forwarding when the node is picked.
/// </summary>
[PublicAPI]
public sealed class DashboardNode
{
    /// <summary>Unique identifier assigned by the discovery backend (service ID in Consul, UID in Kubernetes).</summary>
    public required string Id { get; set; }

    /// <summary>Human-readable service name used to identify the node in the dashboard UI.</summary>
    public required string Name { get; set; }

    /// <summary>
    /// Absolute <c>http</c> or <c>https</c> address where the node's dashboard API is reachable. An IPv6 host stands
    /// in brackets (for example <c>https://[::1]</c>), and the address may carry a base path.
    /// </summary>
    public required string Address { get; set; }

    /// <summary>TCP port where the node's dashboard API is listening.</summary>
    public required int Port { get; set; }

    /// <summary>Comma-separated discovery tags associated with the node (e.g., labels from Kubernetes or tags from Consul).</summary>
    public required string Tags { get; set; }

    /// <summary>Round-trip latency measured by the last health ping, or <see langword="null"/> if not yet measured.</summary>
    public string? Latency { get; set; }
}
