// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.InteropServices;
using Headless.Redis;
using StackExchange.Redis;

namespace Headless.Coordination.Redis.Scripts;

/// <summary>Prunes expired coordination liveness entries without deleting generation counters.</summary>
internal sealed class RedisMembershipCleanupScriptDefinition : RedisScriptDefinition
{
    public static RedisMembershipCleanupScriptDefinition Instance { get; } = new();

    private RedisMembershipCleanupScriptDefinition()
        : base(
            """
            local nowSecMicro = redis.call('TIME')
            local nowMs = (tonumber(nowSecMicro[1]) * 1000) + math.floor(tonumber(nowSecMicro[2]) / 1000)
            local entries = redis.call('hgetall', @knownKey)
            local removed = 0
            local liveNodeIds = {}

            redis.call('zremrangebyscore', @liveKey, '-inf', nowMs)

            -- Pass 1: prune expired member payloads; remember node-ids that still have a surviving member.
            for i = 1, #entries, 2 do
              local member = entries[i]
              local payloadText = entries[i + 1]
              local payload = cjson.decode(payloadText)
              local ageMs = nowMs - tonumber(payload['last_beat_ms'])
              if ageMs >= tonumber(@pruneMs) then
                redis.call('hdel', @knownKey, member)
                redis.call('zrem', @liveKey, member)
                removed = removed + 1
              else
                local nodeId = string.match(member, '^(.+)@([0-9]+)$')
                if nodeId ~= nil then
                  liveNodeIds[nodeId] = true
                end
              end
            end

            -- Pass 2: sweep orphaned generation mirrors so :gen-mirror cannot grow with every node-id ever seen.
            -- A mirror is retained only while its node still has a surviving member payload. The durable
            -- :gen: counter is never touched, so a restarting node re-mirrors on its next allocate/heartbeat.
            local mirrorNodeIds = redis.call('hkeys', @genMirrorKey)
            for i = 1, #mirrorNodeIds do
              local nodeId = mirrorNodeIds[i]
              if not liveNodeIds[nodeId] then
                redis.call('hdel', @genMirrorKey, nodeId)
              end
            end

            return removed
            """
        ) { }
}

#pragma warning disable IDE1006 // camelCase mirrors the Lua @param token names
/// <summary>Parameters for <see cref="RedisMembershipCleanupScriptDefinition"/>.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct CleanupParams(RedisKey knownKey, RedisKey liveKey, RedisKey genMirrorKey, long pruneMs);
#pragma warning restore IDE1006
