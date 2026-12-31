// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Headless.Hosting.Schema;
using Headless.Messaging.Storage.SqlServer;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;

namespace Tests;

/// <summary>A database at the step before key parking keeps its received rows, none of which park a key.</summary>
[Collection<SqlServerTestFixture>]
public sealed class SqlServerKeyParkingUpgradeTests(SqlServerTestFixture fixture) : TestBase
{
    [Fact]
    public async Task should_keep_received_rows_without_parking_them_when_the_key_parking_step_applies()
    {
        // given: a populated database that lacks only the key parking step
        var schema = $"msg_park_{Guid.NewGuid():N}"[..24];
        var current = TestMessagingSchema.Contribution(
            new SqlServerMessagingOptions { ConnectionString = fixture.ConnectionString },
            schema
        );
        var step = current.Steps.Single(x =>
            string.Equals(
                x.Version,
                SqlServerMessagingSchemaContribution.KeyParkingStepVersion,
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
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        try
        {
            await new SchemaRunner([prior]).ApplyAsync(AbortToken);
            await connection.ExecuteAsync(
                $$"""
                INSERT INTO [{{schema}}].[MessagingReceived] (
                    [Id], [Version], [Name], [Content], [IntentType], [Retries], [Added], [ExpiresAt], [StatusName],
                    [MessageId], [ConsumerIdentity], [ConsumerIdentityHash]
                )
                VALUES (
                    NEWID(), N'v1', N'orders.placed', N'{}', 0, 0, TODATETIMEOFFSET(SYSUTCDATETIME(), 0),
                    TODATETIMEOFFSET(DATEADD(HOUR, 1, SYSUTCDATETIME()), 0), N'Failed', N'msg-a', N'orders.group',
                    HASHBYTES('SHA2_256', N'orders.group')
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
                $"""SELECT [MessageId], [ParksKey], [SequencePosition] FROM [{schema}].[MessagingReceived];"""
            );
            row.Should().Be(("msg-a", false, null));
        }
        finally
        {
            await connection.ExecuteAsync(TestMessagingSchema.DropSql(schema));
        }
    }
}
