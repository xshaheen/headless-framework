// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Benchmarks;

namespace Headless.Workload.Benchmarks;

/// <param name="Text">The statement, with its literals replaced by the server.</param>
/// <param name="Calls">How often it ran.</param>
/// <param name="Reads">The pages the server touched for it, cached or not: steady under background load, unlike time.</param>
/// <param name="Milliseconds">The server's own execution time.</param>
internal sealed record StatementCost(string Text, long Calls, long Reads, double Milliseconds);

/// <summary>
/// Reads what the server itself recorded for this run's database, so no statement a client-side hook would miss is
/// lost, and another run on the same server is not counted.
/// </summary>
internal static class ServerStatements
{
    public static Task PrepareAsync(BenchmarkDatabase database)
    {
        return database.Provider == BenchmarkEngine.PostgreSql
            ? WorkloadHistory.ExecuteAsync(database, "CREATE EXTENSION IF NOT EXISTS pg_stat_statements")
            : Task.CompletedTask;
    }

    public static Task ResetAsync(BenchmarkDatabase database)
    {
        return WorkloadHistory.ExecuteAsync(
            database,
            database.Provider == BenchmarkEngine.PostgreSql
                ? "SELECT pg_stat_statements_reset(0, (SELECT oid FROM pg_database WHERE datname = current_database()), 0)"
                : "ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE"
        );
    }

    public static async Task<IReadOnlyList<StatementCost>> ReadAsync(BenchmarkDatabase database)
    {
        var connection = database.CreateConnection();
        await using var _ = connection.ConfigureAwait(false);
        await connection.OpenAsync().ConfigureAwait(false);
        var command = connection.CreateCommand();
        await using var __ = command.ConfigureAwait(false);
#pragma warning disable CA2100 // False positive: both branches are constant text, chosen by an enum.
        command.CommandText =
            database.Provider == BenchmarkEngine.PostgreSql
                ? """
                    SELECT query, calls, shared_blks_hit + shared_blks_read, total_exec_time
                    FROM pg_stat_statements
                    WHERE dbid = (SELECT oid FROM pg_database WHERE datname = current_database())
                      AND query NOT LIKE '%pg_stat_statements%'
                    ORDER BY calls DESC
                    """
                : """
                    SELECT SUBSTRING(t.text, s.statement_start_offset / 2 + 1,
                             (CASE s.statement_end_offset WHEN -1 THEN DATALENGTH(t.text) ELSE s.statement_end_offset END
                               - s.statement_start_offset) / 2 + 1),
                           s.execution_count, s.total_logical_reads, s.total_elapsed_time / 1000.0
                    FROM sys.dm_exec_query_stats AS s
                    CROSS APPLY sys.dm_exec_sql_text(s.sql_handle) AS t
                    CROSS APPLY sys.dm_exec_plan_attributes(s.plan_handle) AS a
                    WHERE a.attribute = 'dbid' AND CONVERT(int, a.value) = DB_ID()
                      AND t.text NOT LIKE '%dm_exec_query_stats%'
                    ORDER BY s.execution_count DESC
                    """;
#pragma warning restore CA2100

        var costs = new List<StatementCost>();
        var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        await using var ___ = reader.ConfigureAwait(false);

        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            var text = string.Join(
                ' ',
                reader.GetString(0).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            );
            costs.Add(
                new StatementCost(
                    text,
                    reader.GetInt64(1),
                    reader.GetInt64(2),
                    Convert.ToDouble(reader.GetValue(3), CultureInfo.InvariantCulture)
                )
            );
        }

        return costs;
    }
}
