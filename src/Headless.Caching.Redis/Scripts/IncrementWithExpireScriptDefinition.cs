// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Redis;

namespace Headless.Caching.Scripts;

/// <summary>Atomically increments a value and sets expiration in a single operation.</summary>
internal sealed class IncrementWithExpireScriptDefinition : RedisScriptDefinition
{
    public static IncrementWithExpireScriptDefinition Instance { get; } = new();

    private IncrementWithExpireScriptDefinition()
        : base(
            // Use incrbyfloat unconditionally for double overloads so whole-valued doubles (1.0, 1e20)
            // never fail against existing fractional counters or overflow int64 parsing in incrby.
            // Long overloads try exact 64-bit incrby first and fall back to incrbyfloat only when the
            // stored value is an unframed fractional/scientific number (not a framed 0xFF cache entry
            // and not an int64 overflow).
            NativeGenerationScript.Mutating
                + """
                local generation = prepareNativeMutation(@key, @generationKey, @flushGeneration)
                if @isFloat == '1' then
                  redis.call('incrbyfloat', @key, @value)
                else
                  local res = redis.pcall('incrby', @key, @value)
                  if type(res) == 'table' and res.err then
                    local current = redis.pcall('get', @key)
                    if type(current) == 'string' and string.byte(current, 1) ~= 255 and string.find(current, '[.eE]') ~= nil and tonumber(current) ~= nil then
                      redis.call('incrbyfloat', @key, @value)
                    else
                      return res
                    end
                  end
                end
                if (@expires ~= nil and @expires ~= '') then
                  redis.call('pexpire', @key, math.ceil(@expires))
                end
                recordNativeGeneration(@key, @generationKey, generation)
                return redis.call('get', @key)
                """
        ) { }
}
