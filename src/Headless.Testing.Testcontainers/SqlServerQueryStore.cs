// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Checks;
using Microsoft.Data.SqlClient;

namespace Headless.Testing.Testcontainers;

/// <summary>
/// Captures the statements one SQL Server database runs, with their plans, in that database's Query Store, so a test can
/// assert what the code under test sent and how the server planned it.
/// </summary>
/// <remarks>
/// <para>
/// Use it instead of the plan cache DMVs (<c>sys.dm_exec_query_stats</c>, <c>sys.dm_exec_sql_text</c>,
/// <c>sys.dm_exec_query_plan</c>). They scan every database's plans on the server, so on a server other test processes
/// share they fail with "Database '…' is in transition" while another database goes offline or is dropped. The Query
/// Store catalog views read only the connection's own database.
/// </para>
/// <para>
/// Every member works on the database of the open <see cref="SqlConnection"/> it is given. Call
/// <see cref="EnableAsync(SqlConnection, CancellationToken)"/> before the statements under test run, <see cref="ReadAsync"/> after them, and
/// <see cref="DisableAsync"/> in a <see langword="finally"/> block or the test's teardown. Turning the Query Store on and off does not
/// need exclusive access to the database, but tests that share one database must not capture at the same time.
/// </para>
/// </remarks>
public static class SqlServerQueryStore
{
    // A store just turned on reports READ_WRITE before it captures anything, and no event says when it starts, so
    // EnableAsync polls a probe statement. It usually lands on the first or second try.
    private static readonly TimeSpan _ReadyPollInterval = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan _ReadyTimeout = TimeSpan.FromSeconds(10);

    // DisableAsync runs from cleanup paths whose token may already be cancelled, so its command carries its own bound.
    private const int _DisableCommandTimeoutSeconds = 30;
    private const string _ReadyMarker = "headless-query-store-ready";
    private const string _ReadyProbe = $"SELECT /* {_ReadyMarker} */ COUNT(*) FROM sys.objects OPTION (RECOMPILE);";

    /// <summary>
    /// Turns the connection's database's Query Store on, capturing every statement, waits until it captures, then
    /// empties it and clears that database's plan cache, so the next run of each statement compiles and is captured.
    /// </summary>
    /// <param name="connection">An open connection to the database to capture.</param>
    /// <param name="cancellationToken">Cancels the wait and the commands.</param>
    /// <remarks>
    /// <para>
    /// A Query Store just switched on reports itself on before it records statements, so a statement run right after
    /// the switch can go unrecorded. This method runs a probe statement until the store records it, within ten seconds
    /// in all, the probe and its reads included, and returns only then.
    /// </para>
    /// <para>
    /// Only this database's plan cache is cleared (<c>ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE</c>); a
    /// plan compiled before the Query Store was on would otherwise be reused without being captured.
    /// </para>
    /// <para>
    /// When any step fails or is cancelled, the method turns the store back off before it throws, so a caller never
    /// inherits a store left capturing. Call it inside the <see langword="try"/> whose <see langword="finally"/> calls
    /// <see cref="DisableAsync"/> all the same.
    /// </para>
    /// </remarks>
    /// <exception cref="SqlException">The login may not alter the database, or the engine has no Query Store.</exception>
    /// <exception cref="TimeoutException">The Query Store recorded no statement within ten seconds.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <exception cref="AggregateException">
    /// A step failed and turning the store back off failed too; it holds both exceptions, the step's first.
    /// </exception>
    public static Task EnableAsync(SqlConnection connection, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(connection);

        return EnableAsync(connection, _ReadyTimeout, cancellationToken);
    }

    internal static async Task EnableCoreAsync(
        Func<CancellationToken, Task> enableAndWait,
        Func<CancellationToken, Task> disable,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await enableAndWait(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            // A command cancelled mid-flight fails with SqlException or InvalidOperationException rather than
            // OperationCanceledException, and _WaitUntilCapturingAsync passes an internal linked token that is
            // disposed before this catch runs, so normalize any caller-driven cancellation onto cancellationToken.
            var surfaced =
                cancellationToken.IsCancellationRequested
                && (failure is not OperationCanceledException oce || oce.CancellationToken != cancellationToken)
                    ? new OperationCanceledException(
                        "Turning the Query Store on was cancelled.",
                        failure,
                        cancellationToken
                    )
                    : null;

            try
            {
                // The caller's token may be the reason for the failure, so the cleanup runs on DisableAsync's own bound.
                await disable(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception cleanupFailure)
            {
                throw new AggregateException(
                    "Turning the Query Store on failed, and turning it back off failed too.",
                    surfaced ?? failure,
                    cleanupFailure
                );
            }

            if (surfaced is not null)
            {
                throw surfaced;
            }

            throw;
        }
    }

    /// <summary>Turns the Query Store on as the public overload does, waiting at most <paramref name="readyTimeout"/>.</summary>
    internal static Task EnableAsync(
        SqlConnection connection,
        TimeSpan readyTimeout,
        CancellationToken cancellationToken
    )
    {
        return EnableCoreAsync(
            async ct =>
            {
                // Emptying the store first drops a probe an interrupted earlier call left behind, which would end the wait
                // early.
                await using (
                    var enable = new SqlCommand(
                        """
                        ALTER DATABASE CURRENT SET QUERY_STORE CLEAR;
                        ALTER DATABASE CURRENT SET QUERY_STORE = ON (OPERATION_MODE = READ_WRITE, QUERY_CAPTURE_MODE = ALL);
                        """,
                        connection
                    )
                )
                {
                    await enable.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await _WaitUntilCapturingAsync(connection, readyTimeout, ct).ConfigureAwait(false);

                await using var reset = new SqlCommand(
                    """
                    ALTER DATABASE CURRENT SET QUERY_STORE CLEAR;
                    ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;
                    """,
                    connection
                );
                await reset.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            },
            ct => DisableAsync(connection, ct),
            cancellationToken
        );
    }

    /// <summary>
    /// Empties the connection's database's Query Store and turns it off. Does nothing when it is already off, so a
    /// teardown may call it whether or not the test turned it on.
    /// </summary>
    /// <param name="connection">An open connection to the captured database.</param>
    /// <param name="cancellationToken">
    /// Cancels the command. The command also stops after 30 seconds on its own, so a cleanup path can pass
    /// <see cref="CancellationToken.None"/> instead of a test token that may already be cancelled.
    /// </param>
    /// <exception cref="SqlException">The login may not alter the database, or the command ran past 30 seconds.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static Task DisableAsync(SqlConnection connection, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(connection);

        return DisableCoreAsync(
            async ct =>
            {
                await using var command = new SqlCommand(
                    """
                    IF EXISTS (SELECT 1 FROM sys.database_query_store_options WHERE desired_state <> 0)
                    BEGIN
                        ALTER DATABASE CURRENT SET QUERY_STORE CLEAR;
                        ALTER DATABASE CURRENT SET QUERY_STORE = OFF;
                    END;
                    """,
                    connection
                )
                {
                    CommandTimeout = _DisableCommandTimeoutSeconds,
                };

                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    internal static async Task DisableCoreAsync(
        Func<CancellationToken, Task> execute,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await execute(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (IsSqlClientCancellation(e, cancellationToken))
        {
            throw new OperationCanceledException("Turning the Query Store off was cancelled.", e, cancellationToken);
        }
    }

    /// <summary>
    /// Reads every captured statement whose text contains <paramref name="textContains"/>, one entry per plan, the most
    /// recently run first.
    /// </summary>
    /// <param name="connection">An open connection to the captured database.</param>
    /// <param name="textContains">
    /// A fragment the statement text must contain, compared under the database's collation; <see langword="null"/>
    /// reads every captured statement, the read itself included.
    /// </param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The captured statements with their plans.</returns>
    /// <remarks>
    /// <para>
    /// The read first flushes the store (<c>sys.sp_query_store_flush_db</c>). The Query Store records a statement it has
    /// not seen before in the background, so a read right after the statement ran can otherwise miss it.
    /// </para>
    /// <para>
    /// The Query Store keeps each statement of a batch as its own entry, so a batch of several statements comes back as
    /// several entries. A parameterized statement's text starts with the batch's parameter declarations, as in
    /// <c>(@Name nvarchar(128),@Id int)SELECT …</c>.
    /// </para>
    /// <para>
    /// A statement's text starts at its first keyword: a comment before it, such as a <c>/* marker */</c> that tags the
    /// test's own probes, is dropped. Put such a marker after the first keyword (<c>SELECT /* marker */ …</c>).
    /// </para>
    /// <para>
    /// The plan is the compiled showplan XML, without the actual row counts of a run. To read those, run the statement
    /// again under <c>SET STATISTICS XML ON</c>.
    /// </para>
    /// </remarks>
    /// <exception cref="SqlException">The login may not flush the store, or the read failed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static Task<IReadOnlyList<SqlServerQueryStorePlan>> ReadAsync(
        SqlConnection connection,
        string? textContains = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(connection);

        return ReadCoreAsync(
            async ct =>
            {
                await using var command = new SqlCommand(
                    """
                    EXEC sys.sp_query_store_flush_db;
                    SELECT queryText.query_sql_text, storedPlan.query_plan
                    FROM sys.query_store_query_text AS queryText
                    JOIN sys.query_store_query AS query ON query.query_text_id = queryText.query_text_id
                    JOIN sys.query_store_plan AS storedPlan ON storedPlan.query_id = query.query_id
                    WHERE storedPlan.query_plan IS NOT NULL
                      AND (@TextContains IS NULL OR CHARINDEX(@TextContains, queryText.query_sql_text) > 0)
                    ORDER BY storedPlan.last_execution_time DESC;
                    """,
                    connection
                );
                command.Parameters.Add(
                    new SqlParameter("@TextContains", SqlDbType.NVarChar, -1)
                    {
                        Value = (object?)textContains ?? DBNull.Value,
                    }
                );

                List<SqlServerQueryStorePlan> plans = [];
                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    plans.Add(new SqlServerQueryStorePlan(reader.GetString(0), reader.GetString(1)));
                }

                return plans;
            },
            cancellationToken
        );
    }

    internal static async Task<IReadOnlyList<SqlServerQueryStorePlan>> ReadCoreAsync(
        Func<CancellationToken, Task<IReadOnlyList<SqlServerQueryStorePlan>>> execute,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await execute(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (IsSqlClientCancellation(e, cancellationToken))
        {
            throw new OperationCanceledException("Reading the Query Store was cancelled.", e, cancellationToken);
        }
    }

    // SqlClient reports a mid-flight cancellation as either SqlException or InvalidOperationException
    // ("Operation cancelled by user."), depending on the TDS execution boundary where the cancel lands.
    // Gating on the caller's token ensures genuine invalid-state errors (such as a closed connection) still propagate.
    internal static bool IsSqlClientCancellation(Exception exception, CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested && exception is SqlException or InvalidOperationException;

    private static async Task _WaitUntilCapturingAsync(
        SqlConnection connection,
        TimeSpan readyTimeout,
        CancellationToken cancellationToken
    )
    {
        // One budget covers the probes, their reads, and the pauses between them, and cancels the SQL calls too.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(readyTimeout);

        try
        {
            while (true)
            {
                // RECOMPILE makes each try compile again, so a plan cached while the store was not yet recording cannot
                // stand in for a captured one.
                await using (var probe = new SqlCommand(_ReadyProbe, connection))
                {
                    await probe.ExecuteScalarAsync(budget.Token).ConfigureAwait(false);
                }

                if ((await ReadAsync(connection, _ReadyMarker, budget.Token).ConfigureAwait(false)).Count > 0)
                {
                    return;
                }

                // real-wait: the engine starts recording on its own schedule and raises nothing a caller could await.
                await Task.Delay(_ReadyPollInterval, budget.Token).ConfigureAwait(false);
            }
        }
        // A command the budget cancelled mid-flight fails with SqlException or InvalidOperationException rather than
        // OperationCanceledException, so the reason is read from the tokens, not from the exception type.
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && budget.IsCancellationRequested)
        {
            throw new TimeoutException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"The Query Store of database '{connection.Database}' recorded no statement within {readyTimeout.TotalSeconds:0.#}s of being turned on."
                ),
                exception
            );
        }
    }
}
