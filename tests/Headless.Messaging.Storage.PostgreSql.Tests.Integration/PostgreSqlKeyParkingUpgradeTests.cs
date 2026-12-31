// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Headless.Hosting.Schema;
using Headless.Messaging.Storage.PostgreSql;
using Headless.Testing.Tests;
using Npgsql;

namespace Tests;

/// <summary>A database at the step before key parking keeps its received rows, none of which park a key.</summary>
[Collection<PostgreSqlTestFixture>]
public sealed class PostgreSqlKeyParkingUpgradeTests(PostgreSqlTestFixture fixture) : TestBase
{
    [Fact]
    public async Task should_keep_received_rows_without_parking_them_when_the_key_parking_step_applies()
    {
        // given: a populated database that lacks only the key parking step
        var schema = $"msg_park_{Guid.NewGuid():N}"[..24];
        var current = TestMessagingSchema.Contribution(
            new PostgreSqlMessagingOptions { ConnectionString = fixture.ConnectionString },
            schema
        );
        var step = current.Steps.Single(x =>
            string.Equals(
                x.Version,
                PostgreSqlMessagingSchemaContribution.KeyParkingStepVersion,
                StringComparison.Ordinal
            )
        );
        var prior = new SchemaContribution(
            current.Feature,
            current.Dialect,
            current.CreateConnection,
            current.Schema,
            [.. current.Steps.TakeWhile(x => x != step)],
            objects: current.Objects
        );
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        try
        {
            await new SchemaRunner([prior]).ApplyAsync(AbortToken);
            await connection.ExecuteAsync(
                $$"""
                INSERT INTO "{{schema}}"."messaging_received" (
                    "id", "version", "name", "content", "intent_type", "retries", "added", "expires_at", "status_name",
                    "message_id", "consumer_identity", "consumer_identity_hash"
                )
                VALUES (
                    gen_random_uuid(), 'v1', 'orders.placed', '{}', 0, 0, now(), now() + interval '1 hour', 'Failed',
                    'msg-a', 'orders.group', sha256('orders.group')
                );
                """
            );

            // when: provisioning applies the step, and then runs its SQL a second time
            var provisioned = await new SchemaRunner([current]).ApplyAsync(AbortToken);
            await connection.ExecuteAsync(step.Sql);

            // then
            provisioned.Mismatches.Should().BeEmpty();
            provisioned.AppliedSteps.Should().Equal(new SchemaAppliedStep(schema, current.Feature, step.Version));
            var row = await connection.QuerySingleAsync<(string MessageId, bool ParksKey, long? SequencePosition)>(
                $"""
                SELECT "message_id", "parks_key", "sequence_position" FROM "{schema}"."messaging_received";
                """
            );
            row.Should().Be(("msg-a", false, null));
        }
        finally
        {
            await connection.ExecuteAsync($"""DROP SCHEMA IF EXISTS "{schema}" CASCADE;""");
        }
    }
}
