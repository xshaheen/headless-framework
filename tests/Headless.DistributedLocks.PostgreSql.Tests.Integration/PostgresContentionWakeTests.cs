// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.DistributedLocks.PostgreSql;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Tests;

[Collection<PostgreSqlDistributedLockFixture>]
public sealed class PostgresContentionWakeTests(PostgreSqlDistributedLockFixture fixture) : TestBase
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_wake_waiting_acquirer_when_holder_releases(bool enablePushWakeup)
    {
        // Nothing advances this clock, so neither the waiter's polling fallback nor its acquire timeout can end its wait:
        // only a release signal can.
        var clock = new TimerSignalingFakeTimeProvider();
        var keyPrefix = $"contention:{Faker.Random.AlphaNumeric(6)}:";
        await using var provider = _CreateProvider(enablePushWakeup, keyPrefix, clock);
        var locks = provider.GetRequiredService<IDistributedLock>();
        var resource = Faker.Random.AlphaNumeric(12);

        var first = await locks.AcquireAsync(
            resource,
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromSeconds(30) },
            AbortToken
        );

        // Second acquirer must block while the first holds the lock.
        var contender = Task.Run(
            async () =>
                await locks.AcquireAsync(
                    resource,
                    new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromSeconds(30) },
                    AbortToken
                ),
            AbortToken
        );

        // Prove the lock is genuinely held before the negative assertion: the provider acquires via
        // non-blocking pg_try_advisory_lock + application polling, so the contender never produces an
        // ungranted pg_locks row. The holder's acquire has already returned, so Postgres reports its
        // granted advisory lock for this resource — that lock is exactly what forces every contender
        // pg_try_advisory_lock to fail — and the contender cannot have acquired.
        await _AssertLockHeldAsync(keyPrefix + resource);

        // The contender registers for the release signal just before it arms the polling fallback (100 ms, jittered), so
        // that timer proves a release from here on cannot be missed. The holder's connection arms its 30 s keepalive on
        // its own schedule, so the timers are told apart by due time, never counted.
        await clock.WaitForTimerAsync(dueTime => dueTime < TimeSpan.FromSeconds(1), AbortToken);
        contender.IsCompleted.Should().BeFalse();

        await first.ReleaseAsync();

        var second = await contender.Bounded();

        await using var _ = second;
        second.Should().NotBeNull();
        second.Resource.Should().Be(resource);
    }

    private async Task _AssertLockHeldAsync(string keyMaterial)
    {
        var key = PostgreSqlAdvisoryLockKey.FromString(keyMaterial, allowHashing: true);
        var (key1, key2) = key.Keys;

        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
            FROM pg_catalog.pg_locks l
            JOIN pg_catalog.pg_database d ON d.oid = l.database
            WHERE l.locktype = 'advisory'
              AND l.granted
              AND d.datname = pg_catalog.current_database()
              AND l.classid = @classId
              AND l.objid = @objId
              AND l.objsubid = @objSubId
            """;
        command.Parameters.AddWithValue("classId", key1);
        command.Parameters.AddWithValue("objId", key2);
        command.Parameters.AddWithValue("objSubId", (short)(key.HasSingleKey ? 1 : 2));

        var held = (long)(await command.ExecuteScalarAsync(AbortToken) ?? 0L);

        held.Should().BePositive("the holder's advisory lock should be granted");
    }

    private ServiceProvider _CreateProvider(bool enablePushWakeup, string keyPrefix, TimeProvider clock)
    {
        var services = new ServiceCollection();

        services.AddLogging();
        // Registered first so the provider's TryAdd of the system clock leaves it in place.
        services.AddSingleton(clock);
        services.AddHeadlessDistributedLocks(setup =>
            setup
                .ConfigureOptions(options => options.KeyPrefix = keyPrefix)
                .UsePostgreSql(options =>
                {
                    options.ConnectionString = fixture.ConnectionString;
                    options.EnablePushWakeup = enablePushWakeup;
                })
        );

        return services.BuildServiceProvider();
    }
}
