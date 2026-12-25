// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Xml.Linq;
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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Tests;

[Collection<SqlServerServerWideStateCollection>]
public sealed class SqlServerRetentionTests(SqlServerTestFixture fixture) : TestBase
{
    private static readonly XNamespace _ShowPlanNs = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
    private readonly string _schema = $"retention_{Guid.NewGuid():N}";
    private string _table = null!;
    private SqlServerMessagingOptions _sqlServerOptions = null!;
    private RelationalDataStorage _storage = null!;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        var messagingOptions = Options.Create(new MessagingOptions());
        _sqlServerOptions = new SqlServerMessagingOptions { ConnectionString = fixture.ConnectionString };
        var tableNames = TestStorageOptions.TableNames(_schema);
        _table = tableNames.GetReceivedTableName();
        _storage = new RelationalDataStorage(
            _sqlServerOptions.ToStorage(),
            messagingOptions,
            TestStorageOptions.For(_schema),
            tableNames,
            new JsonUtf8Serializer(messagingOptions),
            new SequentialGuidGenerator(SequentialGuidType.SqlServer),
            TimeProvider.System,
            new NullNodeMembership(),
            NullLogger<RelationalDataStorage>.Instance
        );
        await TestMessagingSchema.ApplyAsync(_sqlServerOptions, _schema, AbortToken);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        // The cleanup-plan test turns this database's Query Store on, so the next suite on the database runs without it.
        // The test's token may already be cancelled; the open and the disable are bounded by their own timeouts.
        await connection.OpenAsync(CancellationToken.None);
        await SqlServerQueryStore.DisableAsync(connection, CancellationToken.None);
        await _ExecuteAsync(connection, TestMessagingSchema.DropSql(_schema));
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_use_retention_index_for_sparse_expiry_cleanup()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        // The key hashes only need to be unique, so they derive from the row number: a SHA-256 per row made this seed
        // take seconds on Azure SQL Edge and run past the default command timeout on a busy shared server.
        await _ExecuteAsync(
            connection,
            $$"""
            DROP INDEX IF EXISTS [IX_MessagingReceived_InboxRetention] ON {{_table}};
            WITH numbers AS (
                SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            ), seed AS (SELECT i,CONVERT(uniqueidentifier,CONVERT(binary(16),i)) AS id,CONVERT(binary(32),i) AS hash FROM numbers)
            INSERT INTO {{_table}} (Id,Version,Name,Content,Retries,Added,StatusName,MessageId,IntentType,
                IsInboxRecord,GenerationIncarnationId,LifecycleId,ContractIdentity,ContractVersion,ConsumerIdentity,InboxKeyHash,ConsumerIdentityHash,EffectiveExpiresAt,ExpiresAt)
            SELECT id,N'v1',N'retention.plan',N'{}',0,SYSDATETIMEOFFSET(),N'Succeeded',CONVERT(nvarchar(200),i),0,
                CASE WHEN i%2=0 THEN 1 ELSE 0 END,id,id,N'retention.plan',N'v1',N'retention.plan',hash,
                CASE WHEN i%2=0 THEN NULL ELSE hash END,
                DATEADD(day,CASE WHEN i<=10 THEN -1 ELSE 1 END,SYSDATETIMEOFFSET()),
                DATEADD(day,CASE WHEN i<=10 THEN -1 ELSE 1 END,SYSDATETIMEOFFSET())
            FROM seed;
            UPDATE STATISTICS {{_table}} WITH FULLSCAN;
            """,
            // The seed + full-scan statistics can exceed 30s on a loaded server; the test checks the plan, not seed speed.
            commandTimeout: 300
        );

        // The statement is read from this database's Query Store, not the server's plan cache: a read of the plan cache
        // walks every database's plans on the shared server and fails while another test's database is in transition.
        await SqlServerQueryStore.EnableAsync(connection, AbortToken);
        (await _DeleteExpiresAsync(3)).Should().Be(3);

        // Replay the exact executed selection of expired inbox generations with actual-plan reporting; rolled back.
        var sql = (await SqlServerQueryStore.ReadAsync(connection, "[EffectiveExpiresAt] < @Instant", AbortToken))
            .Select(entry => entry.QueryText)
            .First(text =>
                text.Contains("READPAST", StringComparison.Ordinal)
                && text.Contains("SELECT TOP", StringComparison.Ordinal)
                && text.Contains(_table, StringComparison.Ordinal)
            );
        Logger.LogInformation(
            "Database engine: {Engine}",
            await _QuerySingleAsync<string>(connection, "SELECT @@VERSION")
        );
        // Query Store keeps the selection as its own statement, prefixed with the batch's parameter declarations, which
        // SqlCommand supplies separately; the batch's clock read is not part of it and the selection does not use it.
        sql = sql[sql.IndexOf("SELECT TOP", StringComparison.Ordinal)..];
        var baseline = await _ReadCleanupPlanAsync(connection, sql);

        // Forget Messaging steps so the runner recreates the dropped index via IF NOT EXISTS; second apply is a no-op.
        await _ExecuteAsync(
            connection,
            $"DELETE FROM [{_schema}].[{SchemaRunner.HistoryTableName}] WHERE [Feature]=N'Messaging';"
        );
        await TestMessagingSchema.ApplyAsync(_sqlServerOptions, _schema, AbortToken);
        await TestMessagingSchema.ApplyAsync(_sqlServerOptions, _schema, AbortToken);
        var plan = await _ReadCleanupPlanAsync(connection, sql);
        Logger.LogInformation("Baseline cleanup plan: {Plan}", baseline);
        Logger.LogInformation("Indexed cleanup plan: {Plan}", plan);

        plan.Descendants(_ShowPlanNs + "RelOp")
            .Where(node => string.Equals((string?)node.Attribute("PhysicalOp"), "Index Seek", StringComparison.Ordinal))
            .SelectMany(node => node.Descendants(_ShowPlanNs + "Object"))
            .Should()
            .Contain(node =>
                string.Equals(
                    (string?)node.Attribute("Index"),
                    "[IX_MessagingReceived_InboxRetention]",
                    StringComparison.Ordinal
                )
            );

        var baselineRows = _CandidateRowsRead(baseline);
        var indexedRows = _CandidateRowsRead(plan);
        Logger.LogInformation(
            "Cleanup candidate rows read: baseline={Baseline}, indexed={Indexed}",
            baselineRows,
            indexedRows
        );

        baselineRows.Should().BeGreaterThan(10000);
        indexedRows.Should().BeLessThan(100);
        indexedRows.Should().BeLessThan(baselineRows / 10);

        (await _DeleteExpiresAsync(20)).Should().Be(7);
        (await _DeleteExpiresAsync(20)).Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_skip_locked_cleanup_candidates_and_preserve_batch_order(bool inbox)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await _ExecuteAsync(
            connection,
            $"""
            INSERT INTO {_table} (Id,Version,Name,Retries,Added,StatusName,MessageId,IntentType,IsInboxRecord,
                GenerationIncarnationId,LifecycleId,ContractIdentity,ContractVersion,ConsumerIdentity,InboxKeyHash,ConsumerIdentityHash,EffectiveExpiresAt,ExpiresAt)
            SELECT CONVERT(uniqueidentifier,CONVERT(binary(16),i)),N'v1',N'cleanup.locked',0,SYSDATETIMEOFFSET(),N'Succeeded',CONVERT(nvarchar(200),i),0,@Inbox,
                CONVERT(uniqueidentifier,CONVERT(binary(16),i)),CONVERT(uniqueidentifier,CONVERT(binary(16),i)),
                N'cleanup.locked',N'v1',N'cleanup.locked',HASHBYTES('SHA2_256',CONVERT(varchar(20),i)),
                CASE WHEN @Inbox=1 THEN NULL ELSE HASHBYTES('SHA2_256',CONVERT(varchar(20),i)) END,
                DATEADD(day,i-4,SYSDATETIMEOFFSET()),DATEADD(day,i-4,SYSDATETIMEOFFSET())
            FROM (VALUES (1),(2),(3)) seed(i);
            """,
            new { Inbox = inbox }
        );

        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync(AbortToken))
        {
            // Updating both expiry keys holds row locks on whichever index this cleanup branch uses.
            await _ExecuteAsync(
                connection,
                $"""
                UPDATE {_table} WITH (ROWLOCK)
                SET ExpiresAt=DATEADD(second,-1,ExpiresAt),EffectiveExpiresAt=DATEADD(second,-1,EffectiveExpiresAt)
                WHERE MessageId=N'1';
                """,
                transaction: transaction
            );
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            (await _DeleteExpiresAsync(1, timeout.Token)).Should().Be(1);
            var remaining = await connection.QueryAsync<string>(
                new CommandDefinition(
                    $"SELECT MessageId FROM {_table} ORDER BY EffectiveExpiresAt,Id;",
                    transaction: transaction,
                    cancellationToken: AbortToken
                )
            );
            remaining.Should().Equal("1", "3");
            await transaction.RollbackAsync(AbortToken);
        }

        (await _DeleteExpiresAsync(1)).Should().Be(1);
        (await _QuerySingleAsync<string>(connection, $"SELECT MessageId FROM {_table};")).Should().Be("3");
        (await _DeleteExpiresAsync(1)).Should().Be(1);
        var counts = await _QuerySingleAsync<(int Receipts, int Audits)>(
            connection,
            $"""
            SELECT (SELECT COUNT(*) FROM [{_schema}].MessagingInboxOperationReceipts),
                (SELECT COUNT(*) FROM [{_schema}].MessagingInboxAudit);
            """
        );
        counts.Should().Be(inbox ? (3, 3) : (0, 0));
    }

    private async Task<int> _DeleteExpiresAsync(int batchSize, CancellationToken? cancellationToken = null)
    {
        DateTimeOffset now;
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            now = await _GetDatabaseUtcNowAsync(connection);
        }

        return await _storage.DeleteExpiresAsync(_table, now, batchSize, cancellationToken ?? AbortToken);
    }

    private static async Task<DateTimeOffset> _GetDatabaseUtcNowAsync(SqlConnection connection) =>
        new(await _QuerySingleAsync<DateTime>(connection, "SELECT SYSUTCDATETIME();"), TimeSpan.Zero);

    private static Task _ExecuteAsync(
        SqlConnection connection,
        string sql,
        object? param = null,
        SqlTransaction? transaction = null,
        int? commandTimeout = null
    ) =>
        connection.ExecuteAsync(
            new CommandDefinition(sql, param, transaction, commandTimeout, cancellationToken: AbortToken)
        );

    private static Task<T> _QuerySingleAsync<T>(SqlConnection connection, string sql) =>
        connection.QuerySingleAsync<T>(new CommandDefinition(sql, cancellationToken: AbortToken));

    private static long _CandidateRowsRead(XDocument plan) =>
        plan.Descendants(_ShowPlanNs + "StmtSimple")
            .Where(node =>
                ((string?)node.Attribute("StatementText"))
                    ?.TrimStart()
                    .StartsWith("SELECT TOP", StringComparison.Ordinal) == true
            )
            .SelectMany(node => node.Descendants(_ShowPlanNs + "RunTimeCountersPerThread"))
            .Sum(node => (long?)node.Attribute("ActualRowsRead") ?? 0);

    private static async Task<XDocument> _ReadCleanupPlanAsync(SqlConnection connection, string sql)
    {
        var now = await _GetDatabaseUtcNowAsync(connection);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(AbortToken);
        await _ExecuteAsync(connection, "SET STATISTICS XML ON;", transaction: transaction);
        XDocument? plan = null;
        await using (var command = new SqlCommand(sql, connection, transaction))
        {
            command.Parameters.AddWithValue("@Instant", now);
            command.Parameters.AddWithValue("@BatchCount", 3);
            await using var reader = await command.ExecuteReaderAsync(AbortToken);
            do
            {
                while (await reader.ReadAsync(AbortToken))
                {
                    if (
                        reader.FieldCount == 1
                        && reader.GetValue(0) is string xml
                        && xml.Contains("<ShowPlanXML", StringComparison.Ordinal)
                        && xml.Contains("SELECT TOP", StringComparison.Ordinal)
                    )
                    {
                        plan = XDocument.Parse(xml);
                    }
                }
            } while (await reader.NextResultAsync(AbortToken));
        }

        await _ExecuteAsync(connection, "SET STATISTICS XML OFF;", transaction: transaction);
        await transaction.RollbackAsync(AbortToken);
        plan.Should().NotBeNull();
        return plan!;
    }
}
