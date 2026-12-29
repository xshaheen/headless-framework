// Copyright (c) Mahmoud Shaheen. All rights reserved.

using AwesomeAssertions;
using Headless.Fencing;
using Headless.Hosting;
using Headless.Hosting.Schema;
using Headless.Tabular;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Tests;

[Collection<PostgreSqlTabularFixture>]
public sealed class PostgreSqlTabularConformanceTests(PostgreSqlTabularFixture fixture)
    : TabularImportConformanceTests<PostgreSqlTabularFixture>(fixture)
{
    [Fact]
    public async Task should_use_filtered_retention_index_in_postgresql_query_plan()
    {
        var services = new ServiceCollection();
        services.AddHeadlessTabularImports(tabular => Fixture.ConfigureTabular(tabular));
        await using var sp = services.BuildServiceProvider();
        await new SchemaRunner(sp.GetServices<SchemaContribution>()).ApplyAsync(AbortToken);

        await using var connection = (NpgsqlConnection)Fixture.CreateConnection();
        await connection.OpenAsync(AbortToken);

        await using var disableSeqScan = new NpgsqlCommand("SET enable_seqscan = off;", connection);
        await disableSeqScan.ExecuteNonQueryAsync(AbortToken);

        var table = $"\"{HeadlessStorageDefaults.Schema}\".tabular_import_runs";
        var completed = (short)TabularImportStatus.Completed;
        var failed = (short)TabularImportStatus.Failed;
        var expired = (short)TabularImportStatus.Expired;
        var cancelled = (short)TabularImportStatus.Cancelled;
        var active = (short)RowLeaseState.Active;

        await using var explain = new NpgsqlCommand(
            $"""
            EXPLAIN (FORMAT JSON)
            SELECT tenant_id, import_id, blob_container, blob_path, blob_deleted, updated_at
            FROM {table}
            WHERE status IN ({completed}, {failed}, {expired}, {cancelled})
              AND lease_state <> {active}
              AND updated_at <= clock_timestamp() - interval '7 days'
            ORDER BY updated_at ASC, tenant_id ASC, import_id ASC
            LIMIT 100;
            """,
            connection
        );

        var planJson = (string)(await explain.ExecuteScalarAsync(AbortToken))!;
        planJson.Should().Contain("ix_tabular_import_runs_retention");
    }

    [Fact]
    public async Task should_reapply_step_four_ddl_idempotently()
    {
        var services = new ServiceCollection();
        services.AddHeadlessTabularImports(tabular => Fixture.ConfigureTabular(tabular));
        await using var sp = services.BuildServiceProvider();

        var contributions = sp.GetServices<SchemaContribution>().ToArray();
        await new SchemaRunner(contributions).ApplyAsync(AbortToken);

        var step4 = contributions
            .SelectMany(static c => c.Steps)
            .Single(static s => string.Equals(s.Version, "4", StringComparison.Ordinal));

        await using var connection = (NpgsqlConnection)Fixture.CreateConnection();
        await connection.OpenAsync(AbortToken);
        await using var cmd = new NpgsqlCommand(step4.Sql, connection);

        var act = () => cmd.ExecuteNonQueryAsync(AbortToken);
        await act.Should().NotThrowAsync();
    }
}
