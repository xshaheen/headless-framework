// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Redis;

namespace Headless.DistributedLocks.Redis.Scripts;

/// <summary>Atomically releases a writer lock or the caller's writer-waiting marker.</summary>
internal sealed class ReleaseWriteLockScriptDefinition : RedisScriptDefinition
{
    public static ReleaseWriteLockScriptDefinition Instance { get; } = new();

    private ReleaseWriteLockScriptDefinition()
        : base(
            """
            local current = redis.call('get', @writerKey)
            if current == false then
              return 0
            end
            if current == @leaseId or current == @waitingId then
              return redis.call('del', @writerKey)
            end

            local suffix = ':_WRITERWAITING'
            local suffixLen = string.len(suffix)
            if string.len(current) > suffixLen and string.sub(current, -suffixLen) == suffix then
              local existingPrefix = string.sub(current, 1, -suffixLen - 1)
              local remaining = {}
              local removed = false
              for id in string.gmatch(existingPrefix, '[^:]+') do
                if id == @leaseId then
                  removed = true
                else
                  remaining[#remaining + 1] = id
                end
              end
              if removed then
                if #remaining == 0 then
                  return redis.call('del', @writerKey)
                end
                local updated = table.concat(remaining, ':') .. suffix
                redis.call('set', @writerKey, updated, 'KEEPTTL')
                return 1
              end
            end

            return 0
            """
        ) { }
}
