// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless;
using Headless.Fencing;
using Headless.Jobs;

namespace Tests.Cluster;

/// <summary>
/// Reads one run's time-job rows from its database over the harness's own route, so what it reports does not depend on
/// any node being reachable.
/// </summary>
public sealed class ClusterStoreReader(ClusterStoreFixture store, string connectionString)
{
    private const int _MaxDeadlockAttempts = 5;
    private int _observationFailures;

    /// <summary>The harness view of this run's database.</summary>
    public IJobsCoordinationFixture View { get; } = store.View(connectionString);

    /// <summary>How many row observations by job bodies failed to read the store.</summary>
    public int CountObservationFailures() => Volatile.Read(ref _observationFailures);

    /// <summary>Every time-job row.</summary>
    public async Task<IReadOnlyList<StoreRow>> ReadRowsAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await _ReadRowsOnceAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (DbException ex) when (attempt < _MaxDeadlockAttempts && _IsSqlServerDeadlock(ex))
            {
                // Under SQL Server's default pessimistic READ COMMITTED (READ_COMMITTED_SNAPSHOT off), this observer's
                // table scan can be chosen as deadlock victim (1205) against active node claims/updates. Retry cleanly.
            }
        }
    }

    private static bool _IsSqlServerDeadlock(DbException exception) =>
        RelationalFaults.GetSqlServerErrorNumbers(exception).Contains(SqlErrorCodes.SqlServer.DeadlockVictim);

    private async Task<IReadOnlyList<StoreRow>> _ReadRowsOnceAsync(CancellationToken cancellationToken)
    {
        await using var connection = store.CreateConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = View.Sql(
            "SELECT \"Id\", \"Status\", \"LeaseGeneration\", \"LeaseState\", \"LeaseExpiresAt\", \"LeaseHolder\", "
                + $"\"LeaseTakeoverCount\", \"RetryCount\" FROM {View.QualifiedTimeJobsTable};"
        );

        var rows = new List<StoreRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(
                new StoreRow(
                    reader.GetGuid(0),
                    Enum.Parse<JobStatus>(reader.GetString(1)),
                    await _ReadLeaseAsync(reader, 2, cancellationToken).ConfigureAwait(false),
                    Convert.ToInt32(reader.GetValue(7), CultureInfo.InvariantCulture)
                )
            );
        }

        return rows;
    }

    /// <summary>
    /// What a body sees of its own row when it starts or just before it returns: the lease, and whether the lease deadline has passed on
    /// the store's clock, the clock the completion fence judges it on. Null when the read itself failed.
    /// </summary>
    public async Task<RowObservation?> ObserveAsync(Guid id)
    {
        try
        {
            await using var connection = store.CreateConnection(connectionString);
            await connection.OpenAsync().ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = View.Sql(
                "SELECT \"Status\", \"LeaseGeneration\", \"LeaseState\", \"LeaseHolder\", "
                    + $"CASE WHEN \"LeaseExpiresAt\" IS NOT NULL AND \"LeaseExpiresAt\" < {View.LeaseDatabaseClockSql} THEN 1 ELSE 0 END "
                    + $"FROM {View.QualifiedTimeJobsTable} WHERE \"Id\" = @id;"
            );
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@id";
            parameter.Value = id;
            command.Parameters.Add(parameter);

            await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);

            if (!await reader.ReadAsync().ConfigureAwait(false))
            {
                return null;
            }

            return new RowObservation(
                Enum.Parse<JobStatus>(reader.GetString(0)),
                await reader.IsDBNullAsync(3).ConfigureAwait(false) ? null : reader.GetString(3),
                Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture),
                (RowLeaseState)Convert.ToInt16(reader.GetValue(2), CultureInfo.InvariantCulture),
                Convert.ToInt32(reader.GetValue(4), CultureInfo.InvariantCulture) == 1
            );
        }
        catch (DbException)
        {
            // The observation only sharpens the generation and stale-settle checks; a failed read is counted and reported instead.
            Interlocked.Increment(ref _observationFailures);
            return null;
        }
    }

    private static async Task<RowLeaseSnapshot> _ReadLeaseAsync(
        DbDataReader reader,
        int ordinal,
        CancellationToken cancellationToken
    )
    {
        var generation = Convert.ToInt64(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
        var state = (RowLeaseState)Convert.ToInt16(reader.GetValue(ordinal + 1), CultureInfo.InvariantCulture);
        var expiresAt = await reader.IsDBNullAsync(ordinal + 2, cancellationToken).ConfigureAwait(false)
            ? (DateTimeOffset?)null
            : await reader.GetFieldValueAsync<DateTimeOffset>(ordinal + 2, cancellationToken).ConfigureAwait(false);
        var holder = await reader.IsDBNullAsync(ordinal + 3, cancellationToken).ConfigureAwait(false)
            ? null
            : reader.GetString(ordinal + 3);
        var takeovers = Convert.ToInt32(reader.GetValue(ordinal + 4), CultureInfo.InvariantCulture);

        return new RowLeaseSnapshot(generation, state, expiresAt, holder, takeovers);
    }
}
