// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Coordination;

/// <summary>
/// One heartbeat a node sends to its <see cref="IMembershipStore"/>: the incarnation it refreshes and the duty ages it
/// publishes with the same write.
/// </summary>
[PublicAPI]
public sealed record MembershipHeartbeatRequest
{
    /// <summary>The node incarnation the heartbeat refreshes.</summary>
    public required NodeIdentity Identity { get; init; }

    /// <summary>
    /// How long ago each duty this node declared last made progress, measured on the node's own monotonic clock at the
    /// moment it sends the heartbeat. The store replaces the incarnation's previously published map with this one in
    /// the same fenced write that refreshes its beat, and returns it on
    /// <see cref="NodeLivenessSnapshot.DutyAges"/>. Empty when the node declares no duty.
    /// </summary>
    public IReadOnlyDictionary<string, TimeSpan> DutyAges { get; init; } =
        new Dictionary<string, TimeSpan>(StringComparer.Ordinal);
}
