// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Headless.Hosting.Schema;
using Headless.Messaging;
using Headless.Messaging.Storage.PostgreSql;
using Headless.Testing.Tests;
using Npgsql;

namespace Tests;

/// <summary>
/// A database a released build provisioned carries trigram indexes on the message content. Provisioning drops them
/// once, so an index a DBA creates by hand afterwards stays.
/// </summary>
[Collection<PostgreSqlTestFixture>]
public sealed class PostgreSqlContentSearchRemovalTests(PostgreSqlTestFixture fixture) : TestBase
{
    private const string _PublishedIndex = "idx_messaging_published_content_trgm";
    private const string _ReceivedIndex = "idx_messaging_received_content_trgm";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_drop_the_content_indexes_once(bool outbox)
    {
        // given: a database at the steps the last release shipped, with its content indexes
        var schema = $"msg_trgm_{Guid.NewGuid():N}"[..24];
        var latest = _Contribution(schema, outbox);
        var removal = outbox
            ? PostgreSqlMessagingSchemaContribution.OutboxContentSearchRemovalStepVersion
            : PostgreSqlMessagingSchemaContribution.ContentSearchRemovalStepVersion;
        var step = latest.Steps.Single(x => string.Equals(x.Version, removal, StringComparison.Ordinal));
        SchemaStep[] shippedSteps = [.. latest.Steps.TakeWhile(x => x != step)];
        var shipped = _WithSteps(latest, shippedSteps);
        var current = _WithSteps(latest, [.. shippedSteps, step]);

        try
        {
            await new SchemaRunner([shipped]).ApplyAsync(AbortToken);
            (await _ContentIndexesAsync(schema))
                .Should()
                .Equal(outbox ? [_PublishedIndex] : [_PublishedIndex, _ReceivedIndex]);
            var runner = new SchemaRunner([current]);

            // when: provisioning runs
            var provisioned = await runner.ApplyAsync(AbortToken);

            // then: the removal step alone ran, and no content index is left
            provisioned.Mismatches.Should().BeEmpty();
            provisioned.AppliedSteps.Should().Equal(new SchemaAppliedStep(schema, current.Feature, removal));
            (await _ContentIndexesAsync(schema)).Should().BeEmpty();

            // when: a DBA creates one by hand, and provisioning runs again
            await _ExecuteAsync(
                $"""CREATE INDEX "{_PublishedIndex}" ON "{schema}"."messaging_published" USING gin ("content" gin_trgm_ops);"""
            );
            var again = await runner.ApplyAsync(AbortToken);

            // then
            again.Mismatches.Should().BeEmpty();
            again.AppliedSteps.Should().BeEmpty();
            (await _ContentIndexesAsync(schema)).Should().Equal(_PublishedIndex);
        }
        finally
        {
            await _ExecuteAsync($"""DROP SCHEMA IF EXISTS "{schema}" CASCADE;""");
        }
    }

    private static SchemaContribution _WithSteps(SchemaContribution contribution, SchemaStep[] steps) =>
        new(
            contribution.Feature,
            contribution.Dialect,
            contribution.CreateConnection,
            contribution.Schema,
            steps,
            objects: contribution.Objects
        );

    private SchemaContribution _Contribution(string schema, bool outbox)
    {
        var options = new PostgreSqlMessagingOptions { ConnectionString = fixture.ConnectionString };

        return outbox
            ? PostgreSqlMessagingSchemaContribution.CreateOutbox(
                options,
                new MessagingStorageOptions { Schema = schema }
            )
            : TestMessagingSchema.Contribution(options, schema);
    }

    private async Task<IReadOnlyList<string>> _ContentIndexesAsync(string schema)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        return
        [
            .. await connection.QueryAsync<string>(
                """
                SELECT indexname FROM pg_indexes
                WHERE schemaname = @Schema AND indexname LIKE 'idx_%_content_trgm'
                ORDER BY indexname;
                """,
                new { Schema = schema }
            ),
        ];
    }

    private async Task _ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await connection.ExecuteAsync(sql);
    }
}
