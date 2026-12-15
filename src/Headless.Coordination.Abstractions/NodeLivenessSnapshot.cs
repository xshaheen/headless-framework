// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Coordination;

/// <summary>
/// Represents a point-in-time liveness record for a single node incarnation, returned by
/// <see cref="INodeMembership.GetLivenessSnapshotAsync"/>.
/// </summary>
/// <param name="Identity">The node and incarnation identity this snapshot describes.</param>
/// <param name="State">The liveness state computed from the last heartbeat timestamp.</param>
/// <param name="Role">The role label registered by the node, or <see langword="null"/> if not set.</param>
/// <param name="Metadata">Metadata dictionary registered by the node at join time.</param>
/// <param name="LastHeartbeatAt">
/// The store-clock instant of the incarnation's latest accepted heartbeat or registration: the value
/// <paramref name="State"/> is computed from. After a graceful leave the relational stores keep the last real beat,
/// while Redis marks the leave by backdating it one dead threshold, so on Redis a left node does not report its true
/// last beat.
/// </param>
[PublicAPI]
public sealed record NodeLivenessSnapshot(
    NodeIdentity Identity,
    NodeLivenessState State,
    string? Role,
    IReadOnlyDictionary<string, string> Metadata,
    DateTimeOffset LastHeartbeatAt
)
{
    /// <summary>
    /// Gets named service endpoints registered by the node at join time, keyed by endpoint name.
    /// </summary>
    public IReadOnlyDictionary<string, string> Endpoints { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// Gets how long ago each maintenance duty the node declared last made progress, keyed by duty name, as the node
    /// measured it on its own monotonic clock when it sent the heartbeat stamped <see cref="LastHeartbeatAt"/>. Empty
    /// when the node declares no duty, or registered and has not heartbeated yet.
    /// </summary>
    /// <remarks>
    /// To compare two nodes' ages, anchor each to the same store-clock instant through their
    /// <see cref="LastHeartbeatAt"/> values: a node's age now is its published age plus the time since its beat. Never
    /// compare an age with an application-clock reading.
    /// </remarks>
    public IReadOnlyDictionary<string, TimeSpan> DutyAges { get; init; } =
        new Dictionary<string, TimeSpan>(StringComparer.Ordinal);
}
