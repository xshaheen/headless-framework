// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Headless.Hosting.Schema;
using Headless.Messaging;
using Headless.Messaging.Storage.SqlServer;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;

namespace Tests;

/// <summary>
/// A database provisioned before binary key collations upgrades cleanly on both the primary storage and an additional
/// outbox, sets <c>Latin1_General_100_BIN2</c> on every key/filter column, keeps all dependent indexes, and stays
/// idempotent when rerun.
/// </summary>
[Collection<SqlServerTestFixture>]
public sealed class SqlServerBinaryKeyCollationUpgradeTests(SqlServerTestFixture fixture) : TestBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_upgrade_key_columns_to_binary_collation_and_remain_idempotent(bool outbox)
    {
        var schema = $"msg_bin2_{Guid.NewGuid():N}"[..24];
        var options = new SqlServerMessagingOptions { ConnectionString = fixture.ConnectionString };
        var latest = outbox
            ? SqlServerMessagingSchemaContribution.CreateOutbox(
                options,
                new MessagingStorageOptions { Schema = schema }
            )
            : TestMessagingSchema.Contribution(options, schema);
        var version = outbox
            ? SqlServerMessagingSchemaContribution.OutboxBinaryKeyCollationStepVersion
            : SqlServerMessagingSchemaContribution.BinaryKeyCollationStepVersion;
        var step = latest.Steps.Single(x => string.Equals(x.Version, version, StringComparison.Ordinal));
        SchemaStep[] priorSteps = [.. latest.Steps.TakeWhile(x => x != step)];
        var prior = new SchemaContribution(
            latest.Feature,
            latest.Dialect,
            latest.CreateConnection,
            latest.Schema,
            priorSteps,
            objects: latest.Objects
        );

        try
        {
            await new SchemaRunner([prior]).ApplyAsync(AbortToken);
            var indexesBefore = await _IndexesAsync(schema);

            // when: provisioning applies the binary-collation step
            var provisioned = await new SchemaRunner([latest]).ApplyAsync(AbortToken);

            // then: only the new step ran, indexes remain intact, and every target column uses Latin1_General_100_BIN2
            provisioned.Mismatches.Should().BeEmpty();
            provisioned.AppliedSteps.Should().Equal(new SchemaAppliedStep(schema, latest.Feature, step.Version));
            (await _IndexesAsync(schema)).Should().BeEquivalentTo(indexesBefore);

            var collations = await _TargetCollationsAsync(schema, outbox);
            collations.Should().NotBeEmpty();
            collations.Values.Should().AllBe("Latin1_General_100_BIN2");

            // when: the step SQL executes a second time
            await using (var connection = new SqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync(AbortToken);
                await connection.ExecuteAsync(step.Sql);
            }

            // then: indexes and collations are unchanged
            (await _IndexesAsync(schema)).Should().BeEquivalentTo(indexesBefore);
            (await _TargetCollationsAsync(schema, outbox)).Values.Should().AllBe("Latin1_General_100_BIN2");
        }
        finally
        {
            await using var cleanup = new SqlConnection(fixture.ConnectionString);
            await cleanup.OpenAsync(CancellationToken.None);
            await cleanup.ExecuteAsync(TestMessagingSchema.DropSql(schema));
        }
    }

    private async Task<IReadOnlyList<string>> _IndexesAsync(string schema)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        return
        [
            .. await connection.QueryAsync<string>(
                """
                SELECT OBJECT_NAME(i.object_id) + N'.' + i.name
                FROM sys.indexes i JOIN sys.tables t ON t.object_id = i.object_id
                WHERE t.schema_id = SCHEMA_ID(@Schema) AND i.name IS NOT NULL
                ORDER BY OBJECT_NAME(i.object_id), i.name;
                """,
                new { Schema = schema }
            ),
        ];
    }

    private async Task<Dictionary<string, string>> _TargetCollationsAsync(string schema, bool outbox)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        var rows = await connection.QueryAsync<(string Target, string Collation)>(
            """
            SELECT OBJECT_NAME(c.object_id) + N'.' + c.name AS Target, c.collation_name AS Collation
            FROM sys.columns c
            JOIN sys.tables t ON t.object_id = c.object_id
            WHERE t.schema_id = SCHEMA_ID(@Schema)
              AND (
                  (t.name = N'MessagingPublished' AND c.name IN (N'Version', N'Name', N'LeaseHolder', N'MessageId', N'FailureFingerprint'))
                  OR (@IncludeReceived = 1 AND t.name = N'MessagingReceived' AND c.name IN (N'Version', N'Name', N'LeaseHolder', N'MessageId', N'FailureFingerprint'))
              );
            """,
            new { Schema = schema, IncludeReceived = outbox ? 0 : 1 }
        );

        return rows.ToDictionary(static r => r.Target, static r => r.Collation, StringComparer.Ordinal);
    }
}
