// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.DistributedLocks;
using Headless.DistributedLocks.PostgreSql;
using Headless.Testing;
using Headless.Testing.Tests;
using Npgsql;

namespace Tests;

/// <summary>
/// An advisory unlock that throws leaves the lock held on its session. Npgsql defers its reset until a pooled connection
/// is reused, so returning that session to the pool would keep the lock held for as long as the connection sits idle.
/// These tests observe the lock in <c>pg_locks</c> after an injected unlock failure.
/// </summary>
[Collection<PostgreSqlDistributedLockFixture>]
public sealed class PostgresFailedUnlockTests(PostgreSqlDistributedLockFixture fixture) : TestBase
{
    private static readonly TimeSpan _FreeWithin = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task should_free_the_advisory_lock_when_its_unlock_throws()
    {
        // given
        await using var dataSource = NpgsqlDataSource.Create(fixture.ConnectionString);
        var pool = new MultiplexedConnectionLockPool(_ => new PostgresDatabaseConnection(
            dataSource,
            TimeProvider.System,
            monitoringCommandTimeoutSeconds: 5
        ));
        var strategy = new ThrowingReleaseStrategy(new PostgresAdvisoryLock(isShared: false, TimeProvider.System));
        var resource = "postgres-failed-unlock:" + Faker.Random.Guid();

        var handle = await pool.TryAcquireAsync(
            dataSource.ConnectionString,
            resource,
            TimeSpan.Zero,
            strategy,
            Timeout.InfiniteTimeSpan,
            AbortToken
        );
        handle.Should().NotBeNull();
        (await _IsHeldAsync(resource)).Should().BeTrue();

        // when
        var release = async () => await handle!.DisposeAsync();

        // then
        await release.Should().ThrowAsync<InvalidOperationException>();
        // The session holding the failed lock must be ended, which frees the lock.
        await Eventually.UntilAsync(
            _ => _IsHeldAsync(resource),
            held => !held,
            _FreeWithin,
            TimeSpan.FromMilliseconds(100),
            cancellationToken: AbortToken
        );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_dispose_without_error_when_the_connection_dies_while_the_unlock_waits_for_the_monitor(
        bool shareConnection
    )
    {
        // given (a held lock on a shared or a dedicated connection)
        await using var dataSource = NpgsqlDataSource.Create(fixture.ConnectionString);
        PostgresDatabaseConnection? connection = null;
        var strategy = new PostgresAdvisoryLock(isShared: false, TimeProvider.System);
        var resource = "postgres-died-waiting:" + Faker.Random.Guid();

        var handle = shareConnection
            ? await new MultiplexedConnectionLockPool(_ => createConnection()).TryAcquireAsync(
                dataSource.ConnectionString,
                resource,
                TimeSpan.Zero,
                strategy,
                Timeout.InfiniteTimeSpan,
                AbortToken
            )
            : await new DedicatedConnectionOrTransactionDbDistributedLock(
                resource,
                createConnection,
                useTransaction: false,
                keepaliveCadence: Timeout.InfiniteTimeSpan
            ).TryAcquireAsync(TimeSpan.Zero, strategy, contextHandle: null, AbortToken);
        handle.Should().NotBeNull();

        // when (the unlock passed its state check and waits for the connection lock, as it does behind the monitor, and
        // the session ends before it gets the lock)
        Task release;

        using (await connection!.ConnectionMonitor.AcquireConnectionLockAsync(AbortToken))
        {
            release = handle!.DisposeAsync().AsTask();
            release.IsCompleted.Should().BeFalse("the unlock must be waiting for the connection lock");

            var inner = (NpgsqlConnection)connection.InnerConnection;
            await _TerminateBackendAsync(inner.ProcessID);
            var observeDeath = async () => await inner.WaitAsync(AbortToken);
            await observeDeath.Should().ThrowAsync<PostgresException>();
            inner.State.Should().NotBe(ConnectionState.Open);
        }

        // then (the session is gone and the lock with it, so there is nothing to unlock and nothing to report)
        var awaitRelease = async () => await release;
        await awaitRelease.Should().NotThrowAsync();
        (await _IsHeldAsync(resource)).Should().BeFalse();

        PostgresDatabaseConnection createConnection()
        {
            return connection = new PostgresDatabaseConnection(
                dataSource,
                TimeProvider.System,
                monitoringCommandTimeoutSeconds: 5
            );
        }
    }

    private async Task _TerminateBackendAsync(int processId)
    {
        await using var admin = new NpgsqlConnection(fixture.ConnectionString);
        await admin.OpenAsync(AbortToken);

        await using var command = admin.CreateCommand();
        command.CommandText = "SELECT pg_terminate_backend(@pid)";
        command.Parameters.AddWithValue("pid", processId);
        (await command.ExecuteScalarAsync(AbortToken)).Should().Be(true);
    }

    private async Task<bool> _IsHeldAsync(string resource)
    {
        var key = PostgreSqlAdvisoryLockKey.FromString(resource, allowHashing: true);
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

        return (long)(await command.ExecuteScalarAsync(AbortToken))! > 0;
    }

    /// <summary>Delegates to the real advisory strategy but fails every release before it reaches the server.</summary>
    private sealed class ThrowingReleaseStrategy(PostgresAdvisoryLock inner) : IDbSynchronizationStrategy<object>
    {
        public bool IsUpgradeable => inner.IsUpgradeable;

        public object GetHeldLockIdentity(string resourceName)
        {
            return inner.GetHeldLockIdentity(resourceName);
        }

        public ValueTask<object?> TryAcquireAsync(
            DatabaseConnection connection,
            string resourceName,
            TimeSpan timeout,
            CancellationToken cancellationToken
        )
        {
            return inner.TryAcquireAsync(connection, resourceName, timeout, cancellationToken);
        }

        public ValueTask ReleaseAsync(DatabaseConnection connection, string resourceName, object lockCookie)
        {
            throw new InvalidOperationException("Simulated unlock failure.");
        }
    }
}
