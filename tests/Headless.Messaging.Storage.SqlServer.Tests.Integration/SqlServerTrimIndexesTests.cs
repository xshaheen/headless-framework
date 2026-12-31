// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Headless;
using Headless.Coordination;
using Headless.Hosting.Schema;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Messaging.Storage.SqlServer;
using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Tests;

/// <summary>
/// A database a released build provisioned carries wider status indexes, and some no query needs. Provisioning replaces
/// them with the trimmed set, on the primary storage and on an additional outbox, and the dashboard's reads of the rows
/// that did not succeed use the filtered index.
/// </summary>
[Collection<SqlServerServerWideStateCollection>]
public sealed class SqlServerTrimIndexesTests(SqlServerTestFixture fixture) : TestBase
{
    private static readonly string[] _Replaced = ["StatusName_Added", "Added_Id", "Version_ExpiresAt_StatusName"];
    private static readonly string[] _Replacements = ["Unsucceeded", "Added_Status"];

    private readonly string _schema = $"msg_trim_{Guid.NewGuid():N}"[..24];

    protected override async ValueTask DisposeAsyncCore()
    {
        // The test's token may already be cancelled; each command is bounded by its own timeout.
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(CancellationToken.None);
        await SqlServerQueryStore.DisableAsync(connection, CancellationToken.None);
        await connection.ExecuteAsync(TestMessagingSchema.DropSql(_schema));
        await base.DisposeAsyncCore();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_replace_the_indexes_a_released_build_created(bool outbox)
    {
        // given: a database at the steps the last release shipped
        var options = new SqlServerMessagingOptions { ConnectionString = fixture.ConnectionString };
        var latest = outbox
            ? SqlServerMessagingSchemaContribution.CreateOutbox(
                options,
                new MessagingStorageOptions { Schema = _schema }
            )
            : TestMessagingSchema.Contribution(options, _schema);
        var version = outbox
            ? SqlServerMessagingSchemaContribution.OutboxTrimIndexesStepVersion
            : SqlServerMessagingSchemaContribution.TrimIndexesStepVersion;
        var step = latest.Steps.Single(x => string.Equals(x.Version, version, StringComparison.Ordinal));
        SchemaStep[] shippedSteps = [.. latest.Steps.TakeWhile(x => x != step)];
        var shipped = _WithSteps(latest, shippedSteps);
        var current = _WithSteps(latest, [.. shippedSteps, step]);
        string[] tables = outbox ? ["MessagingPublished"] : ["MessagingPublished", "MessagingReceived"];
        var replaced = _Names(tables, _Replaced);
        var replacements = _Names(tables, _Replacements);
        await new SchemaRunner([shipped]).ApplyAsync(AbortToken);
        var before = await _IndexesAsync();
        before.Should().Contain(replaced).And.NotContain(replacements);

        // when: provisioning runs
        var provisioned = await new SchemaRunner([current]).ApplyAsync(AbortToken);

        // then: the trim step alone ran, and only the indexes it names changed
        provisioned.Mismatches.Should().BeEmpty();
        provisioned.AppliedSteps.Should().Equal(new SchemaAppliedStep(_schema, current.Feature, step.Version));
        var after = await _IndexesAsync();
        after.Should().BeEquivalentTo(before.Except(replaced).Concat(replacements));

        // when: the step runs again, as the runner does after absorbing a concurrent-DDL race
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync(AbortToken);
            await connection.ExecuteAsync(step.Sql);
        }

        // then
        (await _IndexesAsync()).Should().Equal(after);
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

    [Fact]
    public async Task should_read_the_unsucceeded_rows_without_the_succeeded_history()
    {
        // given: a long succeeded history and a few failures, which SQL Server reads from the filtered index only when
        // the statement itself says it wants no succeeded row
        var options = new SqlServerMessagingOptions { ConnectionString = fixture.ConnectionString };
        await TestMessagingSchema.ApplyAsync(options, _schema, AbortToken);
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await connection.ExecuteAsync(
            $$"""
            WITH numbers AS (
                SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO [{{_schema}}].[MessagingPublished] (Id,Version,Name,Content,Retries,Added,StatusName,MessageId,IntentType)
            SELECT CONVERT(uniqueidentifier,CONVERT(binary(16),i)),N'v1',N'trim.plan',N'{}',0,SYSDATETIMEOFFSET(),
                CASE WHEN i<=5 THEN N'Failed' ELSE N'Succeeded' END,CONVERT(nvarchar(200),i),0
            FROM numbers;
            UPDATE STATISTICS [{{_schema}}].[MessagingPublished] WITH FULLSCAN;
            """
        );
        await SqlServerQueryStore.EnableAsync(connection, AbortToken);
        var monitoring = _Storage(options).GetMonitoringApi();
        var failures = new MessageListQuery { MessageType = MessageType.Publish, Status = StatusName.Failed };

        // when
        var counted = await monitoring.CountMessagesAsync(failures, cancellationToken: AbortToken);
        var listed = await monitoring.ListMessagesAsync(failures, null, 50, AbortToken);
        var failed = await monitoring.GetPublishedFailedCountAsync(AbortToken);
        await monitoring.GetHourlyFailedJobsAsync(MessageType.Publish, AbortToken);
        await monitoring.GetBacklogAsync(AbortToken);

        // then: the plan of each statement that reads the published table names the filtered index, and none reads
        // the clustered index end to end
        counted.Count.Should().Be(5);
        listed.Items.Should().HaveCount(5);
        failed.Should().Be(5);
        var plans = (await SqlServerQueryStore.ReadAsync(connection, _schema, AbortToken))
            .Where(static x =>
                !x.QueryText.Contains("INSERT INTO", StringComparison.Ordinal)
                && x.QueryText.Contains("[MessagingPublished]", StringComparison.Ordinal)
                && (
                    x.QueryText.Contains("'Succeeded'", StringComparison.Ordinal)
                    || x.QueryText.Contains("'Failed'", StringComparison.Ordinal)
                )
            )
            .DistinctBy(static x => x.QueryText)
            .ToArray();
        plans.Should().HaveCount(5);
        foreach (var (sql, plan) in plans.Select(static x => (x.QueryText, x.Plan)))
        {
            plan.Should().Contain("[IX_MessagingPublished_Unsucceeded]", "of {0}", sql);
            plan.Should().NotContain("PhysicalOp=\"Clustered Index Scan\"", "of {0}", sql);
        }
    }

    private static string[] _Names(string[] tables, string[] suffixes) =>
        [.. tables.SelectMany(table => suffixes.Select(suffix => $"IX_{table}_{suffix}"))];

    private RelationalDataStorage _Storage(SqlServerMessagingOptions options)
    {
        var messagingOptions = Options.Create(new MessagingOptions());

        return new RelationalDataStorage(
            options.ToStorage(),
            messagingOptions,
            TestStorageOptions.For(_schema),
            TestStorageOptions.TableNames(_schema),
            new JsonUtf8Serializer(messagingOptions),
            new SequentialGuidGenerator(SequentialGuidType.SqlServer),
            TimeProvider.System,
            new NullNodeMembership(),
            NullLogger<RelationalDataStorage>.Instance
        );
    }

    private async Task<IReadOnlyList<string>> _IndexesAsync()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        return
        [
            .. await connection.QueryAsync<string>(
                """
                SELECT i.name
                FROM sys.indexes i JOIN sys.tables t ON t.object_id = i.object_id
                WHERE t.schema_id = SCHEMA_ID(@Schema) AND i.name IS NOT NULL
                ORDER BY i.name;
                """,
                new { Schema = _schema }
            ),
        ];
    }
}
