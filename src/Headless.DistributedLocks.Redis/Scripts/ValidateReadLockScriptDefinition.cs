// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Redis;

namespace Headless.DistributedLocks.Redis.Scripts;

/// <summary>
/// Read-only check of whether a reader lease is still live (its per-entry expiry has not passed).
/// Does NOT prune expired entries — validation must not mutate state on a hot monitoring path.
/// </summary>
internal sealed class ValidateReadLockScriptDefinition : RedisScriptDefinition
{
    public static ValidateReadLockScriptDefinition Instance { get; } = new();

    private ValidateReadLockScriptDefinition()
        : base(
            """
            local existing = redis.call('hget', @readerKey, @leaseId)
            if existing == false then
              return 0
            end

            local expiry = tonumber(existing)
            if expiry == 0 then
              return 1
            end

            local nowSecMicro = redis.call('TIME')
            local nowMs = (tonumber(nowSecMicro[1]) * 1000) + math.floor(tonumber(nowSecMicro[2]) / 1000)

            if expiry ~= nil and expiry > nowMs then
              return 1
            end

            return 0
            """
        ) { }
}
