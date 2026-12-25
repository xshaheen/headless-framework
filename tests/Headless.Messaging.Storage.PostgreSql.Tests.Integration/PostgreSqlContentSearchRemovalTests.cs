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
        var current = _Contribution(schema, outbox);
        var shipped = new SchemaContribution(
            current.Feature,
            current.Dialect,
            current.CreateConnection,
            current.Schema,
            [.. current.Steps.SkipLast(1)],
            objects: current.Objects
        );
        var removal = current.Steps[^1].Version;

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

    private SchemaContribution _Contribution(string schema, bool outbox)
    {
        var options = new PostgreSqlOptions { ConnectionString = fixture.ConnectionString };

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
