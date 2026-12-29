// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Transactions;
using Headless.DistributedLocks;
using Headless.DistributedLocks.PostgreSql;
using Headless.Sql;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Tests;

[Collection<PostgreSqlDistributedLockFixture>]
public sealed class PostgreSqlDistributedLockTests(PostgreSqlDistributedLockFixture fixture) : TestBase
{
    [Fact]
    public async Task should_acquire_release_and_issue_monotonic_fencing_tokens()
    {
        await using var provider = _CreateProvider();
        var locks = provider.GetRequiredService<IDistributedLock>();
        var resource = Faker.Random.AlphaNumeric(12);

        await using var first = await locks.AcquireAsync(resource, cancellationToken: AbortToken);
        var firstToken = first.FencingToken;
        await first.ReleaseAsync();

        await using var second = await locks.AcquireAsync(resource, cancellationToken: AbortToken);

        firstToken.Should().NotBeNull();
        second.FencingToken!.Value.Should().BeGreaterThan(firstToken!.Value);
    }

    [Fact]
    public async Task should_issue_the_fencing_token_on_the_holding_session_when_the_pool_has_one_connection()
    {
        // given (one pooled connection, and no LISTEN connection competing for it: a token drawn anywhere but on the
        // session that holds the lock would wait for a second connection the pool can never hand out)
        var builder = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { MaxPoolSize = 1, Timeout = 3 };
        await using var dataSource = NpgsqlDataSource.Create(builder.ConnectionString);
        await using var provider = _CreateProvider(options =>
        {
            options.ConnectionString = null;
            options.DataSource = dataSource;
            options.EnablePushWakeup = false;
        });
        var locks = provider.GetRequiredService<IDistributedLock>();

        // when
        await using var handle = await locks.AcquireAsync(Faker.Random.AlphaNumeric(12), cancellationToken: AbortToken);

        // then
        handle.FencingToken.Should().NotBeNull();
    }

    [Fact]
    public async Task should_issue_a_higher_token_to_the_next_holder_when_the_first_holders_session_is_terminated()
    {
        // given
        var resource = Faker.Random.AlphaNumeric(12);
        await using var firstProvider = _CreateProvider();
        await using var secondProvider = _CreateProvider();
        var first = await firstProvider
            .GetRequiredService<IDistributedLock>()
            .AcquireAsync(resource, cancellationToken: AbortToken);

        // when (the database ends the first holder's session, which drops its advisory lock)
        await _TerminateHoldingBackendAsync("test:" + resource);
        await using var second = await secondProvider
            .GetRequiredService<IDistributedLock>()
            .AcquireAsync(
                resource,
                new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromSeconds(10) },
                AbortToken
            );

        // then (a write fenced by the dead holder's token is rejected once the new holder's token is recorded)
        second.FencingToken!.Value.Should().BeGreaterThan(first.FencingToken!.Value);

        // and (the dead session cannot run its unlock, so releasing the first handle reports the failure)
        var releaseFirst = async () => await first.ReleaseAsync();
        await releaseFirst.Should().ThrowAsync<PostgresException>();
    }

    [Fact]
    public async Task should_let_a_callers_transaction_scope_commit_when_a_lock_is_acquired_inside_it()
    {
        // given (the caller's own connection joins the scope, as a repository's connection does)
        await using var provider = _CreateProvider();
        var locks = provider.GetRequiredService<IDistributedLock>();
        var resource = Faker.Random.AlphaNumeric(12);
        IDistributedLease handle;

        // when (a lock connection that joined too would make this a distributed commit, which the server refuses)
        using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync(AbortToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT pg_catalog.txid_current()";
            await command.ExecuteScalarAsync(AbortToken);

            handle = await locks.AcquireAsync(resource, cancellationToken: AbortToken);
            scope.Complete();
        }

        // then
        await using (handle)
        {
            (await locks.IsLockedAsync(resource, AbortToken)).Should().BeTrue();
        }
    }

    [Fact]
    public async Task should_return_null_expiration_for_session_scoped_lock()
    {
        await using var provider = _CreateProvider();
        var locks = provider.GetRequiredService<IDistributedLock>();
        var resource = Faker.Random.AlphaNumeric(12);

        await using var handle = await locks.AcquireAsync(resource, cancellationToken: AbortToken);

        (await locks.GetExpirationAsync(resource, AbortToken)).Should().BeNull();
        handle.CanObserveLoss.Should().BeFalse();
        handle.LostToken.Should().Be(CancellationToken.None);
    }

    [Fact]
    public async Task should_report_remote_holder_without_remote_lease_id_on_resource_targeted_inspection()
    {
        var keyPrefix = $"test:inspect:{Faker.Random.AlphaNumeric(6)}:";
        var resource = Faker.Random.AlphaNumeric(12);

        await using var ownerProvider = _CreateProvider(keyPrefix: keyPrefix);
        await using var observerProvider = _CreateProvider(keyPrefix: keyPrefix);

        var owner = ownerProvider.GetRequiredService<IDistributedLock>();
        var observer = observerProvider.GetRequiredService<IDistributedLock>();

        await using var handle = await owner.AcquireAsync(resource, cancellationToken: AbortToken);

        (await observer.GetLeaseIdAsync(resource, AbortToken)).Should().BeNull();
        (await observer.IsLockedAsync(resource, AbortToken)).Should().BeTrue();

        var info = await observer.GetLockInfoAsync(resource, AbortToken);

        info.Should().NotBeNull();
        info!.Resource.Should().Be(resource);
        info.LeaseId.Should().BeNull();
        info.TimeToLive.Should().BeNull();
    }

    [Fact]
    public async Task should_report_reader_and_writer_state_by_lock_mode()
    {
        await using var provider = _CreateProvider();
        var locks = provider.GetRequiredService<IDistributedReadWriteLock>();
        var resource = Faker.Random.AlphaNumeric(12);

        await using (var firstReader = await locks.AcquireReadLockAsync(resource, cancellationToken: AbortToken))
        await using (var secondReader = await locks.AcquireReadLockAsync(resource, cancellationToken: AbortToken))
        {
            (await locks.IsReadLockedAsync(resource, AbortToken)).Should().BeTrue();
            (await locks.IsWriteLockedAsync(resource, AbortToken)).Should().BeFalse();
            (await locks.GetReaderCountAsync(resource, AbortToken)).Should().Be(2);
        }

        await using var writer = await locks.AcquireWriteLockAsync(resource, cancellationToken: AbortToken);

        (await locks.IsReadLockedAsync(resource, AbortToken)).Should().BeFalse();
        (await locks.IsWriteLockedAsync(resource, AbortToken)).Should().BeTrue();
        (await locks.GetReaderCountAsync(resource, AbortToken)).Should().Be(0);
    }

    [Fact]
    public async Task should_not_publish_postgres_notification_when_push_wakeup_is_disabled()
    {
        const string channel = "headless_distributed_locks_release";
        const string sentinelPayload = "wakeup-disabled-fence";

        await using var listener = new NpgsqlConnection(fixture.ConnectionString);
        await listener.OpenAsync(AbortToken);

        var releaseNotifications = 0;
        var sentinelSeen = false;
        // The channel is shared by every lock test running against this database, so only a notification for
        // this test's resource counts; another test's release is not this provider publishing.
        var resource = Faker.Random.AlphaNumeric(12);
        listener.Notification += (_, args) =>
        {
            if (!string.Equals(args.Channel, channel, StringComparison.Ordinal))
            {
                return;
            }

            // The sentinel is the synchronization fence: NOTIFY delivery on a single connection is
            // ordered, so once we observe our own sentinel every notification the release could have
            // emitted (it runs strictly before the sentinel publish) has already been delivered. No
            // wall-clock wait is needed.
            if (string.Equals(args.Payload, sentinelPayload, StringComparison.Ordinal))
            {
                sentinelSeen = true;
            }
            else if (args.Payload.Contains(resource, StringComparison.Ordinal))
            {
                releaseNotifications++;
            }
        };

        await using (var command = listener.CreateCommand())
        {
            command.CommandText = $"LISTEN {channel}";
            await command.ExecuteNonQueryAsync(AbortToken);
        }

        await using var provider = _CreateProvider(options => options.EnablePushWakeup = false);
        var locks = provider.GetRequiredService<IDistributedLock>();
        await using var handle = await locks.AcquireAsync(resource, cancellationToken: AbortToken);

        await handle.ReleaseAsync();

        // Publish our own sentinel on the same channel from a separate connection, then drain the
        // listener until it arrives. Any framework-emitted release notification would be ordered before
        // the sentinel and counted by then.
        await using (var sentinelConnection = new NpgsqlConnection(fixture.ConnectionString))
        {
            await sentinelConnection.OpenAsync(AbortToken);
            await using var notify = sentinelConnection.CreateCommand();
            notify.CommandText = $"SELECT pg_notify('{channel}', @payload)";
            notify.Parameters.AddWithValue("payload", sentinelPayload);
            await notify.ExecuteNonQueryAsync(AbortToken);
        }

        while (!sentinelSeen)
        {
            await listener.WaitAsync(AbortToken).Bounded();
        }

        releaseNotifications.Should().Be(0);
    }

    [Fact]
    public async Task should_acquire_and_release_when_command_timeout_and_keep_alive_are_sub_second()
    {
        // given — positive sub-second CommandTimeout and KeepAlive pass options validation
        await using var provider = _CreateProvider(options =>
        {
            options.CommandTimeout = TimeSpan.FromMilliseconds(500);
            options.KeepAlive = TimeSpan.FromMilliseconds(500);
            options.EnablePushWakeup = true;
        });
        var locks = provider.GetRequiredService<IDistributedLock>();
        var resource = Faker.Random.AlphaNumeric(12);

        // when
        await using var handle = await locks.AcquireAsync(resource, cancellationToken: AbortToken);

        // then
        handle.Resource.Should().Be(resource);
        (await locks.IsLockedAsync(resource, AbortToken)).Should().BeTrue();
        await handle.ReleaseAsync();
        (await locks.IsLockedAsync(resource, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_reject_acquire_after_storage_is_disposed_even_when_resource_is_contended()
    {
        // given — another provider holds the resource; the second provider's storage is already disposed
        var keyPrefix = $"test:disposed:{Faker.Random.AlphaNumeric(6)}:";
        var resource = Faker.Random.AlphaNumeric(12);
        await using var holderProvider = _CreateProvider(keyPrefix: keyPrefix);
        var holderLocks = holderProvider.GetRequiredService<IDistributedLock>();
        await using var held = await holderLocks.AcquireAsync(resource, cancellationToken: AbortToken);

        await using var disposedProvider = _CreateProvider(
            options => options.EnablePushWakeup = false,
            keyPrefix: keyPrefix
        );
        var storage = disposedProvider.GetRequiredService<IConnectionScopedLockStorage>();
        await ((IAsyncDisposable)storage).DisposeAsync();

        // when
        var act = async () =>
            await storage.TryAcquireAsync(
                resource,
                Guid.NewGuid().ToString("N"),
                isShared: false,
                observeLoss: false,
                AbortToken
            );

        // then
        await act.Should().ThrowAsync<ObjectDisposedException>();
    }

    private async Task _TerminateHoldingBackendAsync(string keyMaterial)
    {
        var key = PostgreSqlAdvisoryLockKey.FromString(keyMaterial, allowHashing: true);
        var (key1, key2) = key.Keys;

        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT pg_catalog.pg_terminate_backend(l.pid)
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

        (await command.ExecuteScalarAsync(AbortToken))
            .Should()
            .Be(true, "the first holder's backend must be found and ended");
    }

    private ServiceProvider _CreateProvider(
        Action<PostgreSqlDistributedLockOptions>? configure = null,
        string keyPrefix = "test:"
    )
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddHeadlessDistributedLocks(setup =>
            setup
                .ConfigureOptions(options => options.KeyPrefix = keyPrefix)
                .UsePostgreSql(options =>
                {
                    options.ConnectionString = fixture.ConnectionString;
                    configure?.Invoke(options);
                })
        );

        return services.BuildServiceProvider();
    }
}
