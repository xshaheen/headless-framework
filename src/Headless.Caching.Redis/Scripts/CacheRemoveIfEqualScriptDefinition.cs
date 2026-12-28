// Copyright (c) Mahmoud Shaheen. All rights reserved.

// This CAS script is intentionally forked from Headless.Redis RemoveIfEqualScriptDefinition.
// Do NOT merge it back into the shared definition: DistributedLocks.Redis depends on the unmodified
// shared script (whole-value comparison), whereas this slices the framed cache-entry value segment
// (skipping the envelope header) before comparing against the expected value. See project memory note
// "Shared Redis CAS scripts".

using Headless.Redis;

namespace Headless.Caching.Scripts;

/// <summary>Atomically removes a cache key only if its framed or raw value matches the expected value.</summary>
internal sealed class CacheRemoveIfEqualScriptDefinition : RedisScriptDefinition
{
    public static CacheRemoveIfEqualScriptDefinition Instance { get; } = new();

    private CacheRemoveIfEqualScriptDefinition()
        : base(
            """
            -- pcall treats a concurrent replacement of a different Redis type (e.g. a sorted set) as a mismatch.
            local currentVal = redis.pcall('get', @key)
            if type(currentVal) ~= 'string' then
              return 0
            end

            local expectedIsNull = tonumber(@expectedIsNull)
            local headerLen = tonumber(@headerLen)
            local isFramed =
              string.len(currentVal) >= headerLen
              and string.byte(currentVal, 1) == 255
              and string.byte(currentVal, 2) == 4
            local valueStart = headerLen

            if isFramed then
              local flags = string.byte(currentVal, 3)
              local len = string.len(currentVal)

              -- Skip the optional v4 sections in frame layout order (sliding 0x08, eager-refresh 0x10,
              -- last-modified 0x40 fixed 8B each, then etag 0x20 and tags 0x80 as u16le-length-prefixed
              -- UTF-8) to find where the value segment starts. If any section is truncated, fall back to
              -- unframed comparison to match RedisCacheEntryFrame.Decode.
              if math.floor(flags / 8) % 2 == 1 then valueStart = valueStart + 8 end
              if math.floor(flags / 16) % 2 == 1 then valueStart = valueStart + 8 end
              if math.floor(flags / 64) % 2 == 1 then valueStart = valueStart + 8 end

              if math.floor(flags / 32) % 2 == 1 then
                if len < valueStart + 2 then
                  isFramed = false
                else
                  valueStart = valueStart + 2
                    + string.byte(currentVal, valueStart + 1)
                    + string.byte(currentVal, valueStart + 2) * 256
                end
              end

              if isFramed and math.floor(flags / 128) % 2 == 1 then
                if len < valueStart + 2 then
                  isFramed = false
                else
                  local tagCount = string.byte(currentVal, valueStart + 1)
                    + string.byte(currentVal, valueStart + 2) * 256
                  valueStart = valueStart + 2
                  for _ = 1, tagCount do
                    if len < valueStart + 2 then
                      isFramed = false
                      break
                    end
                    valueStart = valueStart + 2
                      + string.byte(currentVal, valueStart + 1)
                      + string.byte(currentVal, valueStart + 2) * 256
                  end
                end
              end

              if isFramed and len < valueStart then
                isFramed = false
              end
            end

            if isFramed then
              local flags = string.byte(currentVal, 3)
              local currentIsNull = flags % 2 == 1

              if expectedIsNull == 1 then
                if currentIsNull then
                  redis.call('del', @key, @generationKey)
                  return 1
                end

                return 0
              end

              if currentIsNull then
                return 0
              end

              if string.sub(currentVal, valueStart + 1) == @expected then
                redis.call('del', @key, @generationKey)
                return 1
              end

              return 0
            end

            if expectedIsNull == 1 then
              if currentVal == @nullValue then
                redis.call('del', @key, @generationKey)
                return 1
              end

              return 0
            end

            if currentVal == @expected then
              redis.call('del', @key, @generationKey)
              return 1
            end

            return 0
            """
        ) { }
}
