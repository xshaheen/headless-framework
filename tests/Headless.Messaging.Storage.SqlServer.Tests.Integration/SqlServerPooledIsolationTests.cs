// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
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
public sealed class SqlServerPooledIsolationTests(SqlServerTestFixture fixture) : TestBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_preserve_readpast_operations_on_a_pooled_session_left_serializable(bool useSnapshot)
    {
        var databaseName = fixture.DerivedDatabaseName($"isolation_{Guid.NewGuid():N}");
        var masterOptions = new SqlConnectionStringBuilder(fixture.AdminConnectionString) { Pooling = false };
        var connectionOptions = new SqlConnectionStringBuilder(fixture.ConnectionStringFor(databaseName))
        {
            ApplicationName = databaseName,
            Pooling = true,
            MaxPoolSize = 1,
        };
        await using var master = new SqlConnection(masterOptions.ConnectionString);
        await master.OpenAsync(AbortToken);
        await fixture.CreateDatabaseAsync(databaseName, AbortToken);

        try
        {
            if (useSnapshot)
            {
                await _ExecAsync(
                    master,
                    $"ALTER DATABASE [{databaseName}] SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;"
                );
            }

            var messagingOptions = Options.Create(new MessagingOptions { SchedulerBatchSize = 10 });
            var tableNames = TestStorageOptions.TableNames();
            await TestMessagingSchema.ApplyAsync(connectionOptions.ConnectionString, cancellationToken: AbortToken);
            var serializer = new JsonUtf8Serializer(messagingOptions);
            var storage = new RelationalDataStorage(
                new SqlServerMessagingOptions { ConnectionString = connectionOptions.ConnectionString }.ToStorage(),
                messagingOptions,
                TestStorageOptions.For(),
                tableNames,
                serializer,
                new SequentialGuidGenerator(SequentialGuidType.SqlServer),
                TimeProvider.System,
                new NullNodeMembership(),
                NullLogger<RelationalDataStorage>.Instance
            );
            var monitoring = storage.GetMonitoringApi();
            var (expiredId, lockedId, delayedId, queuedId) = (
                Guid.NewGuid(),
                Guid.NewGuid(),
                Guid.NewGuid(),
                Guid.NewGuid()
            );
            DateTimeOffset now;
            int sessionId;
            await using (var connection = new SqlConnection(connectionOptions.ConnectionString))
            {
                await connection.OpenAsync(AbortToken);
                sessionId = connection.ServerProcessId;
                now = new DateTimeOffset(
                    await _ScalarAsync<DateTime>(connection, "SELECT SYSUTCDATETIME();"),
                    TimeSpan.Zero
                );
                (
                    await _ScalarAsync<bool>(
                        connection,
                        "SELECT is_read_committed_snapshot_on FROM sys.databases WHERE name=DB_NAME();"
                    )
                )
                    .Should()
                    .Be(useSnapshot);
                await _InsertPublishedAsync(
                    connection,
                    serializer,
                    expiredId,
                    StatusName.Succeeded,
                    now.AddMinutes(-5)
                );
                await _InsertPublishedAsync(connection, serializer, lockedId, StatusName.Succeeded, now.AddDays(1));
                await _InsertPublishedAsync(connection, serializer, delayedId, StatusName.Delayed, now.AddMinutes(-5));
                await _InsertPublishedAsync(connection, serializer, queuedId, StatusName.Queued, now.AddMinutes(-5));
            }

            var received = await _AdmitOnPooledSessionAsync(storage, connectionOptions.ConnectionString, sessionId);
            // A separate, unpooled locker leaves the single pooled connection available to the APIs under test.
            var lockOptions = new SqlConnectionStringBuilder(connectionOptions.ConnectionString) { Pooling = false };
            await using (var locker = new SqlConnection(lockOptions.ConnectionString))
            {
                await locker.OpenAsync(AbortToken);
                await using var lockedTransaction = await locker.BeginTransactionAsync(
                    IsolationLevel.ReadCommitted,
                    AbortToken
                );
                // The value has to change: SQL Server may let a read pass the lock of an update that changes nothing.
                await _ExecAsync(
                    locker,
                    "UPDATE headless.MessagingPublished WITH (ROWLOCK) SET Retries=Retries+1 WHERE Id=@Id;",
                    new { Id = lockedId },
                    lockedTransaction
                );
                (await monitoring.GetPublishedMessageAsync(expiredId, AbortToken))!.StorageId.Should().Be(expiredId);
                (await monitoring.GetPublishedMessageAsync(lockedId, AbortToken)).Should().BeNull();
                (await monitoring.GetPublishedMessagesAsync([expiredId, lockedId], AbortToken))
                    .Should()
                    .ContainSingle(message => message.StorageId == expiredId);
                (await monitoring.GetReceivedMessageAsync(received.Message.StorageId, AbortToken))!
                    .StorageId.Should()
                    .Be(received.Message.StorageId);
                (await monitoring.GetReceivedMessagesAsync([received.Message.StorageId], AbortToken))
                    .Should()
                    .ContainSingle(message => message.StorageId == received.Message.StorageId);
                await lockedTransaction.RollbackAsync(AbortToken);
            }

            (await storage.DeleteExpiresAsync(tableNames.GetPublishedTableName(), now, 10, AbortToken)).Should().Be(1);
            (await monitoring.GetPublishedMessageAsync(expiredId, AbortToken)).Should().BeNull();
            (await monitoring.GetPublishedMessageAsync(lockedId, AbortToken)).Should().NotBeNull();

            await _AdmitOnPooledSessionAsync(storage, connectionOptions.ConnectionString, sessionId);
            await using (var connection = new SqlConnection(connectionOptions.ConnectionString))
            {
                await _ExecAsync(
                    connection,
                    "UPDATE headless.MessagingReceived SET StatusName=N'Succeeded',NextRetryAt=NULL,EffectiveExpiresAt=DATEADD(minute,-1,SYSUTCDATETIME()) WHERE Id=@Id;",
                    new { Id = received.Message.StorageId }
                );
            }

            (await storage.DeleteExpiresAsync(tableNames.GetReceivedTableName(), now, 10, AbortToken)).Should().Be(1);
            (await monitoring.GetReceivedMessageAsync(received.Message.StorageId, AbortToken)).Should().BeNull();

            await _AdmitOnPooledSessionAsync(storage, connectionOptions.ConnectionString, sessionId);
            List<MediumMessage> scheduled = [];
            await storage.ScheduleMessagesOfDelayedAsync(
                (_, messages) =>
                {
                    scheduled.AddRange(messages);
                    return ValueTask.CompletedTask;
                },
                AbortToken
            );
            scheduled.Select(message => message.StorageId).Should().BeEquivalentTo([delayedId, queuedId]);

            await _AdmitOnPooledSessionAsync(storage, connectionOptions.ConnectionString, sessionId);
            var claimed = await storage.ClaimDelayedMessagesAsync(AbortToken);
            claimed.Select(message => message.StorageId).Should().BeEquivalentTo([delayedId, queuedId]);
            (await storage.ClaimDelayedMessagesAsync(AbortToken)).Should().BeEmpty();
        }
        finally
        {
            await using var pool = new SqlConnection(connectionOptions.ConnectionString);
            SqlConnection.ClearPool(pool);
            await _ExecAsync(
                master,
                $"ALTER DATABASE [{databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{databaseName}];"
            );
        }
    }

    private static async Task<InboxAdmissionResult> _AdmitOnPooledSessionAsync(
        RelationalDataStorage storage,
        string connectionString,
        int sessionId
    )
    {
        var admitted = await storage.AdmitReceivedMessageAsync(
            "isolation.message",
            "isolation.consumer",
            "1",
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = _Message(Guid.NewGuid()),
                Lane = MessageLane.Bus,
                Content = string.Empty,
            },
            cancellationToken: AbortToken
        );
        admitted.Disposition.Should().Be(InboxAdmissionDisposition.Winner);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(AbortToken);
        connection.ServerProcessId.Should().Be(sessionId, "the pool has exactly one physical connection");
        // SQL Server keeps the stricter isolation level when the connection is reused; storage must still skip locks.
        await _ExecAsync(connection, "SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;");
        (
            await _ScalarAsync<int>(
                connection,
                "SELECT transaction_isolation_level FROM sys.dm_exec_sessions WHERE session_id=@@SPID;"
            )
        )
            .Should()
            .Be(4, "the reused session is left at Serializable");
        return admitted;
    }

    private static Task _InsertPublishedAsync(
        SqlConnection connection,
        IMessageSerializer serializer,
        Guid id,
        StatusName status,
        DateTimeOffset expiresAt
    ) =>
        _ExecAsync(
            connection,
            """
            INSERT INTO headless.MessagingPublished
                (Id,Version,Name,Content,IntentType,Retries,Added,ExpiresAt,NextRetryAt,StatusName,MessageId)
            VALUES (@Id,'v1','isolation.message',@Content,0,0,SYSUTCDATETIME(),@ExpiresAt,NULL,@StatusName,@MessageId);
            """,
            new
            {
                Id = id,
                Content = serializer.Serialize(_Message(id)),
                ExpiresAt = expiresAt,
                StatusName = status.ToString(),
                MessageId = id.ToString(),
            }
        );

    private static Task _ExecAsync(
        SqlConnection connection,
        string sql,
        object? param = null,
        IDbTransaction? transaction = null
    ) => connection.ExecuteAsync(new CommandDefinition(sql, param, transaction, cancellationToken: AbortToken));

    private static Task<T> _ScalarAsync<T>(SqlConnection connection, string sql)
        where T : struct => connection.ExecuteScalarAsync<T>(new CommandDefinition(sql, cancellationToken: AbortToken));

    private static Message _Message(Guid id) =>
        new(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = id.ToString(),
                [Headers.MessageName] = "isolation.message",
            },
            new { Data = "test" }
        );
}
