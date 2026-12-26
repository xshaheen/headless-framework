// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless.Fencing;
using Headless.Hosting;
using Headless.Sql;
using Headless.Sql.SqlServer;
using Headless.Testing.Testcontainers;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;

namespace Tests;

/// <summary>
/// SQL Server leaf fixture for the fencing conformance suite: the fixture's own database holds the leases, and a
/// second, empty database derived from it proves that a unit on another database is refused. The lease database runs
/// with read committed snapshot isolation off; <see cref="SqlServerRcsiFencingFixture" /> runs the same storage with
/// it on. The tests of one collection run one at a time, because the blocking scenarios hold key-range locks on the
/// lease table that a test beside them in the same database would wait on. Every collection gets its own instance of
/// a fixture, and so its own pair of databases on the shared server, which lets the collections in this file run
/// beside each other.
/// </summary>
[UsedImplicitly]
[CollectionDefinition]
public sealed class SqlServerFencingFixture : SqlServerFencingFixtureBase, ICollectionFixture<SqlServerFencingFixture>
{
    public override bool ReadCommittedSnapshot => false;
}

/// <summary>
/// The fencing fixture over a lease database with read committed snapshot isolation on, where <c>READPAST</c> at
/// READ COMMITTED is refused unless the read also takes locks.
/// </summary>
[UsedImplicitly]
[CollectionDefinition]
public sealed class SqlServerRcsiFencingFixture
    : SqlServerFencingFixtureBase,
        ICollectionFixture<SqlServerRcsiFencingFixture>
{
    public override bool ReadCommittedSnapshot => true;
}

public abstract class SqlServerFencingFixtureBase : HeadlessSqlServerFixture, ILeasesFixture, IFencedRowsFixture
{
    private const string _HandoffTable = "[dbo].[FencingHandoffs]";

    public ISqlDialect Dialect => SqlServerDialect.Instance;

    // Not the storage schema, which the lease tests may drop and recreate.
    public string Schema => "dbo";

    /// <summary>Whether the lease database runs read committed snapshot isolation.</summary>
    public abstract bool ReadCommittedSnapshot { get; }

    /// <summary>Connection string of the database that holds the leases: the fixture's own database.</summary>
    public string LeaseConnectionString => ConnectionString;

    public string OtherDatabaseConnectionString => ConnectionStringFor(DerivedDatabaseName("other"));

    // The databases can only be created once the container accepts logins.
    protected override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await CreateDatabaseAsync(DerivedDatabaseName("other"), CancellationToken.None);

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

        await ExecuteAsync(
            $"""
            CREATE TABLE {_HandoffTable} (
                [id] bigint IDENTITY(1, 1) PRIMARY KEY,
                [TenantId] nvarchar(128) NOT NULL,
                [Kind] nvarchar(64) NOT NULL,
                [Resource] nvarchar(256) NOT NULL,
                [Generation] bigint NOT NULL
            );
            """,
            CancellationToken.None
        );

        await ExecuteAsync(
            """
            CREATE TABLE [dbo].[work_items] (
                [id] uniqueidentifier NOT NULL PRIMARY KEY,
                [status] nvarchar(200) NOT NULL,
                [parent_id] uniqueidentifier NULL,
                [lease_generation] bigint NOT NULL DEFAULT 0,
                [lease_state] smallint NOT NULL DEFAULT 0,
                [lease_expires_at] datetimeoffset(7) NULL,
                [lease_holder] nvarchar(405) NULL,
                [lease_takeover_count] int NOT NULL DEFAULT 0
            );

            CREATE SEQUENCE [dbo].[work_item_generations] AS bigint START WITH 1 INCREMENT BY 1 NO CYCLE;
            """,
            CancellationToken.None
        );

        var probed = await ScalarAsync(
            "SELECT CAST(is_read_committed_snapshot_on AS int) FROM sys.databases WHERE database_id = DB_ID()",
            CancellationToken.None
        );

        if (probed != (ReadCommittedSnapshot ? 1 : 0))
        {
            throw new InvalidOperationException(
                $"The lease database '{DatabaseName}' reports is_read_committed_snapshot_on = {probed}."
            );
        }
    }

    public void ConfigureProvider(HeadlessFencingSetupBuilder setup)
    {
        // Each host gets its own pool, and the contention tests run several hosts at once; a bounded pool keeps a
        // runaway test from exhausting the container's worker threads instead of contending.
        setup.UseSqlServer(new SqlConnectionStringBuilder(LeaseConnectionString) { MaxPoolSize = 30 }.ToString());
    }

    public DbConnection CreateConnection()
    {
        return new SqlConnection(LeaseConnectionString);
    }

    public DbConnection CreateOtherDatabaseConnection()
    {
        return new SqlConnection(OtherDatabaseConnectionString);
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

    public IUnitOfWork Enlist(IUnitOfWorkFactory factory, DbConnection connection, DbTransaction transaction)
    {
        return factory.Enlist((SqlConnection)connection, (SqlTransaction)transaction);
    }

    public Task<StoredLease?> ReadLeaseAsync(LeaseKey key, CancellationToken cancellationToken)
    {
        return ReadLeaseAsync(key, HeadlessStorageDefaults.Schema, cancellationToken);
    }

    public async Task<StoredLease?> ReadLeaseAsync(LeaseKey key, string schema, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(LeaseConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            $"""
            SELECT [Generation], [State], [GrantedAt], [ExpiresAt], [EndedAt] FROM [{schema}].[FencingLeases]
            WHERE [TenantId] = @tenant AND [Kind] = @kind AND [Resource] = @resource
            """,
            connection
        );
        _AddKey(command, key);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new StoredLease(
            reader.GetInt64(0),
            (StoredLeaseState)reader.GetInt16(1),
            await reader.GetFieldValueAsync<DateTimeOffset>(2, cancellationToken),
            await reader.GetFieldValueAsync<DateTimeOffset>(3, cancellationToken),
            await reader.IsDBNullAsync(4, cancellationToken)
                ? null
                : await reader.GetFieldValueAsync<DateTimeOffset>(4, cancellationToken)
        );
    }

    public async Task ShiftIntoPastAsync(LeaseKey key, TimeSpan by, CancellationToken cancellationToken)
    {
        // One DATEADD per unit, because a single int argument overflows in seconds or nanoseconds for long spans.
        const string shift = "DATEADD(nanosecond, -@ns, DATEADD(second, -@s, DATEADD(day, -@d, {0})))";

        await using var connection = new SqlConnection(LeaseConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            $"""
            UPDATE [{HeadlessStorageDefaults.Schema}].[FencingLeases]
            SET [GrantedAt] = {string.Format(CultureInfo.InvariantCulture, shift, "[GrantedAt]")},
                [ExpiresAt] = {string.Format(CultureInfo.InvariantCulture, shift, "[ExpiresAt]")},
                [EndedAt] = {string.Format(CultureInfo.InvariantCulture, shift, "[EndedAt]")}
            WHERE [TenantId] = @tenant AND [Kind] = @kind AND [Resource] = @resource
            """,
            connection
        );
        _AddKey(command, key);
        var ticksWithinDay = by.Ticks % TimeSpan.TicksPerDay;
        command.Parameters.Add(new SqlParameter("d", SqlDbType.Int) { Value = (int)(by.Ticks / TimeSpan.TicksPerDay) });
        command.Parameters.Add(
            new SqlParameter("s", SqlDbType.Int) { Value = (int)(ticksWithinDay / TimeSpan.TicksPerSecond) }
        );
        command.Parameters.Add(
            new SqlParameter("ns", SqlDbType.Int) { Value = (int)(ticksWithinDay % TimeSpan.TicksPerSecond * 100) }
        );

        (await command.ExecuteNonQueryAsync(cancellationToken)).Should().Be(1, "the lease row to age must exist");
    }

    public async Task WriteHandoffAsync(IUnitOfWork unit, ExpiredLease lease, CancellationToken cancellationToken)
    {
        var resource = (IRelationalUnitOfWorkResource)unit.Resource!;
        await using var command = new SqlCommand(
            $"INSERT INTO {_HandoffTable} ([TenantId], [Kind], [Resource], [Generation]) VALUES (@tenant, @kind, @resource, @generation)",
            (SqlConnection)resource.Connection,
            (SqlTransaction)resource.Transaction
        );
        command.Parameters.AddWithValue("tenant", lease.TenantId ?? "");
        command.Parameters.AddWithValue("kind", lease.Kind);
        command.Parameters.AddWithValue("resource", lease.Resource);
        command.Parameters.AddWithValue("generation", lease.Generation);

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<LeaseHandoff>> ReadHandoffsAsync(string kind, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(LeaseConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            $"SELECT [TenantId], [Resource], [Generation] FROM {_HandoffTable} WHERE [Kind] = @kind",
            connection
        );
        command.Parameters.AddWithValue(nameof(kind), kind);

        var handoffs = new List<LeaseHandoff>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        while (await reader.ReadAsync(cancellationToken))
        {
            handoffs.Add(new LeaseHandoff(reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
        }

        return handoffs;
    }

    public async Task<int> ScalarAsync(
        string sql,
        CancellationToken cancellationToken,
        params (string Name, object Value)[] parameters
    )
    {
        await using var connection = new SqlConnection(LeaseConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);

        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    public async Task ExecuteAsync(string sql, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(LeaseConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Drops the lease table, the generation sequence, and the schema runner's history, then their schema once nothing
    /// else is in it. The history goes too: the runner trusts it, so a history that outlived the table would stop the
    /// table being recreated. The schema stays while another suite's objects are in it, because every Headless feature
    /// shares it.
    /// </summary>
    public static string DropStorageSql(string schema)
    {
        return $"""
            IF OBJECT_ID(N'{schema}.FencingLeases', N'U') IS NOT NULL DROP TABLE [{schema}].[FencingLeases];
            IF OBJECT_ID(N'{schema}.FencingLeaseGenerations', N'SO') IS NOT NULL DROP SEQUENCE [{schema}].[FencingLeaseGenerations];
            IF OBJECT_ID(N'{schema}.headless_schema_history', N'U') IS NOT NULL DROP TABLE [{schema}].[headless_schema_history];
            IF SCHEMA_ID(N'{schema}') IS NOT NULL
                AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID(N'{schema}'))
                EXEC(N'DROP SCHEMA [{schema}]');
            """;
    }

    private static void _AddKey(SqlCommand command, LeaseKey key)
    {
        command.Parameters.AddWithValue("tenant", key.TenantId);
        command.Parameters.AddWithValue("kind", key.Kind);
        command.Parameters.AddWithValue("resource", key.Resource);
    }
}

/// <summary>The differential oracle's edge-key check, the longest test here, on databases of its own.</summary>
[CollectionDefinition]
public sealed class SqlServerFencingOracleCollection : ICollectionFixture<SqlServerFencingFixture>;

/// <summary>The oracle's ordinary-key check, as long as its edge-key check, on databases of its own.</summary>
[CollectionDefinition]
public sealed class SqlServerFencingOrdinaryKeyOracleCollection : ICollectionFixture<SqlServerFencingFixture>;
