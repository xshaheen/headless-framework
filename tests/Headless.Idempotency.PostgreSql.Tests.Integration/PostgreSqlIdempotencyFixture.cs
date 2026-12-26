// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Hosting;
using Headless.Idempotency;
using Headless.Testing.Testcontainers;
using Headless.UnitOfWork;
using Npgsql;
using NpgsqlTypes;

namespace Tests;

/// <summary>
/// PostgreSQL leaf fixture for the idempotency conformance suite: one container whose database holds the idempotency
/// records. Tests run serially because the blocking scenarios measure how long a call
/// waits.
/// </summary>
[UsedImplicitly]
[CollectionDefinition(DisableParallelization = true)]
public sealed class PostgreSqlIdempotencyFixture
    : HeadlessPostgreSqlFixture,
        ICollectionFixture<PostgreSqlIdempotencyFixture>,
        IIdempotencyFixture
{
    private const string _Records = $"\"{HeadlessStorageDefaults.Schema}\".idempotency_records";

    // Each host gets its own pool, and the contention tests run several hosts at once; the default pool of 100 per
    // host would let them exceed the container's max_connections and fail with 53300 instead of contending.
    private string PooledConnectionString =>
        new NpgsqlConnectionStringBuilder(ConnectionString) { MaxPoolSize = 30 }.ToString();

    protected override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
    }

    public void ConfigureIdempotency(HeadlessIdempotencySetupBuilder setup)
    {
        setup.UsePostgreSql(PooledConnectionString);
    }

    public DbConnection CreateConnection()
    {
        return new NpgsqlConnection(ConnectionString);
    }

    public Task RunOwnedAsync(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        Func<IUnitOfWork, Task> operation,
        CancellationToken cancellationToken
    )
    {
        return factory.RunAsync((NpgsqlConnection)connection, (unit, _) => operation(unit), cancellationToken);
    }

    public ValueTask<IUnitOfWork> BeginOwnedAsync(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        CancellationToken cancellationToken
    )
    {
        return factory.BeginAsync((NpgsqlConnection)connection, cancellationToken);
    }

    public async Task<StoredRecord?> ReadRecordAsync(IdempotencyRecordKey key, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"""
            -- The logical record the store reads: a settled lease is a completed record, only an active or settled lease
            -- names a generation, and only an active one has an expiry.
            SELECT CASE WHEN lease_state = 2 THEN 1 ELSE 0 END::smallint, fingerprint_algorithm, fingerprint,
                CASE WHEN lease_state IN (1, 2) THEN lease_generation END,
                CASE WHEN lease_state = 1 THEN lease_expires_at END, result, result_contract,
                retention_until, recovery_point, recovery_state, recovery_contract
            FROM {_Records}
            WHERE tenant_id = @tenant AND idempotency_key = @recordKey
            """,
            connection
        );
        _AddKey(command, key);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new StoredRecord(
            (IdempotencyRecordStatus)reader.GetInt16(0),
            reader.GetString(1),
            await reader.GetFieldValueAsync<byte[]>(2, cancellationToken),
            await reader.IsDBNullAsync(3, cancellationToken) ? null : reader.GetInt64(3),
            await reader.IsDBNullAsync(4, cancellationToken)
                ? null
                : await reader.GetFieldValueAsync<DateTimeOffset>(4, cancellationToken),
            await reader.IsDBNullAsync(5, cancellationToken)
                ? null
                : await reader.GetFieldValueAsync<byte[]>(5, cancellationToken),
            await reader.IsDBNullAsync(6, cancellationToken) ? null : reader.GetString(6),
            await reader.GetFieldValueAsync<DateTimeOffset>(7, cancellationToken),
            await reader.IsDBNullAsync(8, cancellationToken) ? null : reader.GetString(8),
            await reader.IsDBNullAsync(9, cancellationToken)
                ? null
                : await reader.GetFieldValueAsync<byte[]>(9, cancellationToken),
            await reader.IsDBNullAsync(10, cancellationToken) ? null : reader.GetString(10)
        );
    }

    public async Task ShiftRecordIntoPastAsync(
        IdempotencyRecordKey key,
        TimeSpan by,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"""
            UPDATE {_Records} SET retention_until = retention_until - @age
            WHERE tenant_id = @tenant AND idempotency_key = @recordKey
            """,
            connection
        );
        _AddKey(command, key);
        command.Parameters.Add(new NpgsqlParameter<TimeSpan>("age", NpgsqlDbType.Interval) { TypedValue = by });

        (await command.ExecuteNonQueryAsync(cancellationToken)).Should().Be(1, "the record to age must exist");
    }

    public async Task ShiftLeaseIntoPastAsync(
        IdempotencyRecordKey key,
        TimeSpan by,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"""
            UPDATE {_Records} SET lease_expires_at = lease_expires_at - @age
            WHERE tenant_id = @tenant AND idempotency_key = @recordKey AND lease_state = 1
            """,
            connection
        );
        _AddKey(command, key);
        command.Parameters.Add(new NpgsqlParameter<TimeSpan>("age", NpgsqlDbType.Interval) { TypedValue = by });

        (await command.ExecuteNonQueryAsync(cancellationToken)).Should().Be(1, "the lease to age must exist");
    }

    public async Task TouchAsync(IUnitOfWork unit, CancellationToken cancellationToken)
    {
        var resource = (IRelationalUnitOfWorkResource)unit.Resource!;
        await using var command = new NpgsqlCommand(
            "SELECT 1;",
            (NpgsqlConnection)resource.Connection,
            (NpgsqlTransaction)resource.Transaction
        );
        await command.ExecuteScalarAsync(cancellationToken);
    }

    private static void _AddKey(NpgsqlCommand command, IdempotencyRecordKey key)
    {
        command.Parameters.AddWithValue("tenant", key.TenantId);
        command.Parameters.AddWithValue("recordKey", key.Key);
    }
}
