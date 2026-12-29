// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Testing.Tests;
using Npgsql;

namespace Tests;

/// <summary>Checks that a table kept from one test to the next looks new to PostgreSQL's planner.</summary>
[Collection<PostgreSqlJobsSchedulingCollection>]
public sealed class PostgreSqlKeptJobsSchemaTests(PostgreSqlJobsCoordinationFixture fixture) : TestBase
{
    [Fact]
    public async Task a_kept_table_starts_the_next_host_without_the_pages_of_its_old_rows()
    {
        var ct = AbortToken;
        long table;
        await using (await fixture.StartHostAsync("pg-kept-first", ct))
        {
            await fixture.SeedTimeJobAsync(Guid.NewGuid(), "kept-row", (int)JobStatus.Idle, ownerId: null, ct);
            (table, var pagesInUse) = await _ReadTimeJobsTableAsync(ct);
            pagesInUse.Should().BePositive();
        }

        await using var next = await fixture.StartHostAsync("pg-kept-next", ct);

        var (keptTable, pages) = await _ReadTimeJobsTableAsync(ct);
        keptTable.Should().Be(table, "the second host must start on the kept table, not on a rebuilt one");
        pages.Should().Be(0);
    }

    private async Task<(long Table, long Pages)> _ReadTimeJobsTableAsync(CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(
            """
            SELECT oid::bigint, pg_relation_size(oid) / current_setting('block_size')::bigint
            FROM pg_class WHERE oid = 'headless.time_jobs'::regclass;
            """,
            connection
        );
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);

        return (reader.GetInt64(0), reader.GetInt64(1));
    }
}
