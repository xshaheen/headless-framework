// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Headless.Hosting.Schema;
using Headless.Messaging;
using Headless.Messaging.Storage.PostgreSql;
using Headless.Testing.Tests;
using Npgsql;

namespace Tests;

/// <summary>
/// A database a released build provisioned carries wider status and expiry indexes, and some no query needs.
/// Provisioning replaces them with the trimmed set, on the primary storage and on an additional outbox.
/// </summary>
[Collection<PostgreSqlTestFixture>]
public sealed class PostgreSqlTrimIndexesTests(PostgreSqlTestFixture fixture) : TestBase
{
    private static readonly string[] _Replaced =
    [
        "status_name_added",
        "added_id",
        "expires_at_status_name",
        "version_expires_at_status_name",
    ];

    private static readonly string[] _Replacements = ["unsucceeded", "added_status", "expired"];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_replace_the_indexes_a_released_build_created(bool outbox)
    {
        // given: a database at the steps the last release shipped
        var schema = $"msg_trim_{Guid.NewGuid():N}"[..24];
        var latest = _Contribution(schema, outbox);
        var version = outbox
            ? PostgreSqlMessagingSchemaContribution.OutboxTrimIndexesStepVersion
            : PostgreSqlMessagingSchemaContribution.TrimIndexesStepVersion;
        var step = latest.Steps.Single(x => string.Equals(x.Version, version, StringComparison.Ordinal));
        SchemaStep[] shippedSteps = [.. latest.Steps.TakeWhile(x => x != step)];
        var shipped = _WithSteps(latest, shippedSteps);
        var current = _WithSteps(latest, [.. shippedSteps, step]);
        string[] tables = outbox ? ["messaging_published"] : ["messaging_published", "messaging_received"];
        var replaced = _Names(tables, _Replaced);
        var replacements = _Names(tables, _Replacements);

        try
        {
            await new SchemaRunner([shipped]).ApplyAsync(AbortToken);
            var before = await _IndexesAsync(schema);
            before.Should().Contain(replaced).And.NotContain(replacements);

            // when: provisioning runs
            var provisioned = await new SchemaRunner([current]).ApplyAsync(AbortToken);

            // then: the trim step alone ran, and only the indexes it names changed
            provisioned.Mismatches.Should().BeEmpty();
            provisioned.AppliedSteps.Should().Equal(new SchemaAppliedStep(schema, current.Feature, step.Version));
            var after = await _IndexesAsync(schema);
            after
                .Should()
                .BeEquivalentTo(before.Except([.. replaced, "idx_messaging_received_delayed"]).Concat(replacements));

            // when: the step runs again, as the runner does after absorbing a concurrent-DDL race
            await _ExecuteAsync(step.Sql);

            // then
            (await _IndexesAsync(schema)).Should().Equal(after);
        }
        finally
        {
            await _ExecuteAsync($"""DROP SCHEMA IF EXISTS "{schema}" CASCADE;""");
        }
    }

    private static string[] _Names(string[] tables, string[] suffixes) =>
        [.. tables.SelectMany(table => suffixes.Select(suffix => $"idx_{table}_{suffix}"))];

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

    private async Task<IReadOnlyList<string>> _IndexesAsync(string schema)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        return
        [
            .. await connection.QueryAsync<string>(
                "SELECT indexname FROM pg_indexes WHERE schemaname = @Schema ORDER BY indexname;",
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
