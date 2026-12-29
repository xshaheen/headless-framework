// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.InteropServices;
using Headless.Redis;
using StackExchange.Redis;

namespace Headless.Coordination.Redis.Scripts;

/// <summary>Stores a guarded coordination heartbeat using Redis server time.</summary>
internal sealed class RedisMembershipHeartbeatScriptDefinition : RedisScriptDefinition
{
    public static RedisMembershipHeartbeatScriptDefinition Instance { get; } = new();

    private RedisMembershipHeartbeatScriptDefinition()
        : base(
            """
            local current = redis.call('get', @genKey)
            -- A missing generation key means the store lost it (flush or lossy failover), not a superseded
            -- incarnation; -1 lets the client name the reset while refusing the beat exactly like 0.
            if current == false then
              return -1
            end
            if tonumber(current) ~= tonumber(@incarnation) then
              return 0
            end

            local nowSecMicro = redis.call('TIME')
            local nowMs = (tonumber(nowSecMicro[1]) * 1000) + math.floor(tonumber(nowSecMicro[2]) / 1000)
            if tonumber(@allowCreate) ~= 1 then
              local hardExpiryMs = redis.call('zscore', @liveKey, @member)
              local payloadExists = redis.call('hexists', @knownKey, @member)
              if payloadExists ~= 1 or hardExpiryMs == false or tonumber(hardExpiryMs) <= nowMs then
                return 0
              end
            end

            local hardExpiryMs = nowMs + tonumber(@hardMs)
            local payload = cjson.encode({
              last_beat_ms = nowMs,
              role = @role,
              metadata = @metadata,
              endpoints = @endpoints,
              duty_ages = @dutyAges
            })

            redis.call('zadd', @liveKey, hardExpiryMs, @member)
            -- Generation mirrors live in a dedicated same-slot hash, structurally disjoint from member payloads.
            redis.call('hset', @genMirrorKey, @nodeId, tostring(@incarnation))
            redis.call('hset', @knownKey, @member, payload)

            return 1
            """
        ) { }
}

#pragma warning disable IDE1006 // camelCase mirrors the Lua @param token names
/// <summary>Parameters for <see cref="RedisMembershipHeartbeatScriptDefinition"/>.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct HeartbeatParams(
    RedisKey liveKey,
    RedisKey knownKey,
    RedisKey genMirrorKey,
    RedisKey genKey,
    string nodeId,
    string member,
    long incarnation,
    long hardMs,
    int allowCreate,
    string role,
    string metadata,
    string endpoints,
    string dutyAges
);
#pragma warning restore IDE1006
