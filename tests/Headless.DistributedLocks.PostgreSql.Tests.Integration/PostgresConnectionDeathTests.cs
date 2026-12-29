// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.DistributedLocks.PostgreSql;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Tests;

[Collection<PostgreSqlDistributedLockFixture>]
public sealed class PostgresConnectionDeathTests(PostgreSqlDistributedLockFixture fixture) : TestBase
{
    [Fact]
    public async Task should_cancel_handle_lost_token_when_backend_connection_dies()
    {
        await using var provider = _CreateProvider();
        var locks = provider.GetRequiredService<IDistributedLock>();
        var resource = Faker.Random.AlphaNumeric(12);

        // ReleaseOnDispose is false: terminating the backend frees the advisory lock server-side, so
        // disposing the handle must not attempt an explicit release against the now-dead connection.
        await using var handle = await locks.AcquireAsync(
            resource,
            new DistributedLockAcquireOptions { ReleaseOnDispose = false, Monitoring = LockMonitoringMode.Monitor },
            AbortToken
        );

        handle.LostToken.IsCancellationRequested.Should().BeFalse();

        // Find and terminate the backend that holds the advisory lock from a separate connection.
        await _TerminateLockHoldingBackendAsync(resource);

        // The StateChange wiring should observe the connection leaving the Open state and cancel the
        // handle-lost token so callers stop trusting the lock. Link the death-detection wait to both
        // AbortToken and the handle-lost token: a test abort cancels the wait (surfaced as a thrown
        // cancellation rather than a wall-clock poll slipping past to assert on stale state), the
        // handle-lost cancellation ends the wait immediately, and a genuine 10s timeout falls through
        // to the assertion so it fails loudly.
        using var detection = CancellationTokenSource.CreateLinkedTokenSource(AbortToken, handle.LostToken);
        detection.CancelAfter(TimeSpan.FromSeconds(10));

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, detection.Token);
        }
        catch (OperationCanceledException) when (AbortToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            // Either the handle-lost token fired (success) or the 10s timeout elapsed (failure);
            // both fall through to the assertion below, which decides the outcome.
        }

        handle.LostToken.IsCancellationRequested.Should().BeTrue();

        // Renewal must report the observed loss rather than claim a lock the database already dropped.
        (await handle.RenewAsync(cancellationToken: AbortToken)).Should().BeFalse();
        (await locks.RenewAsync(resource, handle.LeaseId, cancellationToken: AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_exclude_lost_lock_from_local_inspection_methods_after_backend_dies()
    {
        // given
        await using var provider = _CreateProvider();
        var locks = provider.GetRequiredService<IDistributedLock>();
        var resource = Faker.Random.AlphaNumeric(12);

        await using var handle = await locks.AcquireAsync(
            resource,
            new DistributedLockAcquireOptions { ReleaseOnDispose = false, Monitoring = LockMonitoringMode.Monitor },
            AbortToken
        );
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = handle.LostToken.Register(() => lost.TrySetResult());

        // when
        await _TerminateLockHoldingBackendAsync(resource);
        await lost.Task.Bounded();

        // then — local inspection methods ignore the dead entry once loss has been observed
        (await locks.GetLeaseIdAsync(resource, AbortToken)).Should().BeNull();
        (await locks.GetLockInfoAsync(resource, AbortToken)).Should().BeNull();
        (await locks.ListActiveLocksAsync(AbortToken)).Should().NotContain(x => x.Resource == resource);
        (await locks.GetActiveLocksCountAsync(AbortToken)).Should().Be(0);
    }

    [Fact]
    public async Task should_dispose_the_provider_without_error_when_a_monitored_lock_was_reported_lost()
    {
        // given (a monitored lock whose backend died: PostgreSQL reports a lock lost only once its connection closed,
        // so the provider still tracks a lock whose session is gone)
        // The using covers a failure before the explicit teardown below; a second dispose is a no-op.
        await using var provider = _CreateProvider();
        var locks = provider.GetRequiredService<IDistributedLock>();
        var resource = Faker.Random.AlphaNumeric(12);
        var handle = await locks.AcquireAsync(
            resource,
            new DistributedLockAcquireOptions { Monitoring = LockMonitoringMode.Monitor },
            AbortToken
        );
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lostRegistration = handle.LostToken.Register(() => lost.TrySetResult());

        await _TerminateLockHoldingBackendAsync(resource);
        await lost.Task.Bounded();

        // when (the provider is torn down with the lost lock's handle still outstanding)
        var teardown = async () => await provider.DisposeAsync().AsTask().Bounded();

        // then (teardown neither throws nor stalls: the handle releases on dispose by default, so it attempts an
        // unlock on the dead connection. The resource needs no assertion of its own, because ending the backend
        // already freed the advisory lock before teardown ran)
        await teardown.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_leave_the_session_idle_between_probes_when_a_lock_is_monitored()
    {
        // given
        await using var provider = _CreateProvider();
        var locks = provider.GetRequiredService<IDistributedLock>();
        var resource = Faker.Random.AlphaNumeric(12);
        await using var handle = await locks.AcquireAsync(
            resource,
            new DistributedLockAcquireOptions { Monitoring = LockMonitoringMode.Monitor },
            AbortToken
        );

        // then (the monitor probed the session and left it idle. A monitor that parks the session in a long statement
        // has to cancel it on every release; a cancel that reaches the server too early is lost, which breaks the
        // connection and leaves the session running with the lock still held)
        await Eventually.UntilAsync(
            _ => _GetHoldingSessionAsync(resource),
            session => session is { State: "idle" } && session.Query.StartsWith("SELECT 0", StringComparison.Ordinal),
            TimeSpan.FromSeconds(15),
            TimeSpan.FromMilliseconds(100),
            cancellationToken: AbortToken
        );
        handle.LostToken.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task should_cancel_lost_token_when_storage_disposes_with_still_held_monitored_lock()
    {
        // given — a monitored lock still held by active work when the provider tears down
        await using var provider = _CreateProvider();
        var locks = provider.GetRequiredService<IDistributedLock>();
        var resource = Faker.Random.AlphaNumeric(12);
        var handle = await locks.AcquireAsync(
            resource,
            new DistributedLockAcquireOptions { Monitoring = LockMonitoringMode.Monitor },
            AbortToken
        );
        var callbackFired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = handle.LostToken.Register(() => callbackFired.TrySetResult());

        // when — the provider disposes without the holder releasing the lock
        await provider.DisposeAsync();

        // then — the holder's LostToken is cancelled and its loss callback fires, and another host can acquire
        handle.LostToken.IsCancellationRequested.Should().BeTrue();
        await callbackFired.Task.Bounded();

        await using var otherProvider = _CreateProvider();
        await using var reacquired = await otherProvider
            .GetRequiredService<IDistributedLock>()
            .TryAcquireAsync(
                resource,
                new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
                AbortToken
            );
        reacquired.Should().NotBeNull("teardown freed the advisory lock server-side");
    }

    [Fact]
    public async Task should_not_cancel_lost_token_when_monitored_lock_is_released_cleanly_before_storage_disposes()
    {
        // given
        await using var provider = _CreateProvider();
        var locks = provider.GetRequiredService<IDistributedLock>();
        var resource = Faker.Random.AlphaNumeric(12);
        var handle = await locks.AcquireAsync(
            resource,
            new DistributedLockAcquireOptions { Monitoring = LockMonitoringMode.Monitor },
            AbortToken
        );

        // when — holder releases cleanly before storage teardown
        await handle.DisposeAsync();
        await provider.DisposeAsync();

        // then — clean release is not lock loss
        handle.LostToken.IsCancellationRequested.Should().BeFalse();
    }

    private const string _KeyPrefix = "death:";

    private async Task<(string State, string Query)> _GetHoldingSessionAsync(string resource)
    {
        var (key1, key2) = PostgreSqlAdvisoryLockKey.FromString(_KeyPrefix + resource, allowHashing: true).Keys;

        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT a.state, a.query
            FROM pg_catalog.pg_locks l
            JOIN pg_catalog.pg_stat_activity a ON a.pid = l.pid
            WHERE l.locktype = 'advisory'
              AND l.granted
              AND a.datname = pg_catalog.current_database()
              AND l.classid = @classId
              AND l.objid = @objId
            """;
        command.Parameters.AddWithValue("classId", key1);
        command.Parameters.AddWithValue("objId", key2);

        await using var reader = await command.ExecuteReaderAsync(AbortToken);
        (await reader.ReadAsync(AbortToken)).Should().BeTrue("one session must hold the lock");

        return (reader.GetString(0), reader.GetString(1));
    }

    private async Task _TerminateLockHoldingBackendAsync(string resource)
    {
        // Resolve the exact advisory key the provider used so only the lock-holding backend is
        // terminated (avoids collateral termination of other connections in the shared container).
        var key = PostgreSqlAdvisoryLockKey.FromString(_KeyPrefix + resource, allowHashing: true);
        var (key1, key2) = key.Keys;

        await using var admin = new NpgsqlConnection(fixture.ConnectionString);
        await admin.OpenAsync(AbortToken);

        await using var command = admin.CreateCommand();
        command.CommandText = """
            SELECT pg_terminate_backend(l.pid)
            FROM pg_catalog.pg_locks l
            JOIN pg_catalog.pg_database d ON d.oid = l.database
            WHERE l.locktype = 'advisory'
              AND l.granted
              AND d.datname = pg_catalog.current_database()
              AND l.classid = @classId
              AND l.objid = @objId
              AND l.objsubid = @objSubId
              AND l.pid <> pg_backend_pid()
            """;
        command.Parameters.AddWithValue("classId", key1);
        command.Parameters.AddWithValue("objId", key2);
        command.Parameters.AddWithValue("objSubId", (short)(key.HasSingleKey ? 1 : 2));

        // Capture the result: if no backend matched (null/no rows) or termination failed (false), the
        // test must fail here rather than later asserting on a connection that was never killed.
        var terminated = await command.ExecuteScalarAsync(AbortToken);
        terminated.Should().Be(true, "the lock-holding backend should be found and terminated");
    }

    private ServiceProvider _CreateProvider()
    {
        var services = new ServiceCollection();

        // Enable Npgsql keepalive so a terminated backend is detected proactively (the held
        // connection is otherwise idle, and StateChange only fires when Npgsql next touches it).
        var builder = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { KeepAlive = 1 };

        services.AddLogging();
        services.AddHeadlessDistributedLocks(setup =>
            setup
                .ConfigureOptions(options => options.KeyPrefix = _KeyPrefix)
                .UsePostgreSql(options => options.ConnectionString = builder.ConnectionString)
        );

        return services.BuildServiceProvider();
    }
}
