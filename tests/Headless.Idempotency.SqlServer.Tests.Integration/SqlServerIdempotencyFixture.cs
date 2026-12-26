// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless.Hosting;
using Headless.Idempotency;
using Headless.Testing.Testcontainers;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;

namespace Tests;

/// <summary>
/// SQL Server leaf fixture for the idempotency conformance suite: the fixture's own database holds the idempotency
/// records, with read committed snapshot isolation off;
/// <see cref="SqlServerRcsiIdempotencyFixture" /> runs the same storage with it on. The tests of one collection run
/// one at a time, because a purge reaches every record in the database and the blocking scenarios hold locks on the
/// record table. Every collection gets its own instance of a fixture, and so its own database on the shared server,
/// which lets the collections in this file run beside each other.
/// </summary>
[UsedImplicitly]
[CollectionDefinition]
public sealed class SqlServerIdempotencyFixture
    : SqlServerIdempotencyFixtureBase,
        ICollectionFixture<SqlServerIdempotencyFixture>
{
    public override bool ReadCommittedSnapshot => false;
}

/// <summary>
/// The idempotency fixture over a database with read committed snapshot isolation on, where <c>READPAST</c> at READ
/// COMMITTED is refused unless the read also takes locks.
/// </summary>
[UsedImplicitly]
[CollectionDefinition]
public sealed class SqlServerRcsiIdempotencyFixture
    : SqlServerIdempotencyFixtureBase,
        ICollectionFixture<SqlServerRcsiIdempotencyFixture>
{
    public override bool ReadCommittedSnapshot => true;
}

public abstract class SqlServerIdempotencyFixtureBase : HeadlessSqlServerFixture, IIdempotencyFixture
{
    private const string _Records = $"[{HeadlessStorageDefaults.Schema}].[IdempotencyRecords]";

    /// <summary>Whether the database runs read committed snapshot isolation.</summary>
    public abstract bool ReadCommittedSnapshot { get; }

    /// <summary>Connection string of the database that holds the records: the fixture's own database.</summary>
    public string DatabaseConnectionString => ConnectionString;

    // The isolation level can only be set once the base fixture created the database.
    protected override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();

        await using (var master = new SqlConnection(AdminConnectionString))
        {
            await master.OpenAsync(CancellationToken.None);

            var snapshot = ReadCommittedSnapshot ? "ON" : "OFF";
            await using var alter = new SqlCommand(
                $"ALTER DATABASE [{DatabaseName}] SET READ_COMMITTED_SNAPSHOT {snapshot} WITH ROLLBACK IMMEDIATE;",
                master
            );
            await alter.ExecuteNonQueryAsync(CancellationToken.None);
        }

        await using var connection = new SqlConnection(DatabaseConnectionString);
        await connection.OpenAsync(CancellationToken.None);
        await using var probe = new SqlCommand(
            "SELECT CAST(is_read_committed_snapshot_on AS int) FROM sys.databases WHERE database_id = DB_ID();",
            connection
        );
        var probed = Convert.ToInt32(
            await probe.ExecuteScalarAsync(CancellationToken.None),
            CultureInfo.InvariantCulture
        );

        if (probed != (ReadCommittedSnapshot ? 1 : 0))
        {
            throw new InvalidOperationException(
                $"The database '{DatabaseName}' reports is_read_committed_snapshot_on = {probed}."
            );
        }
    }

    // Each host gets its own pool, and the contention tests run several hosts at once; a bounded pool keeps a runaway
    // test from exhausting the container's worker threads instead of contending.
    private string PooledConnectionString =>
        new SqlConnectionStringBuilder(DatabaseConnectionString) { MaxPoolSize = 30 }.ToString();

    public void ConfigureIdempotency(HeadlessIdempotencySetupBuilder setup)
    {
        setup.UseSqlServer(PooledConnectionString);
    }

    public DbConnection CreateConnection()
    {
        return new SqlConnection(DatabaseConnectionString);
    }

    public Task RunOwnedAsync(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        Func<IUnitOfWork, Task> operation,
        CancellationToken cancellationToken
    )
    {
        return factory.RunAsync((SqlConnection)connection, (unit, _) => operation(unit), cancellationToken);
    }

    public ValueTask<IUnitOfWork> BeginOwnedAsync(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        CancellationToken cancellationToken
    )
    {
        return factory.BeginAsync((SqlConnection)connection, cancellationToken);
    }

    public async Task<StoredRecord?> ReadRecordAsync(IdempotencyRecordKey key, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(DatabaseConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            $"""
            -- The logical record the store reads: a settled lease is a completed record, only an active or settled lease
            -- names a generation, and only an active one has an expiry.
            SELECT CAST(CASE WHEN [LeaseState] = 2 THEN 1 ELSE 0 END AS smallint), [FingerprintAlgorithm], [Fingerprint],
                CASE WHEN [LeaseState] IN (1, 2) THEN [LeaseGeneration] END,
                CASE WHEN [LeaseState] = 1 THEN [LeaseExpiresAt] END, [Result],
                [ResultContract], [RetentionUntil], [RecoveryPoint], [RecoveryState], [RecoveryContract]
            FROM {_Records}
            WHERE [TenantId] = @tenant AND [IdempotencyKey] = @recordKey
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
        await using var connection = new SqlConnection(DatabaseConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            $"""
            UPDATE {_Records}
            SET [RetentionUntil] = {_Shifted("[RetentionUntil]")}
            WHERE [TenantId] = @tenant AND [IdempotencyKey] = @recordKey
            """,
            connection
        );
        _AddKey(command, key);
        _AddShift(command, by);

        (await command.ExecuteNonQueryAsync(cancellationToken)).Should().Be(1, "the record to age must exist");
    }

    public async Task ShiftLeaseIntoPastAsync(
        IdempotencyRecordKey key,
        TimeSpan by,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new SqlConnection(DatabaseConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            $"""
            UPDATE {_Records}
            SET [LeaseExpiresAt] = {_Shifted("[LeaseExpiresAt]")}
            WHERE [TenantId] = @tenant AND [IdempotencyKey] = @recordKey AND [LeaseState] = 1
            """,
            connection
        );
        _AddKey(command, key);
        _AddShift(command, by);

        (await command.ExecuteNonQueryAsync(cancellationToken)).Should().Be(1, "the lease to age must exist");
    }

    public async Task TouchAsync(IUnitOfWork unit, CancellationToken cancellationToken)
    {
        var resource = (IRelationalUnitOfWorkResource)unit.Resource!;
        await using var command = new SqlCommand(
            "SELECT 1;",
            (SqlConnection)resource.Connection,
            (SqlTransaction)resource.Transaction
        );
        await command.ExecuteScalarAsync(cancellationToken);
    }

    private static void _AddKey(SqlCommand command, IdempotencyRecordKey key)
    {
        command.Parameters.Add(new SqlParameter("tenant", SqlDbType.NVarChar, 128) { Value = key.TenantId });
        command.Parameters.Add(new SqlParameter("recordKey", SqlDbType.NVarChar, 256) { Value = key.Key });
    }

    // One DATEADD per unit, because a single int argument overflows in seconds or nanoseconds for long spans.
    private static string _Shifted(string column)
    {
        return $"DATEADD(nanosecond, -@ns, DATEADD(second, -@s, DATEADD(day, -@d, {column})))";
    }

    private static void _AddShift(SqlCommand command, TimeSpan by)
    {
        var ticksWithinDay = by.Ticks % TimeSpan.TicksPerDay;
        command.Parameters.Add(new SqlParameter("d", SqlDbType.Int) { Value = (int)(by.Ticks / TimeSpan.TicksPerDay) });
        command.Parameters.Add(
            new SqlParameter("s", SqlDbType.Int) { Value = (int)(ticksWithinDay / TimeSpan.TicksPerSecond) }
        );
        command.Parameters.Add(
            new SqlParameter("ns", SqlDbType.Int) { Value = (int)(ticksWithinDay % TimeSpan.TicksPerSecond * 100) }
        );
    }
}

/// <summary>The differential oracle's edge-key check, the longest test here, on a database of its own.</summary>
[CollectionDefinition]
public sealed class SqlServerIdempotencyOracleCollection : ICollectionFixture<SqlServerIdempotencyFixture>;

/// <summary>The oracle's ordinary-key check, as long as its edge-key check, on a database of its own.</summary>
[CollectionDefinition]
public sealed class SqlServerIdempotencyOrdinaryKeyOracleCollection : ICollectionFixture<SqlServerIdempotencyFixture>;
