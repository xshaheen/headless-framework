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
    [InlineData(false, 512)]
    [InlineData(true, 512)]
    [InlineData(false, 850)]
    public async Task should_upgrade_key_columns_to_binary_collation_and_remain_idempotent(
        bool outbox,
        int leaseHolderMaxLength
    )
    {
        var schema = $"msg_bin2_{Guid.NewGuid():N}"[..24];
        var options = new SqlServerMessagingOptions
        {
            ConnectionString = fixture.ConnectionString,
            LeaseHolderMaxLength = leaseHolderMaxLength,
        };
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
        // Later steps add indexes and columns of their own, so the comparison stops at this one.
        var upgraded = new SchemaContribution(
            latest.Feature,
            latest.Dialect,
            latest.CreateConnection,
            latest.Schema,
            [.. priorSteps, step],
            objects: latest.Objects
        );

        try
        {
            await new SchemaRunner([prior]).ApplyAsync(AbortToken);
            var seededLeaseHolder = new string('h', leaseHolderMaxLength);
            await _SeedPopulatedRowsAsync(schema, outbox, seededLeaseHolder);
            var indexesBefore = await _IndexDefinitionsAsync(schema);
            var columnsBefore = await _TargetColumnsAsync(schema, outbox);

            // when: provisioning applies the binary-collation step on populated tables
            var provisioned = await new SchemaRunner([upgraded]).ApplyAsync(AbortToken);

            // then: only the new step ran, index definitions and column metadata remain intact, seeded wide
            // LeaseHolder values survive without truncation, and every target column uses Latin1_General_100_BIN2
            provisioned.Mismatches.Should().BeEmpty();
            provisioned.AppliedSteps.Should().Equal(new SchemaAppliedStep(schema, latest.Feature, step.Version));
            (await _IndexDefinitionsAsync(schema)).Should().BeEquivalentTo(indexesBefore);
            (await _ReadSeededLeaseHoldersAsync(schema, outbox)).Should().AllBe(seededLeaseHolder);

            var columnsAfter = await _TargetColumnsAsync(schema, outbox);
            columnsAfter.Should().NotBeEmpty();
            columnsAfter.Values.Select(static c => c.Collation).Should().AllBe("Latin1_General_100_BIN2");
            columnsAfter
                .ToDictionary(static kv => kv.Key, static kv => (kv.Value.MaxLength, kv.Value.IsNullable))
                .Should()
                .BeEquivalentTo(
                    columnsBefore.ToDictionary(
                        static kv => kv.Key,
                        static kv => (kv.Value.MaxLength, kv.Value.IsNullable)
                    )
                );

            // when: the step SQL executes a second time
            await using (var connection = new SqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync(AbortToken);
                await connection.ExecuteAsync(step.Sql);
            }

            // then: index definitions, seeded data, and collations are unchanged
            (await _IndexDefinitionsAsync(schema)).Should().BeEquivalentTo(indexesBefore);
            (await _ReadSeededLeaseHoldersAsync(schema, outbox)).Should().AllBe(seededLeaseHolder);
            (await _TargetColumnsAsync(schema, outbox))
                .Values.Select(static c => c.Collation)
                .Should()
                .AllBe("Latin1_General_100_BIN2");
        }
        finally
        {
            await using var cleanup = new SqlConnection(fixture.ConnectionString);
            await cleanup.OpenAsync(CancellationToken.None);
            await cleanup.ExecuteAsync(TestMessagingSchema.DropSql(schema));
        }
    }

    private async Task _SeedPopulatedRowsAsync(string schema, bool outbox, string leaseHolder)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        await connection.ExecuteAsync(
            $$"""
            INSERT INTO [{{schema}}].[MessagingPublished] (
                [Id], [Version], [Name], [Content], [IntentType], [Retries], [Added], [ExpiresAt], [StatusName],
                [LeaseHolder], [MessageId], [FailureFingerprint]
            )
            VALUES (
                NEWID(), N'v1', N'orders.placed', N'{}', 0, 0, TODATETIMEOFFSET(SYSUTCDATETIME(), 0),
                TODATETIMEOFFSET(DATEADD(HOUR, 1, SYSUTCDATETIME()), 0), N'Failed', @LeaseHolder, N'msg-a', N'fp-a'
            );
            """,
            new { LeaseHolder = leaseHolder }
        );

        if (!outbox)
        {
            await connection.ExecuteAsync(
                $$"""
                INSERT INTO [{{schema}}].[MessagingReceived] (
                    [Id], [Version], [Name], [Content], [IntentType], [Retries], [Added], [ExpiresAt], [StatusName],
                    [LeaseHolder], [MessageId], [FailureFingerprint], [ConsumerIdentity], [ConsumerIdentityHash]
                )
                VALUES (
                    NEWID(), N'v1', N'orders.placed', N'{}', 0, 0, TODATETIMEOFFSET(SYSUTCDATETIME(), 0),
                    TODATETIMEOFFSET(DATEADD(HOUR, 1, SYSUTCDATETIME()), 0), N'Failed', @LeaseHolder, N'msg-a',
                    N'fp-a', N'orders.group', HASHBYTES('SHA2_256', N'orders.group')
                );
                """,
                new { LeaseHolder = leaseHolder }
            );
        }
    }

    private async Task<IReadOnlyList<string>> _ReadSeededLeaseHoldersAsync(string schema, bool outbox)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        List<string> holders =
        [
            .. await connection.QueryAsync<string>(
                $"SELECT [LeaseHolder] FROM [{schema}].[MessagingPublished] WHERE [MessageId] = N'msg-a';"
            ),
        ];

        if (!outbox)
        {
            holders.AddRange(
                await connection.QueryAsync<string>(
                    $"SELECT [LeaseHolder] FROM [{schema}].[MessagingReceived] WHERE [MessageId] = N'msg-a';"
                )
            );
        }

        return holders;
    }

    private async Task<IReadOnlyList<string>> _IndexDefinitionsAsync(string schema)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        return
        [
            .. await connection.QueryAsync<string>(
                """
                SELECT
                    OBJECT_NAME(i.object_id) + N'.' + i.name
                    + N'|' + CAST(i.is_unique AS NVARCHAR(1))
                    + N'|' + COALESCE(i.filter_definition, N'')
                    + N'|' + COALESCE(
                        (
                            SELECT STRING_AGG(
                                CAST(ic.is_included_column AS NVARCHAR(1))
                                + N':' + COL_NAME(ic.object_id, ic.column_id)
                                + N':' + CAST(ic.is_descending_key AS NVARCHAR(1)),
                                N','
                            ) WITHIN GROUP (ORDER BY ic.is_included_column, ic.key_ordinal, ic.index_column_id)
                            FROM sys.index_columns ic
                            WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id
                        ),
                        N''
                    )
                FROM sys.indexes i JOIN sys.tables t ON t.object_id = i.object_id
                WHERE t.schema_id = SCHEMA_ID(@Schema) AND i.name IS NOT NULL
                ORDER BY OBJECT_NAME(i.object_id), i.name;
                """,
                new { Schema = schema }
            ),
        ];
    }

    private async Task<Dictionary<string, (string Collation, short MaxLength, bool IsNullable)>> _TargetColumnsAsync(
        string schema,
        bool outbox
    )
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        var rows = await connection.QueryAsync<(string Target, string Collation, short MaxLength, bool IsNullable)>(
            """
            SELECT
                OBJECT_NAME(c.object_id) + N'.' + c.name AS Target,
                c.collation_name AS Collation,
                c.max_length AS MaxLength,
                c.is_nullable AS IsNullable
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

        return rows.ToDictionary(
            static r => r.Target,
            static r => (r.Collation, r.MaxLength, r.IsNullable),
            StringComparer.Ordinal
        );
    }
}
