// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.DistributedLocks.PostgreSql;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace Tests;

[Collection<PostgreSqlDistributedLockFixture>]
public sealed class PostgresReleaseSignalReconnectTests(PostgreSqlDistributedLockFixture fixture) : TestBase
{
    private const string _Channel = "headless_distributed_locks_release";

    // Names this test's own sessions. Other tests return connections to the shared pool with LISTEN as their last query,
    // and terminating those would hand a dead connection to whichever test draws it next.
    private readonly string _applicationName = $"reconnect-{Guid.NewGuid():N}";

    [Fact]
    public async Task should_reestablish_listen_and_wake_a_waiter_after_the_listener_backend_is_terminated()
    {
        // A large polling fallback removes polling as a competing wake path within the test budget, so a
        // contender that wakes after the listener backend is killed proves the LISTEN connection was
        // re-established (the NOTIFY is the only realistic wake source in this window).
        var keyPrefix = $"reconnect:{Faker.Random.AlphaNumeric(6)}:";
        await using var provider = _CreateProvider(keyPrefix, pollingFallback: TimeSpan.FromSeconds(30));
        var locks = provider.GetRequiredService<IDistributedLock>();
        var resource = Faker.Random.AlphaNumeric(12);

        // Wait until the signal's listener backend is up so we have a baseline to detect the reconnect.
        await _WaitForListenerCountAtLeastAsync(1);
        var listenerPidBeforeKill = await _GetFirstListenerPidAsync();

        // Terminate the listener backend; the signal's background loop should reconnect with backoff.
        await _TerminateListenerBackendsAsync();

        // Confirm a NEW listener backend is established (different pid than the killed one).
        await _WaitForReconnectAsync(listenerPidBeforeKill);

        var first = await locks.AcquireAsync(
            resource,
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromSeconds(60) },
            AbortToken
        );

        var contender = Task.Run(
            async () =>
                await locks.AcquireAsync(
                    resource,
                    new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromSeconds(60) },
                    AbortToken
                ),
            AbortToken
        );

        await _AssertLockHeldAsync(keyPrefix + resource);
        contender.IsCompleted.Should().BeFalse();

        await first.ReleaseAsync();

        // The reconnected listener must deliver the release NOTIFY and wake the contender well within the
        // budget — far faster than the 30s polling fallback, proving the push path is live again.
        var second = await contender.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        await using var _ = second;
        second.Should().NotBeNull();
        second.Resource.Should().Be(resource);
    }

    [Fact]
    public async Task should_reconnect_the_listener_when_the_app_clock_is_faked_and_never_advanced()
    {
        // given — the host's app clock is a FakeTimeProvider nothing advances; the reconnect back-off must not wait on it
        var keyPrefix = $"reconnect-fake:{Faker.Random.AlphaNumeric(6)}:";
        await using var provider = _CreateProvider(
            keyPrefix,
            pollingFallback: TimeSpan.FromSeconds(30),
            appClock: new FakeTimeProvider()
        );
        _ = provider.GetRequiredService<IDistributedLock>();
        await _WaitForListenerCountAtLeastAsync(1);
        var listenerPidBeforeKill = await _GetFirstListenerPidAsync();

        // when
        await _TerminateListenerBackendsAsync();

        // then — a fresh listener backend appears within the real-time budget
        await _WaitForReconnectAsync(listenerPidBeforeKill);
    }

    [Fact]
    public async Task should_allow_disposing_release_signal_more_than_once()
    {
        // given
        var keyPrefix = $"dispose-twice:{Faker.Random.AlphaNumeric(6)}:";
        await using var provider = _CreateProvider(keyPrefix, pollingFallback: TimeSpan.FromSeconds(5));
        var signal = (IAsyncDisposable)provider.GetRequiredService<IReleaseSignal>();

        // when
        await signal.DisposeAsync();
        var secondDispose = async () => await signal.DisposeAsync();

        // then
        await secondDispose.Should().NotThrowAsync();
    }

    // The release-signal listener backend should appear.
    private Task _WaitForListenerCountAtLeastAsync(int minimum) =>
        Eventually.UntilAsync(
            _ => _CountListenerBackendsAsync(),
            listeners => listeners >= minimum,
            TimeSpan.FromSeconds(15),
            TimeSpan.FromMilliseconds(50)
        );

    private async Task _WaitForReconnectAsync(int? oldPid)
    {
        using var timeout = TimeProvider.System.CreateCancellationTokenSource(TimeSpan.FromSeconds(30));

        while (true)
        {
            var current = await _GetFirstListenerPidAsync();

            if (current is not null && current != oldPid)
            {
                return;
            }

            timeout.Token.IsCancellationRequested.Should().BeFalse("the listener should reconnect on a fresh backend");

            // The listener reconnects after a ReconnectBackoff that runs on the real clock by design (it never reads
            // the app clock, which the fake-clock test above proves), so a fresh backend appears only after that
            // back-off elapses; the pause spaces the catalog reads across it.
            // real-wait: the listener's reconnect back-off elapses on the real clock
            await Task.Delay(TimeSpan.FromMilliseconds(100), AbortToken);
        }
    }

    private async Task<int> _CountListenerBackendsAsync()
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
            FROM pg_catalog.pg_stat_activity
            WHERE application_name = @applicationName
              AND query = @query
              AND datname = current_database()
              AND pid <> pg_backend_pid()
            """;
        command.Parameters.AddWithValue("applicationName", _applicationName);
        command.Parameters.AddWithValue("query", $"LISTEN {_Channel}");

        return (int)(long)(await command.ExecuteScalarAsync(AbortToken) ?? 0L);
    }

    private async Task<int?> _GetFirstListenerPidAsync()
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT pid
            FROM pg_catalog.pg_stat_activity
            WHERE application_name = @applicationName
              AND query = @query
              AND datname = current_database()
              AND pid <> pg_backend_pid()
            ORDER BY pid
            LIMIT 1
            """;
        command.Parameters.AddWithValue("applicationName", _applicationName);
        command.Parameters.AddWithValue("query", $"LISTEN {_Channel}");

        return (int?)await command.ExecuteScalarAsync(AbortToken);
    }

    private async Task _TerminateListenerBackendsAsync()
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT pg_terminate_backend(pid)
            FROM pg_catalog.pg_stat_activity
            WHERE application_name = @applicationName
              AND query = @query
              AND datname = current_database()
              AND pid <> pg_backend_pid()
            """;
        command.Parameters.AddWithValue("applicationName", _applicationName);
        command.Parameters.AddWithValue("query", $"LISTEN {_Channel}");
        await command.ExecuteNonQueryAsync(AbortToken);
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

    private ServiceProvider _CreateProvider(string keyPrefix, TimeSpan pollingFallback, TimeProvider? appClock = null)
    {
        var services = new ServiceCollection();

        services.AddLogging();

        if (appClock is not null)
        {
            // Registered first so the provider's TryAdd of the system clock leaves it in place.
            services.AddSingleton(appClock);
        }

        services.AddHeadlessDistributedLocks(setup =>
            setup
                .ConfigureOptions(options => options.KeyPrefix = keyPrefix)
                .UsePostgreSql(options =>
                {
                    options.ConnectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
                    {
                        ApplicationName = _applicationName,
                    }.ConnectionString;
                    options.EnablePushWakeup = true;
                    options.PollingFallback = pollingFallback;
                })
        );

        return services.BuildServiceProvider();
    }
}
