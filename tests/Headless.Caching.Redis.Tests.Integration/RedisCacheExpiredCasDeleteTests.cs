// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Caching;
using StackExchange.Redis;

namespace Tests;

public sealed class RedisCacheExpiredCasDeleteTests(RedisCacheFixture fixture) : RedisCacheTestBase(fixture)
{
    [Fact]
    public async Task should_keep_a_concurrent_writers_value_when_an_expired_cas_write_deletes_the_entry()
    {
        // given - an entry the caller read, and a factory result for it that is already expired
        await FlushAsync();
        var clock = CreateFakeClock();
        using var writer = CreateCache(timeProvider: clock);
        var store = (IFactoryCacheStore)writer;
        var key = Faker.Random.AlphaNumeric(10);
        var now = clock.GetUtcNow().UtcDateTime;
        var original = new CacheStoreEntryWrite<string>
        {
            Value = "original",
            IsNull = false,
            LogicalExpiresAt = now.AddMinutes(5),
            PhysicalExpiresAt = now.AddMinutes(5),
            CreatedAt = now,
        };
        await store.SetEntryAsync(key, in original, AbortToken);
        var snapshot = await store.TryGetEntryAsync<string>(key, cancellationToken: AbortToken);

        // A second writer lands once the expiring caller starts its delete: after it read the key, or right before
        // the command that compares and deletes. Either way it writes after the caller's snapshot.
        var concurrent = original with { Value = "concurrent", CreatedAt = now.AddSeconds(1) };
        var interleaving = InterleavingDatabase.Create(Fixture.ConnectionMultiplexer.GetDatabase(), key, async () =>
            _ = await store.SetEntryAsync(key, in concurrent, AbortToken)
        );
        using var expiring = CreateCache(interleaving, clock);
        var expired = original with
        {
            LogicalExpiresAt = now.AddMinutes(-1),
            PhysicalExpiresAt = now.AddMinutes(-1),
            ExpectedConcurrencyStamp = snapshot.ConcurrencyStamp,
        };

        // when
        var deleted = await ((IFactoryCacheStore)expiring).SetEntryAsync(key, in expired, AbortToken);

        // then - the delete compared against the value it would remove, so the newer value survives
        deleted.Should().BeFalse();
        (await writer.GetAsync<string>(key, AbortToken)).Value.Should().Be("concurrent");
    }

    [Fact]
    public async Task should_enforce_cas_when_expected_concurrency_stamp_is_empty_legacy_raw_value()
    {
        // given - a 0-byte legacy unframed string in Redis whose concurrency stamp is "b64:"
        await FlushAsync();
        var clock = CreateFakeClock();
        using var cache = CreateCache(timeProvider: clock);
        var store = (IFactoryCacheStore)cache;
        var key = Faker.Random.AlphaNumeric(10);
        var db = Fixture.ConnectionMultiplexer.GetDatabase();
        await db.StringSetAsync(key, RedisValue.EmptyString);

        var snapshot = await store.TryGetEntryAsync<string>(key, cancellationToken: AbortToken);
        snapshot.Found.Should().BeTrue();
        snapshot.ConcurrencyStamp.Should().Be("b64:");

        // A concurrent writer replaces the 0-byte key before our CAS write and CAS delete run.
        await cache.UpsertAsync(key, "newer", TimeSpan.FromMinutes(5), AbortToken);

        var now = clock.GetUtcNow().UtcDateTime;
        var guardedUpdate = new CacheStoreEntryWrite<string>
        {
            Value = "stale-update",
            IsNull = false,
            LogicalExpiresAt = now.AddMinutes(5),
            PhysicalExpiresAt = now.AddMinutes(5),
            CreatedAt = now,
            ExpectedConcurrencyStamp = snapshot.ConcurrencyStamp,
        };
        var guardedDelete = guardedUpdate with
        {
            LogicalExpiresAt = now.AddMinutes(-1),
            PhysicalExpiresAt = now.AddMinutes(-1),
        };

        // when
        var updated = await store.SetEntryAsync(key, in guardedUpdate, AbortToken);
        var deleted = await store.SetEntryAsync(key, in guardedDelete, AbortToken);

        // then - neither the CAS write nor the CAS delete may overwrite or remove the newer entry
        updated.Should().BeFalse();
        deleted.Should().BeFalse();
        (await cache.GetAsync<string>(key, AbortToken)).Value.Should().Be("newer");
    }
}

/// <summary>Forwards every call to a real multiplexer, but hands out the given database.</summary>
public class InterleavingMultiplexer : DispatchProxy
{
    private IConnectionMultiplexer _inner = null!;
    private IDatabase _database = null!;

    internal static IConnectionMultiplexer Create(IConnectionMultiplexer inner, IDatabase database)
    {
        var proxy = Create<IConnectionMultiplexer, InterleavingMultiplexer>();
        var self = (InterleavingMultiplexer)(object)proxy;
        self._inner = inner;
        self._database = database;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (string.Equals(targetMethod!.Name, nameof(IConnectionMultiplexer.GetDatabase), StringComparison.Ordinal))
        {
            return _database;
        }

        try
        {
            return targetMethod.Invoke(_inner, args);
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            throw e.InnerException;
        }
    }
}

/// <summary>Forwards every call to a real database and lands another writer between two of its commands.</summary>
public class InterleavingDatabase : DispatchProxy
{
    private IDatabase _inner = null!;
    private RedisKey _key;
    private Func<Task>[] _concurrentWrites = null!;
    private int _started;

    /// <summary>
    /// Runs the write once, at the first command that reads or compare-deletes the key: right after a GET of it
    /// returns, or right before a script runs.
    /// </summary>
    internal static IDatabase Create(IDatabase inner, RedisKey key, Func<Task> concurrentWrite)
    {
        return _Create(inner, key, [concurrentWrite]);
    }

    /// <summary>Runs one write right before each script, in the given order.</summary>
    internal static IDatabase CreateBeforeScripts(IDatabase inner, params Func<Task>[] concurrentWrites)
    {
        return _Create(inner, key: default, concurrentWrites);
    }

    private static IDatabase _Create(IDatabase inner, RedisKey key, Func<Task>[] concurrentWrites)
    {
        var proxy = Create<IDatabase, InterleavingDatabase>();
        var self = (InterleavingDatabase)(object)proxy;
        self._inner = inner;
        self._key = key;
        self._concurrentWrites = concurrentWrites;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var name = targetMethod!.Name;

        if (
            string.Equals(name, nameof(IDatabase.StringGetAsync), StringComparison.Ordinal)
            && args is [RedisKey key, ..]
            && key == _key
        )
        {
            return _AfterAsync((Task<RedisValue>)_Forward(targetMethod, args)!);
        }

        if (string.Equals(name, nameof(IDatabase.ScriptEvaluateAsync), StringComparison.Ordinal))
        {
            return _BeforeAsync(() => (Task<RedisResult>)_Forward(targetMethod, args)!);
        }

        return _Forward(targetMethod, args);
    }

    private async Task<RedisValue> _AfterAsync(Task<RedisValue> read)
    {
        var value = await read.ConfigureAwait(false);
        await _RunNextWriteAsync().ConfigureAwait(false);
        return value;
    }

    private async Task<RedisResult> _BeforeAsync(Func<Task<RedisResult>> evaluate)
    {
        await _RunNextWriteAsync().ConfigureAwait(false);
        return await evaluate().ConfigureAwait(false);
    }

    private Task _RunNextWriteAsync()
    {
        var index = Interlocked.Increment(ref _started) - 1;
        return index < _concurrentWrites.Length ? _concurrentWrites[index]() : Task.CompletedTask;
    }

    private object? _Forward(MethodInfo method, object?[]? args)
    {
        try
        {
            return method.Invoke(_inner, args);
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            throw e.InnerException;
        }
    }
}
