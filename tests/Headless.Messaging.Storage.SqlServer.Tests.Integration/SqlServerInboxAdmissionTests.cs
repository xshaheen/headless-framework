// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Xml.Linq;
using Dapper;
using Headless;
using Headless.Coordination;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Messaging.Storage.SqlServer;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Tests;

[Collection<SqlServerServerWideStateCollection>]
public sealed class SqlServerInboxAdmissionTests(SqlServerTestFixture fixture, ITestOutputHelper output) : TestBase
{
    [Fact]
    public async Task should_seek_root_hash_index_for_concurrent_admissions_into_populated_inbox()
    {
        var schema = $"admission_{Guid.NewGuid():N}";
        var messagingOptions = Options.Create(new MessagingOptions { Version = "v1" });
        var sqlOptions = Options.Create(new SqlServerOptions { ConnectionString = fixture.ConnectionString });
        var tableNames = TestStorageOptions.TableNames(schema);
        await TestMessagingSchema.ApplyAsync(sqlOptions.Value, schema, AbortToken);
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        try
        {
            // The plans are read from this database's Query Store, not the server's plan cache: a read of the plan
            // cache walks every database's plans on the shared server and fails while another test's database is in
            // transition.
            await connection.ExecuteAsync(
                new CommandDefinition(
                    "ALTER DATABASE CURRENT SET QUERY_STORE = ON (OPERATION_MODE = READ_WRITE, QUERY_CAPTURE_MODE = ALL);",
                    cancellationToken: AbortToken
                )
            );

            var storage = new RelationalDataStorage(
                sqlOptions.Value.ToStorage(),
                messagingOptions,
                TestStorageOptions.For(schema),
                tableNames,
                new JsonUtf8Serializer(messagingOptions),
                new SequentialGuidGenerator(SequentialGuidType.SqlServer),
                TimeProvider.System,
                new NullNodeMembership(),
                NullLogger<RelationalDataStorage>.Instance
            );
            const int retainedCount = 512;
            for (var index = 0; index < retainedCount; index++)
            {
                (await _AdmitAsync(storage, $"retained-{index}"))
                    .Disposition.Should()
                    .Be(InboxAdmissionDisposition.Winner);
            }

            await connection.ExecuteAsync(
                new CommandDefinition(
                    $"UPDATE STATISTICS [{schema}].[MessagingReceived] WITH FULLSCAN;",
                    cancellationToken: AbortToken
                )
            );

            const int concurrentCount = 16;
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = Enumerable
                .Range(0, concurrentCount)
                .Select(async index =>
                {
                    await start.Task.Bounded();
                    return await _AdmitAsync(storage, $"concurrent-{index}");
                })
                .ToArray();
            start.SetResult();
            var admissions = await Task.WhenAll(pending);

            admissions.Should().OnlyContain(result => result.Disposition == InboxAdmissionDisposition.Winner);
            admissions.Should().OnlyHaveUniqueItems(result => result.Message.StorageId);
            for (var index = 0; index < concurrentCount; index++)
            {
                var duplicate = await _AdmitAsync(storage, $"concurrent-{index}");
                duplicate.Disposition.Should().Be(InboxAdmissionDisposition.InFlightDuplicate);
                duplicate.Message.StorageId.Should().Be(admissions[index].Message.StorageId);
                duplicate.Message.Origin.Id.Should().Be($"concurrent-{index}");
            }

            (
                await connection.ExecuteScalarAsync<int>(
                    new CommandDefinition(
                        $"SELECT COUNT(*) FROM [{schema}].[MessagingReceived];",
                        cancellationToken: AbortToken
                    )
                )
            )
                .Should()
                .Be(retainedCount + concurrentCount);

            // Inspect the plan compiled for the provider's actual read, so a copied test query cannot hide a regression.
            var plans = (
                await connection.QueryAsync<(string Sql, string Plan)>(
                    new CommandDefinition(
                        """
                        SELECT queryText.query_sql_text AS [Sql], storedPlan.query_plan AS [Plan]
                        FROM sys.query_store_query_text AS queryText
                        JOIN sys.query_store_query AS query ON query.query_text_id = queryText.query_text_id
                        JOIN sys.query_store_plan AS storedPlan ON storedPlan.query_id = query.query_id
                        WHERE CHARINDEX(@ReadPrefix, queryText.query_sql_text) > 0
                          AND CHARINDEX(@TableName, queryText.query_sql_text) > 0;
                        """,
                        new
                        {
                            // Only a duplicate reads its generation back, with the payload as the last column; a
                            // winner's insert returns the row itself.
                            ReadPrefix = "SELECT [Id],[IntentType],[Retries],[InlineAttempts]",
                            TableName = tableNames.GetReceivedTableName(),
                        },
                        cancellationToken: AbortToken
                    )
                )
            ).ToList();
            plans.Should().NotBeEmpty();
            plans
                .Should()
                .OnlyContain(
                    entry => entry.Sql.Contains("[PreEntryFailures],[Content]", StringComparison.Ordinal),
                    "the winning admissions above take their row from the insert and never read it back"
                );
            XNamespace showplan = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
            foreach (var (sql, plan) in plans)
            {
                sql.Should().Contain("@InboxKeyHash binary(32)");
                var hashSeeks = XDocument
                    .Parse(plan)
                    .Descendants(showplan + "RelOp")
                    .Where(operation =>
                        string.Equals(
                            (string?)operation.Attribute("PhysicalOp"),
                            "Index Seek",
                            StringComparison.Ordinal
                        )
                    )
                    .SelectMany(operation => operation.Elements(showplan + "IndexScan"))
                    .Where(scan =>
                        string.Equals(
                            (string?)scan.Element(showplan + "Object")?.Attribute("Index"),
                            "[UX_MessagingReceived_InboxRootKey]",
                            StringComparison.Ordinal
                        )
                    )
                    .ToList();
                hashSeeks.Should().ContainSingle();
                hashSeeks[0]
                    .Descendants(showplan + "SeekPredicates")
                    .Descendants(showplan + "ColumnReference")
                    .Should()
                    .Contain(column => (string?)column.Attribute("Column") == "InboxKeyHash");
                output.WriteLine(plan);
            }

            output.WriteLine(
                $"Retained: {retainedCount}; concurrent winners: {admissions.Length}; duplicates: {concurrentCount}."
            );
        }
        finally
        {
            try
            {
                await connection.ExecuteAsync(
                    new CommandDefinition(
                        "ALTER DATABASE CURRENT SET QUERY_STORE CLEAR; ALTER DATABASE CURRENT SET QUERY_STORE = OFF;",
                        cancellationToken: AbortToken
                    )
                );
            }
            finally
            {
                await connection.ExecuteAsync(
                    new CommandDefinition(TestMessagingSchema.DropSql(schema), cancellationToken: AbortToken)
                );
            }
        }
    }

    private static ValueTask<InboxAdmissionResult> _AdmitAsync(IDataStorage storage, string messageId) =>
        storage.AdmitReceivedMessageAsync(
            "orders.created",
            "orders.consumer",
            "v1",
            new MediumMessage
            {
                StorageId = Guid.NewGuid(),
                Origin = new Message(
                    new Dictionary<string, string?>(StringComparer.Ordinal)
                    {
                        [Headers.MessageId] = messageId,
                        [Headers.MessageName] = "orders.created",
                    },
                    new { Data = "admission-test" }
                ),
                Content = string.Empty,
                Lane = MessageLane.Bus,
            },
            cancellationToken: AbortToken
        );
}
