// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Coordination;

/// <summary>
/// Defines shared options for coordination: cluster identity, key prefixing, heartbeat and
/// liveness thresholds, dead-record retention, and behavior when the local node loses membership.
/// Provider packages layer their own options on top.
/// </summary>
public sealed class CoordinationOptions
{
    /// <summary>
    /// The canonical configuration section path for shared coordination options (<c>Headless:Coordination</c>).
    /// </summary>
    public const string SectionPath = "Headless:Coordination";

    /// <summary>Default store key prefix applied to all coordination entries.</summary>
    public const string DefaultKeyPrefix = "coordination:";

    /// <summary>
    /// Gets the maximum cluster name length in characters. The value is combined with the node identifier
    /// to form the key, sized with <see cref="NodeId.MaxLength"/> to fit within the 900-byte clustered index limit of SQL Server.
    /// </summary>
    public const int ClusterNameMaxLength = 128;

    /// <summary>Gets the maximum node role length in characters, matching the relational descriptor column.</summary>
    public const int RoleMaxLength = 200;

    /// <summary>Gets the default cluster name used when no explicit name is configured.</summary>
    public const string DefaultClusterName = "default";

    /// <summary>
    /// Gets the dependency injection key for the <c>IJsonSerializer</c> used to serialize and deserialize coordination metadata
    /// and endpoints. Consumers can register a keyed serializer under this key to override coordination serialization
    /// independently of the global serializer.
    /// </summary>
    public const string JsonSerializerServiceKey = "Headless:Coordination:JsonSerializer";

    /// <summary>
    /// Gets or sets the prefix prepended to every coordination key written to the backing store.
    /// Changing this value after data is written leaves orphaned keys under the previous prefix.
    /// </summary>
    public string KeyPrefix { get; set; } = DefaultKeyPrefix;

    /// <summary>
    /// Gets or sets the logical cluster name. Only nodes that share the cluster name participate in mutual
    /// membership tracking. Must match <c>[A-Za-z0-9._:-]+</c> and not exceed <see cref="ClusterNameMaxLength"/> characters.
    /// </summary>
    public string ClusterName { get; set; } = DefaultClusterName;

    /// <summary>
    /// Gets or sets the optional role label for this node, written to the node descriptor during <see cref="INodeMembership.RegisterAsync"/>.
    /// Roles are informational; the system does not enforce topology based on roles. Must not exceed
    /// <see cref="RoleMaxLength"/> characters and must not contain NUL characters or unpaired UTF-16 surrogates.
    /// </summary>
    public string? Role { get; set; }

    /// <summary>
    /// Gets arbitrary key and value metadata pairs written to the node descriptor during <see cref="INodeMembership.RegisterAsync"/>,
    /// such as datacenter or version information.
    /// </summary>
    public Dictionary<string, string> Metadata { get; } = [with(StringComparer.Ordinal)];

    /// <summary>
    /// Gets named service endpoints written to the node descriptor during <see cref="INodeMembership.RegisterAsync"/>,
    /// keyed by endpoint name (for example, <c>headless.dashboard</c>).
    /// </summary>
    public Dictionary<string, string> Endpoints { get; } = [with(StringComparer.Ordinal)];

    /// <summary>
    /// Gets or sets how often the heartbeat background service calls <see cref="INodeMembership.HeartbeatAsync"/>.
    /// Must be positive and less than <see cref="SuspicionThreshold"/>.
    /// </summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets or sets the elapsed time since the last heartbeat before a node transitions to <see cref="NodeLivenessState.Suspected"/>.
    /// Must be less than <see cref="DeadThreshold"/>.
    /// </summary>
    public TimeSpan SuspicionThreshold { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Gets or sets the elapsed time since the last heartbeat before a node is permanently classified as
    /// <see cref="NodeLivenessState.Dead"/>. Once dead, the incarnation is ineligible for recovery.
    /// </summary>
    public TimeSpan DeadThreshold { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets how long before <see cref="DeadThreshold"/> the local node fences itself. The node measures its
    /// fence from the instant just before its registration write and from the start of each accepted heartbeat, and
    /// stops treating itself as a member at that anchor plus <see cref="DeadThreshold"/> minus this margin, so it stops
    /// stamping work before any peer can classify it <see cref="NodeLivenessState.Dead"/> and reclaim that work. A
    /// timer enforces the deadline even when no heartbeat completes, and <see cref="INodeMembership.Identity"/> reads
    /// <see langword="null"/> from that instant. The fence runs only on a host that runs the membership heartbeat.
    /// </summary>
    /// <remarks>
    /// Defaults to <see langword="null"/>, which means the smaller of 5 seconds and one sixth of
    /// <see cref="DeadThreshold"/> (5 seconds with the default 30-second threshold, 200 milliseconds with a
    /// 1.2-second one). That default always leaves the two heartbeat intervals the validation below requires, so a
    /// short <see cref="DeadThreshold"/> needs no explicit margin. An explicit value must be zero or greater, and
    /// <see cref="DeadThreshold"/> minus it must be at least twice <see cref="HeartbeatInterval"/>.
    /// </remarks>
    public TimeSpan? SelfFenceMargin { get; set; }

    /// <summary>
    /// Gets or sets the minimum duration dead node records are retained in the backing store before becoming
    /// eligible for removal. Must be at least twice <see cref="HeartbeatInterval"/>, so a reader is guaranteed
    /// to see the dead record at least once before it disappears. This value is a floor, not a ceiling:
    /// a provider may retain dead records longer. The relational providers prune shortly after
    /// <see cref="DeadThreshold"/>, while the Redis store keeps records for its <c>RedisKnownNodeRetention</c>
    /// (7 days by default). Consumers must classify by <see cref="NodeLivenessState"/> rather than assume dead
    /// records are removed immediately after this window.
    /// </summary>
    public TimeSpan DeadRetentionWindow { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets the action taken when the local process detects that its own membership identity is lost,
    /// such as when another node supersedes the incarnation, the store evicts the heartbeat, or the store stays
    /// unreachable until the process fences itself.
    /// </summary>
    public MembershipLostBehavior MembershipLostBehavior { get; set; } = MembershipLostBehavior.StopApplication;
}
