// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Checks;
using Headless.Coordination.Redis.Scripts;
using Headless.Redis;
using Headless.Serializer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Headless.Coordination.Redis;

internal sealed partial class RedisMembershipStore(
    IConnectionMultiplexer multiplexer,
    [FromKeyedServices(RedisCoordinationServiceKeys.ScriptsLoader)] HeadlessRedisScriptsLoader scriptsLoader,
    IOptions<CoordinationOptions> coordinationOptions,
    IOptions<RedisCoordinationOptions> redisOptions,
    [FromKeyedServices(CoordinationOptions.JsonSerializerServiceKey)] IJsonSerializer serializer,
    ILogger<RedisMembershipStore> logger
) : IMembershipStore
{
    // The guarded heartbeat script returns this when the node's generation key is gone: the store was flushed or
    // failed over without the key, so the incarnation it fences against no longer exists anywhere.
    private const int _GenerationMissing = -1;

    private readonly ConcurrentDictionary<NodeIdentity, NodeDescriptor> _descriptors = new();

    // Metadata and endpoints serialized once at descriptor upsert and reused on the hot heartbeat path.
    private readonly ConcurrentDictionary<NodeIdentity, string> _metadataJson = new();
    private readonly ConcurrentDictionary<NodeIdentity, string> _endpointsJson = new();

    private CoordinationOptions Options => coordinationOptions.Value;

    private RedisCoordinationOptions RedisOptions => redisOptions.Value;

    // KeyPrefix and ClusterName are fixed once options bind, but IOptions<T>.Value must not be read in a field
    // initializer before the options pipeline has run, so the invariant Redis keys (and the brace validation) are
    // built on first use. They live in one immutable object published by reference: a reference write is atomic,
    // while a RedisKey? field is a multi-word struct that a concurrent first call can read half-written (HasValue
    // set over a default key), which StackExchange.Redis rejects as a null key.
    private MembershipKeys? _keys;

    private MembershipKeys _Keys() => LazyInitializer.EnsureInitialized(ref _keys, _CreateKeys);

    private MembershipKeys _CreateKeys() =>
        new(
            _ClusterKey("known"),
            _ClusterKey("live"),
            _ClusterKey("gen-mirror"),
            $"{Options.KeyPrefix}{{{Options.ClusterName}}}:gen:"
        );

    private sealed record MembershipKeys(RedisKey Known, RedisKey Live, RedisKey GenMirror, string GenKeyPrefix);

    private IDatabase Db => multiplexer.GetDatabase();

    public async ValueTask<NodeIncarnation> AllocateIncarnationAsync(
        NodeId nodeId,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var value = await scriptsLoader
            .EvaluateAsync(
                Db,
                RedisMembershipAllocateIncarnationScriptDefinition.Instance,
                new AllocateIncarnationParams(_GenKey(nodeId), _GenMirrorKey(), nodeId.Value),
                cancellationToken
            )
            .ConfigureAwait(false);

        // The allocate script returns the incarnation as an exact decimal string (never nil), which RedisResult parses.
        return new NodeIncarnation((long)value);
    }

    public async ValueTask<bool> UpsertDescriptorAsync(
        NodeDescriptor descriptor,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var metadataJson = _SerializeDictionary(descriptor.Metadata);
        var endpointsJson = _SerializeDictionary(descriptor.Endpoints);

        // Durably establish liveness at register by running the same guarded write the first heartbeat would
        // have done (HSET role/metadata/endpoints into :known, ZADD member into :live with server TIME, gated on the
        // freshly-allocated incarnation). A stale/impossible incarnation is rejected.
        var result = await scriptsLoader
            .EvaluateAsync(
                Db,
                RedisMembershipHeartbeatScriptDefinition.Instance,
                _CreateHeartbeatParams(
                    descriptor.Identity,
                    descriptor.Role,
                    metadataJson,
                    endpointsJson,
                    dutyAgesJson: string.Empty,
                    allowCreate: true
                ),
                cancellationToken
            )
            .ConfigureAwait(false);

        // 0 (superseded incarnation) and -1 (generation key missing) both refuse. A missing key here means the store
        // lost the generation between allocate and register; the caller fails startup either way, so no reset log.
        if ((int)result <= 0)
        {
            return false;
        }

        // Write-through cache for the hot heartbeat path, filled only for an accepted registration so a refused
        // identity never leaves role/metadata/endpoints behind.
        _descriptors[descriptor.Identity] = descriptor;
        _metadataJson[descriptor.Identity] = metadataJson;
        _endpointsJson[descriptor.Identity] = endpointsJson;
        _ForgetSupersededIncarnations(descriptor.Identity);

        return true;
    }

    // A process that rejoins registers a new incarnation each time, and the store refuses every beat of the ones before.
    private void _ForgetSupersededIncarnations(NodeIdentity current)
    {
        foreach (var (identity, _) in _descriptors)
        {
            if (identity.NodeId == current.NodeId && identity.Incarnation < current.Incarnation)
            {
                _descriptors.TryRemove(identity, out _);
                _metadataJson.TryRemove(identity, out _);
                _endpointsJson.TryRemove(identity, out _);
            }
        }
    }

    public async ValueTask<bool> HeartbeatAsync(
        MembershipHeartbeatRequest heartbeat,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(heartbeat);
        cancellationToken.ThrowIfCancellationRequested();

        var identity = heartbeat.Identity;

        _descriptors.TryGetValue(identity, out var descriptor);

        // Cleanup is owned by RedisMembershipCleanupService (5-min interval); the heartbeat path no longer prunes.
        var result = await scriptsLoader
            .EvaluateAsync(
                Db,
                RedisMembershipHeartbeatScriptDefinition.Instance,
                _CreateHeartbeatParams(
                    identity,
                    descriptor?.Role,
                    _MetadataJson(identity, descriptor),
                    _EndpointsJson(identity, descriptor),
                    MembershipDutyAgesFormat.Serialize(heartbeat.DutyAges) ?? string.Empty,
                    allowCreate: false
                ),
                cancellationToken
            )
            .ConfigureAwait(false);

        var outcome = (int)result;

        if (outcome == _GenerationMissing)
        {
            LogCoordinationStoreReset(logger, identity);
        }

        return outcome > 0;
    }

    public async ValueTask LeaveAsync(NodeIdentity identity, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _descriptors.TryGetValue(identity, out var descriptor);

        await scriptsLoader
            .EvaluateAsync(
                Db,
                RedisMembershipLeaveScriptDefinition.Instance,
                new LeaveParams(
                    _KnownKey(),
                    _LiveKey(),
                    _GenMirrorKey(),
                    _GenKey(identity.NodeId),
                    identity.NodeId.Value,
                    identity.ToString(),
                    identity.Incarnation.Value,
                    _ToMilliseconds(Options.DeadThreshold),
                    descriptor?.Role ?? string.Empty,
                    _MetadataJson(identity, descriptor),
                    _EndpointsJson(identity, descriptor)
                ),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    // The read path performs opportunistic writes (stale-member prune and generation-mirror backfill) and
    // therefore must target a writable Redis primary; routing it to a read-only replica will fail.
    public async ValueTask<IReadOnlyList<NodeLivenessSnapshot>> ReadLivenessAsync(
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var result = await scriptsLoader
            .EvaluateAsync(
                Db,
                RedisMembershipReadScriptDefinition.Instance,
                new ReadParams(
                    _KnownKey(),
                    _LiveKey(),
                    _GenMirrorKey(),
                    _GenKeyPrefix(),
                    _ToMilliseconds(Options.SuspicionThreshold),
                    _ToMilliseconds(Options.DeadThreshold),
                    _OperationalPruneMilliseconds(),
                    nameof(NodeLivenessState.Alive),
                    nameof(NodeLivenessState.Suspected),
                    nameof(NodeLivenessState.Dead)
                ),
                cancellationToken
            )
            .ConfigureAwait(false);

        return _ParseSnapshots((RedisResult[]?)result);
    }

    // Targeted single-member read. Unlike ReadLivenessAsync this performs no writes (no prune, no mirror
    // backfill), so it does not require a writable primary — but it is left on the default database for
    // simplicity. Resolves generation mirror-first with gen: fallback and applies the operational prune
    // window as a read-only absent cutoff, matching the snapshot's delete-and-omit.
    public async ValueTask<NodeLivenessState?> ReadNodeLivenessAsync(
        NodeIdentity identity,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var result = await scriptsLoader
            .EvaluateAsync(
                Db,
                RedisMembershipReadNodeLivenessScriptDefinition.Instance,
                new ReadNodeLivenessParams(
                    _KnownKey(),
                    _GenMirrorKey(),
                    _GenKey(identity.NodeId),
                    identity.NodeId.Value,
                    identity.ToString(),
                    identity.Incarnation.Value,
                    _ToMilliseconds(Options.SuspicionThreshold),
                    _ToMilliseconds(Options.DeadThreshold),
                    _OperationalPruneMilliseconds(),
                    nameof(NodeLivenessState.Alive),
                    nameof(NodeLivenessState.Suspected),
                    nameof(NodeLivenessState.Dead)
                ),
                cancellationToken
            )
            .ConfigureAwait(false);

        return result.IsNull ? null : Enum.Parse<NodeLivenessState>((string)result!);
    }

    // Live-node fast path: read Alive current-generation identities straight from the :live sorted set
    // (ZRANGEBYSCORE) instead of HGETALL-scanning and decoding the whole :known hash. Read-only — no prune, no
    // mirror backfill — so it does not require a writable primary, but it is left on the default database for
    // simplicity. The script resolves each candidate's generation mirror-first with a gen: fallback so a
    // superseded incarnation is excluded even while still alive-by-score.
    public async ValueTask<IReadOnlyList<NodeIdentity>> ReadLiveNodesAsync(
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var result = await scriptsLoader
            .EvaluateAsync(
                Db,
                RedisMembershipReadLiveNodesScriptDefinition.Instance,
                new ReadLiveNodesParams(
                    _LiveKey(),
                    _GenMirrorKey(),
                    _GenKeyPrefix(),
                    _ToMilliseconds(Options.SuspicionThreshold),
                    _ToMilliseconds(Options.DeadThreshold)
                ),
                cancellationToken
            )
            .ConfigureAwait(false);

        return _ParseLiveNodes((RedisResult[]?)result);
    }

    internal async ValueTask CleanupAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        await scriptsLoader
            .EvaluateAsync(
                Db,
                RedisMembershipCleanupScriptDefinition.Instance,
                new CleanupParams(_KnownKey(), _LiveKey(), _GenMirrorKey(), _OperationalPruneMilliseconds()),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private NodeLivenessSnapshot[] _ParseSnapshots(RedisResult[]? result)
    {
        if (result is null || result.Length == 0)
        {
            return [];
        }

        var snapshots = new List<NodeLivenessSnapshot>(result.Length);

        foreach (var item in result)
        {
            var fields = (RedisResult[]?)item;

            if (fields is null || fields.Length < 5)
            {
                // Local contract violation on the script's return shape, not an error raised by the Redis
                // server, so InvalidOperationException (matching _ClusterKey below) is the precise type.
                throw new InvalidOperationException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Unexpected coordination membership read script result shape (length={fields?.Length ?? 0}, expected >= 5)."
                    )
                );
            }

            var identity = NodeIdentity.Parse((string)fields[0]!);
            var state = Enum.Parse<NodeLivenessState>((string)fields[1]!);
            var role = (string)fields[2]!;
            var metadataJson = (string)fields[3]!;
            var lastBeat = DateTimeOffset.FromUnixTimeMilliseconds((long)fields[4]);
            var endpointsJson = fields.Length >= 6 ? (string)fields[5]! : "{}";
            var dutyAgesJson = fields.Length >= 7 ? (string?)fields[6] : null;

            snapshots.Add(
                new NodeLivenessSnapshot(
                    identity,
                    state,
                    string.IsNullOrEmpty(role) ? null : role,
                    _DeserializeDictionary(metadataJson),
                    lastBeat
                )
                {
                    Endpoints = _DeserializeDictionary(endpointsJson),
                    DutyAges = MembershipDutyAgesFormat.Parse(dutyAgesJson),
                }
            );
        }

        // The read Lua already returns members sorted (table.sort); no C# re-sort is needed.
        return [.. snapshots];
    }

    private static NodeIdentity[] _ParseLiveNodes(RedisResult[]? result)
    {
        if (result is null || result.Length == 0)
        {
            return [];
        }

        var identities = new NodeIdentity[result.Length];

        // The script already returns members sorted (table.sort); no C# re-sort is needed.
        for (var i = 0; i < result.Length; i++)
        {
            identities[i] = NodeIdentity.Parse((string)result[i]!);
        }

        return identities;
    }

    private string _MetadataJson(NodeIdentity identity, NodeDescriptor? descriptor)
    {
        return _metadataJson.TryGetValue(identity, out var cached)
            ? cached
            : _SerializeDictionary(descriptor?.Metadata);
    }

    private string _EndpointsJson(NodeIdentity identity, NodeDescriptor? descriptor)
    {
        return _endpointsJson.TryGetValue(identity, out var cached)
            ? cached
            : _SerializeDictionary(descriptor?.Endpoints);
    }

    private RedisKey _LiveKey()
    {
        return _Keys().Live;
    }

    private RedisKey _KnownKey()
    {
        return _Keys().Known;
    }

    private RedisKey _GenMirrorKey()
    {
        return _Keys().GenMirror;
    }

    private RedisKey _GenKey(NodeId nodeId)
    {
        return _Keys().GenKeyPrefix + nodeId.Value;
    }

    private string _GenKeyPrefix()
    {
        return _Keys().GenKeyPrefix;
    }

    private RedisKey _ClusterKey(string suffix)
    {
        if (
            Options.ClusterName.Contains('{', StringComparison.Ordinal)
            || Options.ClusterName.Contains('}', StringComparison.Ordinal)
        )
        {
            throw new InvalidOperationException(
                "Redis coordination cluster names cannot contain Redis hash-tag braces."
            );
        }

        return $"{Options.KeyPrefix}{{{Options.ClusterName}}}:{suffix}";
    }

    private long _OperationalPruneMilliseconds()
    {
        var minimum = Options.DeadThreshold + Options.DeadRetentionWindow;
        var retention = RedisOptions.RedisKnownNodeRetention < minimum ? minimum : RedisOptions.RedisKnownNodeRetention;

        return _ToMilliseconds(retention);
    }

    private HeartbeatParams _CreateHeartbeatParams(
        NodeIdentity identity,
        string? role,
        string metadataJson,
        string endpointsJson,
        string dutyAgesJson,
        bool allowCreate
    )
    {
        return new(
            _LiveKey(),
            _KnownKey(),
            _GenMirrorKey(),
            _GenKey(identity.NodeId),
            identity.NodeId.Value,
            identity.ToString(),
            identity.Incarnation.Value,
            _ToMilliseconds(Options.DeadThreshold),
            allowCreate ? 1 : 0,
            role ?? string.Empty,
            metadataJson,
            endpointsJson,
            dutyAgesJson
        );
    }

    private static long _ToMilliseconds(TimeSpan value)
    {
        return (long)Math.Ceiling(value.TotalMilliseconds);
    }

    private string _SerializeDictionary(IReadOnlyDictionary<string, string>? value)
    {
        return serializer.SerializeToString(value ?? new Dictionary<string, string>(StringComparer.Ordinal)) ?? "{}";
    }

    private Dictionary<string, string> _DeserializeDictionary(string value)
    {
        return serializer.Deserialize<Dictionary<string, string>>(value) ?? [with(StringComparer.Ordinal)];
    }

    [LoggerMessage(
        EventId = 2,
        EventName = "RedisCoordinationStoreReset",
        Level = LogLevel.Error,
        Message = "Coordination store reset: the Redis generation key for {Identity} is missing (flushed, or lost in a failover), so its heartbeat was refused and the node fail-stops."
    )]
    // ReSharper disable once InconsistentNaming
    private static partial void LogCoordinationStoreReset(ILogger logger, NodeIdentity identity);
}
