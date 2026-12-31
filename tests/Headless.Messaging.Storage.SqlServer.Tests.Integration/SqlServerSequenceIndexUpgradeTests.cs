// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Headless.Hosting.Schema;
using Headless.Messaging.Storage.SqlServer;
using Headless.Sql.SqlServer;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;

namespace Tests;

/// <summary>
/// A database a released build provisioned: 0.64.0 shipped the table step with the sequence index led by the
/// consumer, and 0.65.0 through 0.68.0 shipped the same step edited to lead it with the version. Both verify, and
/// provisioning leaves the version-led index on both.
/// </summary>
[Collection<SqlServerTestFixture>]
public sealed class SqlServerSequenceIndexUpgradeTests(SqlServerTestFixture fixture) : TestBase
{
    [Theory]
    [InlineData("0.64.0")]
    [InlineData("0.65.0")]
    public async Task should_verify_and_provision_a_database_a_released_build_provisioned(string release)
    {
        // given: a database at the steps the release shipped
        var schema = $"msg_seq_{Guid.NewGuid():N}"[..24];
        var current = TestMessagingSchema.Contribution(
            new SqlServerMessagingOptions { ConnectionString = fixture.ConnectionString },
            schema
        );
        var shipped = _Shipped(current, release);

        try
        {
            await new SchemaRunner([shipped]).ApplyAsync(AbortToken);
            var runner = new SchemaRunner([current]);

            // when
            var before = await runner.VerifyAsync(AbortToken);
            var provisioned = await runner.ApplyAsync(AbortToken);
            var after = await runner.RunAsync(SchemaRunnerMode.Verify, AbortToken);

            // then: the release's history holds no changed step, provisioning adds the later steps alone, and the
            // index leads with the version
            before.Should().OnlyContain(static m => m.Kind == SchemaMismatchKind.Missing);
            before
                .Select(static m => m.Version)
                .Should()
                .Equal(
                    SqlServerMessagingSchemaContribution.SequenceIndexStepVersion,
                    SqlServerMessagingSchemaContribution.TrimIndexesStepVersion,
                    SqlServerMessagingSchemaContribution.RetryPickupStepVersion,
                    SqlServerMessagingSchemaContribution.BinaryKeyCollationStepVersion,
                    SqlServerMessagingSchemaContribution.KeyParkingStepVersion
                );
            provisioned.Mismatches.Should().BeEmpty();
            provisioned
                .AppliedSteps.Should()
                .Equal(
                    new SchemaAppliedStep(
                        schema,
                        SqlServerMessagingSchemaContribution.Feature,
                        SqlServerMessagingSchemaContribution.SequenceIndexStepVersion
                    ),
                    new SchemaAppliedStep(
                        schema,
                        SqlServerMessagingSchemaContribution.Feature,
                        SqlServerMessagingSchemaContribution.TrimIndexesStepVersion
                    ),
                    new SchemaAppliedStep(
                        schema,
                        SqlServerMessagingSchemaContribution.Feature,
                        SqlServerMessagingSchemaContribution.RetryPickupStepVersion
                    ),
                    new SchemaAppliedStep(
                        schema,
                        SqlServerMessagingSchemaContribution.Feature,
                        SqlServerMessagingSchemaContribution.BinaryKeyCollationStepVersion
                    ),
                    new SchemaAppliedStep(
                        schema,
                        SqlServerMessagingSchemaContribution.Feature,
                        SqlServerMessagingSchemaContribution.KeyParkingStepVersion
                    )
                );
            after.Should().BeEmpty();
            (await _SequenceIndexColumnsAsync(schema))
                .Should()
                .Equal("Version", "ConsumerIdentity", "SequenceKey", "SequenceNo");
        }
        finally
        {
            await using var cleanup = new SqlConnection(fixture.ConnectionString);
            await cleanup.OpenAsync(AbortToken);
            await cleanup.ExecuteAsync(TestMessagingSchema.DropSql(schema));
        }
    }

    [Fact]
    public async Task should_rerun_the_sequence_index_step_without_rebuilding_a_version_led_index()
    {
        // given: a fully provisioned database
        var schema = $"msg_seq_{Guid.NewGuid():N}"[..24];
        var current = TestMessagingSchema.Contribution(
            new SqlServerMessagingOptions { ConnectionString = fixture.ConnectionString },
            schema
        );

        try
        {
            await new SchemaRunner([current]).ApplyAsync(AbortToken);
            var indexBefore = await _SequenceIndexIdentityAsync(schema);
            var step = current.Steps.Single(s =>
                string.Equals(
                    s.Version,
                    SqlServerMessagingSchemaContribution.SequenceIndexStepVersion,
                    StringComparison.Ordinal
                )
            );

            // when: the step runs again, as the runner does after absorbing a concurrent-DDL race
            await using (var connection = new SqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync(AbortToken);
                await connection.ExecuteAsync(step.Sql);
            }

            // then: the index the first run built is the one still there
            (await _SequenceIndexIdentityAsync(schema)).Should().Be(indexBefore);
        }
        finally
        {
            await using var cleanup = new SqlConnection(fixture.ConnectionString);
            await cleanup.OpenAsync(AbortToken);
            await cleanup.ExecuteAsync(TestMessagingSchema.DropSql(schema));
        }
    }

    // The contribution as the release built it: no sequence-index step or later one, and, from 0.65.0, the table step with the
    // version-led sequence index it shipped in place of the 0.64.0 one.
    private static SchemaContribution _Shipped(SchemaContribution current, string release)
    {
        var steps = current
            .Steps.TakeWhile(static s =>
                !string.Equals(
                    s.Version,
                    SqlServerMessagingSchemaContribution.SequenceIndexStepVersion,
                    StringComparison.Ordinal
                )
            )
            .ToList();

        if (!string.Equals(release, "0.64.0", StringComparison.Ordinal))
        {
            var index = steps.FindIndex(static s =>
                string.Equals(
                    s.Version,
                    SqlServerMessagingSchemaContribution.TablesStepVersion,
                    StringComparison.Ordinal
                )
            );
            var restored = steps[index];
            var edited = restored.Sql.Replace(
                "([ConsumerIdentity] ASC,[SequenceKey] ASC,[SequenceNo] ASC) INCLUDE",
                "([Version] ASC,[ConsumerIdentity] ASC,[SequenceKey] ASC,[SequenceNo] ASC) INCLUDE",
                StringComparison.Ordinal
            );
            edited.Should().NotBe(restored.Sql);
            restored.SupersededChecksums.Should().Contain(SchemaRunnerChecksum.ForSql(edited));
            steps[index] = new SchemaStep(restored.Version, restored.Description, edited);
        }

        return new SchemaContribution(
            current.Feature,
            current.Dialect,
            current.CreateConnection,
            current.Schema,
            steps,
            objects: current.Objects
        );
    }

    private async Task<IReadOnlyList<string>> _SequenceIndexColumnsAsync(string schema)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        return
        [
            .. await connection.QueryAsync<string>(
                """
                SELECT c.name
                FROM sys.indexes i
                JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal > 0
                JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                WHERE i.name = N'IX_MessagingReceived_Sequence' AND i.object_id = OBJECT_ID(QUOTENAME(@Schema) + N'.MessagingReceived')
                ORDER BY ic.key_ordinal;
                """,
                new { Schema = schema }
            ),
        ];
    }

    // A rebuilt index gets new storage, so its heap-or-B-tree id tells it apart from the one it replaced.
    private async Task<long> _SequenceIndexIdentityAsync(string schema)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        return await connection.ExecuteScalarAsync<long>(
            """
            SELECT p.hobt_id
            FROM sys.indexes i
            JOIN sys.partitions p ON p.object_id = i.object_id AND p.index_id = i.index_id
            WHERE i.name = N'IX_MessagingReceived_Sequence' AND i.object_id = OBJECT_ID(QUOTENAME(@Schema) + N'.MessagingReceived');
            """,
            new { Schema = schema }
        );
    }
}
