// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.DistributedLocks.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Tests;

/// <summary>
/// Runs the cross-provider lock conformance contract (<see cref="DistributedLockTestsBase"/>)
/// against the PostgreSQL advisory-lock provider. Backend-specific behavior (advisory keys,
/// LISTEN/NOTIFY, fencing sequence, transaction coupling, connection death) lives in the sibling
/// test classes; this class only wires the provider and exposes the portable scenarios as facts.
/// </summary>
[Collection<PostgreSqlDistributedLockFixture>]
public sealed class PostgreSqlDistributedLockConformanceTests : DistributedLockTestsBase
{
    private readonly ServiceProvider _services;
    private readonly IDistributedLock _provider;
    private readonly string _connectionString;
    private readonly string _keyPrefix;

    public PostgreSqlDistributedLockConformanceTests(PostgreSqlDistributedLockFixture fixture)
    {
        _connectionString = fixture.ConnectionString;
        _keyPrefix = $"conformance:{Faker.Random.AlphaNumeric(6)}:";

        // Keepalive lets the provider notice a terminated backend while the held connection is idle; without it the
        // connection-death cases would wait for the next command that never comes.
        var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { KeepAlive = 1 };

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDistributedLocks(setup =>
            setup
                .ConfigureOptions(options => options.KeyPrefix = _keyPrefix)
                .UsePostgreSql(options => options.ConnectionString = connectionString.ConnectionString)
        );

        _services = services.BuildServiceProvider();
        _provider = _services.GetRequiredService<IDistributedLock>();
    }

    protected override IDistributedLock GetLockProvider()
    {
        return _provider;
    }

    protected override async Task KillLockHoldingConnectionAsync(
        IDistributedLease handle,
        CancellationToken cancellationToken
    )
    {
        // Resolve the exact advisory key so only the backend holding this handle's lock is terminated, not other
        // connections sharing the container.
        var key = PostgreSqlAdvisoryLockKey.FromString(_keyPrefix + handle.Resource, allowHashing: true);
        var (key1, key2) = key.Keys;

        await using var admin = new NpgsqlConnection(_connectionString);
        await admin.OpenAsync(cancellationToken);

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

        var terminated = await command.ExecuteScalarAsync(cancellationToken);
        terminated.Should().Be(true, "the lock-holding backend should be found and terminated");
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _services.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    // Cases a connection-scoped lock cannot satisfy are allow-listed, with reasons, in
    // tests/Headless.Testing.Tests.Unit/Conformance/ConformanceCaseAllowList.cs.

    [Fact]
    public override Task should_fire_handle_lost_token_when_lock_holding_connection_dies()
    {
        return base.should_fire_handle_lost_token_when_lock_holding_connection_dies();
    }

    [Fact]
    public override Task should_not_renew_after_lock_holding_connection_dies()
    {
        return base.should_not_renew_after_lock_holding_connection_dies();
    }
}
