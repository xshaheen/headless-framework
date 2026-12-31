// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Headless.Hosting.Schema;
using Headless.Messaging.Storage.PostgreSql;
using Headless.Sql.PostgreSql;
using Headless.Testing.Tests;
using Npgsql;

namespace Tests;

/// <summary>
/// A database a released build provisioned: 0.64.0 shipped the pickup-index step with the sequence index led by the
/// consumer, and 0.65.0 through 0.68.0 shipped the same step edited to lead it with the version. Both verify, and
/// provisioning leaves the version-led index on both.
/// </summary>
[Collection<PostgreSqlTestFixture>]
public sealed class PostgreSqlSequenceIndexUpgradeTests(PostgreSqlTestFixture fixture) : TestBase
{
    [Theory]
    [InlineData("0.64.0")]
    [InlineData("0.65.0")]
    public async Task should_verify_and_provision_a_database_a_released_build_provisioned(string release)
    {
        // given: a database at the steps the release shipped
        var schema = $"msg_seq_{Guid.NewGuid():N}"[..24];
        var current = TestMessagingSchema.Contribution(
            new PostgreSqlMessagingOptions { ConnectionString = fixture.ConnectionString },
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
                    PostgreSqlMessagingSchemaContribution.SequenceIndexStepVersion,
                    PostgreSqlMessagingSchemaContribution.TrimIndexesStepVersion,
                    PostgreSqlMessagingSchemaContribution.ContentSearchRemovalStepVersion,
                    PostgreSqlMessagingSchemaContribution.RetryPickupStepVersion,
                    PostgreSqlMessagingSchemaContribution.KeyParkingStepVersion
                );
            provisioned.Mismatches.Should().BeEmpty();
            provisioned
                .AppliedSteps.Should()
                .Equal(
                    new SchemaAppliedStep(
                        schema,
                        PostgreSqlMessagingSchemaContribution.Feature,
                        PostgreSqlMessagingSchemaContribution.SequenceIndexStepVersion
                    ),
                    new SchemaAppliedStep(
                        schema,
                        PostgreSqlMessagingSchemaContribution.Feature,
                        PostgreSqlMessagingSchemaContribution.TrimIndexesStepVersion
                    ),
                    new SchemaAppliedStep(
                        schema,
                        PostgreSqlMessagingSchemaContribution.Feature,
                        PostgreSqlMessagingSchemaContribution.ContentSearchRemovalStepVersion
                    ),
                    new SchemaAppliedStep(
                        schema,
                        PostgreSqlMessagingSchemaContribution.Feature,
                        PostgreSqlMessagingSchemaContribution.RetryPickupStepVersion
                    ),
                    new SchemaAppliedStep(
                        schema,
                        PostgreSqlMessagingSchemaContribution.Feature,
                        PostgreSqlMessagingSchemaContribution.KeyParkingStepVersion
                    )
                );
            after.Should().BeEmpty();
            (await _SequenceIndexColumnsAsync(schema))
                .Should()
                .Equal("version", "consumer_identity", "sequence_key", "sequence_no");
        }
        finally
        {
            await using var cleanup = new NpgsqlConnection(fixture.ConnectionString);
            await cleanup.OpenAsync(AbortToken);
            await cleanup.ExecuteAsync($"""DROP SCHEMA IF EXISTS "{schema}" CASCADE;""");
        }
    }

    [Fact]
    public async Task should_rerun_the_sequence_index_step_without_rebuilding_a_version_led_index()
    {
        // given: a fully provisioned database
        var schema = $"msg_seq_{Guid.NewGuid():N}"[..24];
        var current = TestMessagingSchema.Contribution(
            new PostgreSqlMessagingOptions { ConnectionString = fixture.ConnectionString },
            schema
        );

        try
        {
            await new SchemaRunner([current]).ApplyAsync(AbortToken);
            var indexBefore = await _SequenceIndexIdentityAsync(schema);
            var step = current.Steps.Single(s =>
                string.Equals(
                    s.Version,
                    PostgreSqlMessagingSchemaContribution.SequenceIndexStepVersion,
                    StringComparison.Ordinal
                )
            );

            // when: the step runs again, as the runner does after absorbing a concurrent-DDL race
            await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync(AbortToken);
                await connection.ExecuteAsync(step.Sql);
            }

            // then: the index the first run built is the one still there
            (await _SequenceIndexIdentityAsync(schema)).Should().Be(indexBefore);
        }
        finally
        {
            await using var cleanup = new NpgsqlConnection(fixture.ConnectionString);
            await cleanup.OpenAsync(AbortToken);
            await cleanup.ExecuteAsync($"""DROP SCHEMA IF EXISTS "{schema}" CASCADE;""");
        }
    }

    // The contribution as the release built it: no sequence-index step or later one, and, from 0.65.0, the pickup-index step with
    // the version-led sequence index it shipped in place of the 0.64.0 one.
    private static SchemaContribution _Shipped(SchemaContribution current, string release)
    {
        var steps = current
            .Steps.TakeWhile(static s =>
                !string.Equals(
                    s.Version,
                    PostgreSqlMessagingSchemaContribution.SequenceIndexStepVersion,
                    StringComparison.Ordinal
                )
            )
            .ToList();

        if (!string.Equals(release, "0.64.0", StringComparison.Ordinal))
        {
            var index = steps.FindIndex(static s =>
                string.Equals(
                    s.Version,
                    PostgreSqlMessagingSchemaContribution.PickupIndexesStepVersion,
                    StringComparison.Ordinal
                )
            );
            var restored = steps[index];
            var edited = restored.Sql.Replace(
                """("consumer_identity","sequence_key","sequence_no") INCLUDE""",
                """("version","consumer_identity","sequence_key","sequence_no") INCLUDE""",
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
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        return
        [
            .. await connection.QueryAsync<string>(
                """
                SELECT a.attname
                FROM pg_index i
                JOIN pg_class c ON c.oid = i.indexrelid
                JOIN pg_namespace n ON n.oid = c.relnamespace
                JOIN unnest(i.indkey) WITH ORDINALITY AS k(attnum, ord) ON true
                JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = k.attnum
                WHERE n.nspname = @Schema AND c.relname = 'idx_messaging_received_sequence' AND k.ord <= i.indnkeyatts
                ORDER BY k.ord;
                """,
                new { Schema = schema }
            ),
        ];
    }

    private async Task<uint> _SequenceIndexIdentityAsync(string schema)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        return await connection.ExecuteScalarAsync<uint>(
            """
            SELECT c.oid FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = @Schema AND c.relname = 'idx_messaging_received_sequence';
            """,
            new { Schema = schema }
        );
    }
}
