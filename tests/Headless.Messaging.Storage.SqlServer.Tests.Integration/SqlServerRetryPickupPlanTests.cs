// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Xml.Linq;
using Dapper;
using Headless;
using Headless.Coordination;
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
/// Every shape of the retry pickup must seek the retry index. SQL Server does not know the clock value the claim compares
/// with, so left to choose it reads a long finished history end to end on each poll.
/// </summary>
[Collection<SqlServerServerWideStateCollection>]
public sealed class SqlServerRetryPickupPlanTests(SqlServerTestFixture fixture) : TestBase
{
    private static readonly XNamespace _ShowPlanNs = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    // A schema of its own, so the seek is proven on tables outside the default schema.
    private readonly string _schema = $"retry_plan_{Guid.NewGuid():N}";

    protected override async ValueTask DisposeAsyncCore()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        // The test's token may already be cancelled; the open and the disable are bounded by their own timeouts.
        await connection.OpenAsync(CancellationToken.None);
        await SqlServerQueryStore.DisableAsync(connection, CancellationToken.None);
        await connection.ExecuteAsync(TestMessagingSchema.DropSql(_schema));
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_seek_the_retry_index_for_every_lane_and_pickup_shape()
    {
        // given: a long finished history and one due row per lane, retry kind, and table
        var options = new SqlServerMessagingOptions { ConnectionString = fixture.ConnectionString };
        await TestMessagingSchema.ApplyAsync(options, _schema, AbortToken);
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await connection.ExecuteAsync(_SeedSql("MessagingPublished", received: false), commandTimeout: 300);
        await connection.ExecuteAsync(_SeedSql("MessagingReceived", received: true), commandTimeout: 300);
        await SqlServerQueryStore.EnableAsync(connection, AbortToken);
        var storage = _Storage(options);
        string[] identities = ["retry.plan"];

        // when: each shape runs once per lane
        foreach (var lane in new[] { MessageLane.Bus, MessageLane.Queue })
        {
            var published = await storage.GetPublishedMessagesOfNeedRetryAsync(lane, AbortToken);
            published.Should().ContainSingle();

            // The first pickup of the lane leases the due row, so the later shapes find none; their plans are the same.
            var received = await storage.GetReceivedMessagesOfNeedRetryAsync(lane, filter: null, AbortToken);
            received.Should().ContainSingle();

            foreach (var limitsInboxRows in new[] { true, false })
            {
                await storage.GetReceivedMessagesOfNeedRetryAsync(
                    lane,
                    new ReceivedRetryFilter
                    {
                        ConsumerIdentities = identities,
                        LimitsInboxRows = limitsInboxRows,
                        MissingSubscriptionTimeout = TimeSpan.FromMinutes(1),
                    },
                    AbortToken
                );
            }

            var orphans = await storage.GetReceivedInboxOrphansOfNeedRetryAsync(
                lane,
                consumerIdentities: null,
                AbortToken
            );
            orphans.Should().ContainSingle();
            await storage.GetReceivedInboxOrphansOfNeedRetryAsync(lane, identities, AbortToken);
        }

        // then: the published claim, three received claims, and two orphan claims each seek the retry index
        var plans = (await SqlServerQueryStore.ReadAsync(connection, _schema, AbortToken))
            .Where(static x => x.QueryText.Contains("[NextRetryAt] <= @now", StringComparison.Ordinal))
            .ToArray();
        plans.Select(static x => x.QueryText).Distinct(StringComparer.Ordinal).Should().HaveCount(6);

        foreach (var plan in plans)
        {
            var index = plan.QueryText.Contains("MessagingPublished", StringComparison.Ordinal)
                ? "IX_MessagingPublished_Version_NextRetryAt"
                : "IX_MessagingReceived_RetryPickup";
            // The plan of an UPDATE also names every index it maintains, so only the operators that read rows count.
            XDocument
                .Parse(plan.Plan)
                .Descendants(_ShowPlanNs + "IndexScan")
                .Elements(_ShowPlanNs + "Object")
                .Select(static x => (string?)x.Attribute("Index"))
                .Should()
                .Contain($"[{index}]", "of {0}", plan.QueryText);
            plan.Plan.Should().NotContain("PhysicalOp=\"Clustered Index Scan\"", "of {0}", plan.QueryText);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_not_look_up_the_other_kinds_backlog(bool orphanBacklog)
    {
        // given: one due row of each kind per lane, then 2,000 more per lane of the kind the measured pickup leaves
        var options = new SqlServerMessagingOptions { ConnectionString = fixture.ConnectionString };
        await TestMessagingSchema.ApplyAsync(options, _schema, AbortToken);
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await connection.ExecuteAsync(_SeedSql("MessagingReceived", received: true), commandTimeout: 300);
        await connection.ExecuteAsync(
            $"""
            UPDATE [{_schema}].[MessagingReceived]
            SET StatusName=N'Failed',NextRetryAt=DATEADD(hour,-1,SYSDATETIMEOFFSET()),IsInboxOrphaned=@orphanBacklog
            WHERE CONVERT(int,MessageId) BETWEEN 1001 AND 5000;
            UPDATE STATISTICS [{_schema}].[MessagingReceived] WITH FULLSCAN;
            """,
            new { orphanBacklog },
            commandTimeout: 300
        );
        var storage = _Storage(options);
        var before = await _RowLookupsAsync(connection);

        // when
        var claimed = orphanBacklog
            ? await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, filter: null, AbortToken)
            : await storage.GetReceivedInboxOrphansOfNeedRetryAsync(
                MessageLane.Bus,
                consumerIdentities: null,
                AbortToken
            );

        // then: the pickup looks up its own row, not the backlog in front of it
        claimed.Should().ContainSingle();
        (await _RowLookupsAsync(connection) - before).Should().BeLessThan(50);
    }

    // The server counts each row fetched by its primary key, which is how a pickup reads what its index does not hold.
    private async Task<long> _RowLookupsAsync(SqlConnection connection) =>
        await connection.ExecuteScalarAsync<long>(
            """
            SELECT COALESCE(SUM(singleton_lookup_count),0)
            FROM sys.dm_db_index_operational_stats(DB_ID(),OBJECT_ID(@table),1,NULL);
            """,
            new { table = $"[{_schema}].[MessagingReceived]" }
        );

    // Rows 1 to 4 are due: one ordinary and one orphaned row per lane. Every other row finished long ago.
    private string _SeedSql(string table, bool received)
    {
        var columns = received
            ? ",IsInboxRecord,IsInboxOrphaned,GenerationIncarnationId,LifecycleId,ContractIdentity,ContractVersion,ConsumerIdentity,InboxKeyHash"
            : "";
        var values = received
            ? ",1,CASE WHEN i IN (3,4) THEN 1 ELSE 0 END,id,id,N'retry.plan',N'v1',N'retry.plan',CONVERT(binary(32),i)"
            : "";
        var due = received ? "i<=4" : "i<=2";

        return $$$"""
            WITH numbers AS (
                SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            ), seed AS (SELECT i,CONVERT(uniqueidentifier,CONVERT(binary(16),i)) AS id FROM numbers)
            INSERT INTO [{{{_schema}}}].[{{{table}}}] (Id,Version,Name,Content,Retries,Added,StatusName,MessageId,IntentType,NextRetryAt{{{columns}}})
            SELECT id,N'v1',N'retry.plan',N'{"Headers":{},"Value":null}',0,SYSDATETIMEOFFSET(),
                CASE WHEN {{{due}}} THEN N'Failed' ELSE N'Succeeded' END,CONVERT(nvarchar(200),i),i%2,
                CASE WHEN {{{due}}} THEN DATEADD(minute,-1,SYSDATETIMEOFFSET()) END{{{values}}}
            FROM seed;
            UPDATE STATISTICS [{{{_schema}}}].[{{{table}}}] WITH FULLSCAN;
            """;
    }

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
}
