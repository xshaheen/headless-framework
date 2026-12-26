// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Caching.Scripts;

internal static class NativeGenerationScript
{
    // At the current marker timestamp, retain only the highest flush sequence from each Hybrid instance.
    // A timestamp advance discards earlier sequences because those events can no longer advance the generation.
    public const string Flush = """
        local timestamp = tonumber(ARGV[1])
        local previousTimestamp = tonumber(redis.call('get', KEYS[1]))
        local previousGeneration = tonumber(redis.call('get', KEYS[2]))
        local newerTimestamp = not previousTimestamp or timestamp > previousTimestamp
        if newerTimestamp then
          redis.call('set', KEYS[1], ARGV[1])
          redis.call('del', KEYS[3])
        end

        local newSequence = false
        local origin = ARGV[3]
        if origin ~= '' and (newerTimestamp or timestamp == previousTimestamp) then
          local sequence = tonumber(ARGV[4])
          local previousSequence = tonumber(redis.call('hget', KEYS[3], origin))
          if not previousSequence or sequence > previousSequence then
            redis.call('hset', KEYS[3], origin, ARGV[4])
            newSequence = true
          end
        end

        if newerTimestamp or ARGV[2] == '1' or newSequence then
          local generation = math.max(timestamp, (previousGeneration or previousTimestamp or timestamp - 1) + 1)
          local stamp = string.format('%.0f', generation)
          redis.call('set', KEYS[2], stamp)
          return stamp
        end

        return redis.call('get', KEYS[2]) or redis.call('get', KEYS[1])
        """;

    // Whether the key holds a set or counter, whose only birth stamp is its generation. A framed value starts with the
    // frame's magic byte and carries its own birth time.
    public const string HoldsNativeValue = """
        local function holdsNativeValue(key)
          local kind = redis.call('type', key).ok
          return kind == 'zset' or (kind == 'string' and redis.call('getrange', key, 0, 0) ~= string.char(255))
        end

        """;

    public const string Mutating =
        HoldsNativeValue
        + """
            local function prepareNativeMutation(key, generationKey, generationArg)
              if key == generationKey then
                return nil
              end

              local generation = tonumber(generationArg)
              local existing = tonumber(redis.call('get', generationKey))
              if not generation then
                return existing
              end

              if existing and existing >= generation then
                return existing
              end

              if holdsNativeValue(key) then
                redis.call('del', key, generationKey)
              end

              return generation
            end

            local function recordNativeGeneration(key, generationKey, generation)
              if not generation then
                return
              end

              local ttl = redis.call('pttl', key)
              local stamp = string.format('%.0f', generation)
              if ttl == -2 then
                redis.call('del', generationKey)
              elseif ttl == -1 then
                redis.call('set', generationKey, stamp)
              else
                redis.call('set', generationKey, stamp, 'PX', math.max(1, ttl))
              end
            end

            """;

    // KEYS lists data keys first, followed by their same-slot metadata keys. Count only data keys.
    public const string Delete = """
        local count = #KEYS / 2
        local removed = 0
        for i = 1, count do
          removed = removed + redis.call('del', KEYS[i])
          redis.call('del', KEYS[count + i])
        end
        return removed
        """;

    // Deletes a set that every set read already reports as absent: one written before the newest clear or flush, or one
    // whose members have all expired. Answers 1 when a string can take the key, and 0 while it holds a live set or a
    // type the cache never writes. The type is read here, because another writer can have replaced the set the caller
    // saw.
    public const string DeleteDeadSet = """
        local kind = redis.call('type', KEYS[1]).ok
        if kind ~= 'zset' then
          return (kind == 'string' or kind == 'none') and 1 or 0
        end

        local generation = tonumber(ARGV[1])
        local storedGeneration = tonumber(redis.call('get', KEYS[2]))
        if not generation or (storedGeneration and storedGeneration >= generation) then
          -- Same clock and the same millisecond derivation as the set-add script, which prunes scores <= now.
          local serverTime = redis.call('TIME')
          local nowMs = (tonumber(serverTime[1]) * 1000) + math.floor(tonumber(serverTime[2]) / 1000)
          if redis.call('zcount', KEYS[1], string.format('(%d', nowMs), '+inf') > 0 then
            return 0
          end
        end

        redis.call('del', KEYS[1], KEYS[2])
        return 1
        """;

    // Deletes an ordinary value only while the key still holds the exact bytes the caller judged dead, so a live value
    // stored in between stays. Never for a counter: its bytes carry no birth time, so a new one can hold the same.
    // pcall: a set stored in between answers with an error, which never equals those bytes.
    public const string DeleteIfUnchanged = """
        if redis.pcall('get', KEYS[1]) == ARGV[1] then
          redis.call('del', KEYS[1], KEYS[2])
        end
        """;

    // Use MSET or MSETEX where available. Keep the write and metadata cleanup in one same-slot command
    // so a concurrent native write cannot lose its generation. Chunk Lua arrays below unpack's limit.
    public const string SetFrames = """
        local count = #KEYS / 2
        local ttl = ARGV[1]
        local supportsMsetex = ARGV[2] == '1'
        for first = 1, count, 250 do
          local last = math.min(first + 249, count)
          if ttl == '' or supportsMsetex then
            local args = {}
            if ttl ~= '' then
              args[1] = last - first + 1
            end
            for i = first, last do
              args[#args + 1] = KEYS[i]
              args[#args + 1] = ARGV[i + 2]
            end
            if ttl == '' then
              redis.call('mset', unpack(args))
            else
              args[#args + 1] = 'PX'
              args[#args + 1] = ttl
              redis.call('msetex', unpack(args))
            end
          else
            for i = first, last do
              redis.call('set', KEYS[i], ARGV[i + 2], 'PX', ttl)
            end
          end

          local metadata = {}
          for i = first, last do
            metadata[#metadata + 1] = KEYS[count + i]
          end
          redis.call('del', unpack(metadata))
        end
        return count
        """;

    // Insert framed entries with SET NX and delete native generation metadata for every key that was inserted.
    // Returns the 1-based indices of keys that physically existed so the caller can inspect only those keys for
    // logical expiry or invalidation.
    public const string InsertFrames = """
        local count = #KEYS / 2
        local ttl = ARGV[1]
        local rejected = {}
        local metadata = {}
        for i = 1, count do
          local ok
          if ttl == '' then
            ok = redis.call('set', KEYS[i], ARGV[i + 1], 'NX')
          else
            ok = redis.call('set', KEYS[i], ARGV[i + 1], 'PX', ttl, 'NX')
          end
          if ok then
            metadata[#metadata + 1] = KEYS[count + i]
            if #metadata == 250 then
              redis.call('del', unpack(metadata))
              metadata = {}
            end
          else
            rejected[#rejected + 1] = i
          end
        end
        if #metadata > 0 then
          redis.call('del', unpack(metadata))
        end
        return rejected
        """;
}
