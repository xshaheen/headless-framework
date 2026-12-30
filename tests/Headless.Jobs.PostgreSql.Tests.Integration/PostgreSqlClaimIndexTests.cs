// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Text;

namespace Tests;

/// <summary>Runs the claimable-index plan suite against PostgreSQL.</summary>
[Collection<PostgreSqlJobsKeyedCollection>]
public sealed class PostgreSqlClaimIndexTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsClaimIndexConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture)
{
    [Fact]
    public async Task due_time_index_keeps_status_as_its_trailing_column()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync("pg-due-index", start: false, cancellationToken: ct);

        var columns = await Fixture.QueryRowsAsync(
            """
            SELECT a.attname
            FROM pg_index AS ix
            INNER JOIN pg_class AS ic ON ic.oid = ix.indexrelid
            INNER JOIN pg_namespace AS ns ON ns.oid = ic.relnamespace
            INNER JOIN LATERAL unnest(ix.indkey) WITH ORDINALITY AS k(attnum, ord) ON TRUE
            INNER JOIN pg_attribute AS a ON a.attrelid = ix.indrelid AND a.attnum = k.attnum
            WHERE ns.nspname = 'headless'
              AND ic.relname = 'ix_time_jobs_scheduled_at_id'
            ORDER BY k.ord;
            """,
            static (reader, _) => Task.FromResult(reader.GetString(0)),
            ct
        );

        columns.Should().Equal("scheduled_at", "id", "status");
    }

    protected override bool Sorts(string plan) => plan.Contains("Sort", StringComparison.Ordinal);

    protected override bool ScansTable(string plan) => plan.Contains("Seq Scan", StringComparison.Ordinal);

    // The last-run read takes every finished occurrence. At the few thousand rows a test seeds, PostgreSQL sorts them in
    // memory more cheaply than it reads the index; the index wins once the sort spills to disk, which a test-sized table
    // never reaches. Ruling out the sequential scan checks the index serves the read's order without a sort.
    protected override async Task PreferIndexAsync(DbConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SET enable_seqscan = off;";
        await command.ExecuteNonQueryAsync(ct);
    }

    protected override async Task AnalyzeAsync(DbConnection connection, string qualifiedTable, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"ANALYZE {qualifiedTable};";
        await command.ExecuteNonQueryAsync(ct);
    }

    protected override async Task<string> ExplainAsync(DbCommand command, CancellationToken ct)
    {
        command.CommandText = "EXPLAIN " + command.CommandText;
        await using var reader = await command.ExecuteReaderAsync(ct);
        var plan = new StringBuilder();
        while (await reader.ReadAsync(ct))
        {
            plan.AppendLine(reader.GetString(0));
        }

        return plan.ToString();
    }
}
