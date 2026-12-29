// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.InteropServices;
using Headless.Redis;
using StackExchange.Redis;

namespace Headless.Coordination.Redis.Scripts;

/// <summary>Marks a coordination member as left using Redis server time.</summary>
internal sealed class RedisMembershipLeaveScriptDefinition : RedisScriptDefinition
{
    public static RedisMembershipLeaveScriptDefinition Instance { get; } = new();

    private RedisMembershipLeaveScriptDefinition()
        : base(
            """
            local existing = redis.call('hget', @knownKey, @member)
            if existing == false then
              -- IMembershipStore contract: leave is a no-op for an absent, pruned, or superseded-and-swept
              -- identity — recreating a member payload here would retain a phantom entry for the whole
              -- RedisKnownNodeRetention window and pin the node's generation mirror against cleanup (the
              -- relational providers are UPDATE-only and correctly touch zero rows). zrem stays: it is
              -- idempotent and covers a live entry whose payload was already swept.
              redis.call('zrem', @liveKey, @member)
              return 0
            end

            local current = redis.call('hget', @genMirrorKey, @nodeId)
            if current == false then
              current = redis.call('get', @genKey)
            end
            if current == false or tonumber(current) ~= tonumber(@incarnation) then
              -- Superseded incarnation: leave must be a no-op so retained rows are not mutated or extended.
              redis.call('zrem', @liveKey, @member)
              return 0
            end

            local nowSecMicro = redis.call('TIME')
            local nowMs = (tonumber(nowSecMicro[1]) * 1000) + math.floor(tonumber(nowSecMicro[2]) / 1000)
            local payload = cjson.decode(existing)
            local existingLastBeatMs = tonumber(payload['last_beat_ms'])
            if payload['left'] == true or (nowMs - existingLastBeatMs) >= tonumber(@hardMs) then
              -- Already left or already dead by age: leave must be a no-op so last_beat_ms and retention stay intact.
              redis.call('zrem', @liveKey, @member)
              return 0
            end

            local lastBeatMs = nowMs - tonumber(@hardMs)
            local role = payload['role'] or @role
            local metadata = payload['metadata'] or @metadata
            local endpoints = payload['endpoints'] or @endpoints

            -- The re-encoded payload drops duty_ages: a left node is never a duty candidate, so its ages mean nothing.
            -- Persisting left = true ensures a backward Redis clock step cannot resurrect a gracefully left node.
            redis.call('hset', @knownKey, @member, cjson.encode({
              last_beat_ms = lastBeatMs,
              left = true,
              role = role,
              metadata = metadata,
              endpoints = endpoints
            }))
            redis.call('zrem', @liveKey, @member)
            return 1
            """
        ) { }
}

#pragma warning disable IDE1006 // camelCase mirrors the Lua @param token names
/// <summary>Parameters for <see cref="RedisMembershipLeaveScriptDefinition"/>.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct LeaveParams(
    RedisKey knownKey,
    RedisKey liveKey,
    RedisKey genMirrorKey,
    RedisKey genKey,
    string nodeId,
    string member,
    long incarnation,
    long hardMs,
    string role,
    string metadata,
    string endpoints
);
#pragma warning restore IDE1006
