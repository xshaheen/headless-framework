// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Redis;

namespace Headless.Caching.Scripts;

/// <summary>
/// Sets a value only if it's higher than the current value. Creates the key if it doesn't exist. Returns the
/// difference <c>(new - old)</c> when an existing value was raised, the newly stored value when the key was
/// absent, or <c>0</c> when the store was left unchanged — matching the <c>ICache.SetIfHigherAsync</c> contract.
/// </summary>
/// <remarks>
/// One script serves both the long and double overloads through Lua numbers (IEEE-754 doubles), so the comparison
/// and returned difference are exact only for magnitudes up to 2^53; long values beyond that lose precision. A
/// bignum shim is disproportionate for Lua 5.1 — callers needing exact 64-bit semantics past 2^53 should not rely
/// on SetIfHigher.
/// </remarks>
internal sealed class SetIfHigherScriptDefinition : RedisScriptDefinition
{
    public static SetIfHigherScriptDefinition Instance { get; } = new();

    private SetIfHigherScriptDefinition()
        : base(
            // One script serves both the long and double overloads, so the difference is returned as a string:
            // integer-valued differences below 2^53 use %d (avoids %.14g scientific notation that long.Parse would
            // reject for large values while avoiding 64-bit integer truncation in C %d for huge doubles), and all
            // other differences use tostring so the double overload keeps its magnitude and precision.
            // A Lua-number reply is never returned directly because Redis would truncate it to an integer.
            NativeGenerationScript.Mutating
                + """
                local generation = prepareNativeMutation(@key, @generationKey, @flushGeneration)
                local current = redis.call('get', @key)
                local c = nil
                if current ~= false then
                  c = tonumber(current)
                  if not c then
                    return redis.error_reply('ERR value is not a number')
                  end
                end
                local v = tonumber(@value)
                if c then
                  if v > c then
                    redis.call('set', @key, @value)
                    if (@expires ~= nil and @expires ~= '') then
                      redis.call('pexpire', @key, math.ceil(@expires))
                    end
                    recordNativeGeneration(@key, @generationKey, generation)
                    local d = v - c
                    if d == math.huge then
                      return 'Infinity'
                    end
                    if d == math.floor(d) and math.abs(d) < 9007199254740992 then
                      return string.format('%d', d)
                    end
                    return tostring(d)
                  end
                  return 0
                else
                  redis.call('set', @key, @value)
                  if (@expires ~= nil and @expires ~= '') then
                    redis.call('pexpire', @key, math.ceil(@expires))
                  end
                  recordNativeGeneration(@key, @generationKey, generation)
                  return redis.call('get', @key)
                end
                """
        ) { }
}
