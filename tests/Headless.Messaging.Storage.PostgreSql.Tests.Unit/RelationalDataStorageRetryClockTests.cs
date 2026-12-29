// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless;
using Headless.Coordination;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Sql.PostgreSql;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class RelationalDataStorageRetryClockTests : TestBase
{
    [Fact]
    public async Task should_wait_on_system_clock_not_application_clock_when_retrying_transient_autonomous_writes()
    {
        // given: a paused application clock that throws if any retry delay schedules a timer on it
        var appClock = new RejectTimerTimeProvider();
        var openAttempts = 0;

        DbConnection createConnection() =>
            new FaultingConnection(() =>
            {
                var attempt = Interlocked.Increment(ref openAttempts);
                if (attempt == 1)
                {
                    throw new TransientFakeDbException("simulated transient fault");
                }

                throw new SentinelSecondAttemptException();
            });

        var messagingOptions = Options.Create(new MessagingOptions());
        var storageOptions = Options.Create(new MessagingStorageOptions());
        var storage = new RelationalDataStorage(
            new RelationalMessagingStorage(
                PostgreSqlDialect.Instance,
                "PostgreSql",
                createConnection,
                DataStorageConstants.LeaseHolderMaxLength
            ),
            messagingOptions,
            storageOptions,
            new SimpleTableNames(storageOptions.Value.Schema),
            new JsonUtf8Serializer(messagingOptions),
            new SequentialGuidGenerator(SequentialGuidType.Version7),
            appClock,
            new NullNodeMembership(),
            NullLogger<RelationalDataStorage>.Instance
        );

        // when: an autonomous write hits a transient fault on attempt 1 across _RunAsync, Pickup, and States paths
        var actRequeue = async () => await storage.RequeuePublishedMessagesAsync([Guid.NewGuid()], AbortToken);
        await actRequeue.Should().ThrowAsync<SentinelSecondAttemptException>();

        openAttempts = 0;
        var actPickup = async () => await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken);
        await actPickup.Should().ThrowAsync<SentinelSecondAttemptException>();

        openAttempts = 0;
        var actState = async () =>
            await storage.ChangePublishStateAsync(
                new MediumMessage
                {
                    StorageId = Guid.NewGuid(),
                    Origin = new Message(new Dictionary<string, string?>(StringComparer.Ordinal), null),
                    Content = "{}",
                    Lane = MessageLane.Bus,
                },
                StatusName.Succeeded,
                cancellationToken: AbortToken
            );
        await actState.Should().ThrowAsync<SentinelSecondAttemptException>();

        // then: retry back-off never scheduled a timer on the application clock
        appClock.TimerCreatedCount.Should().Be(0);
    }

    // create-timer: rejects CreateTimer to prove autonomous SQL retry back-off does not wait on the application clock.
    private sealed class RejectTimerTimeProvider : TimeProvider
    {
        private int _timerCreatedCount;

        public int TimerCreatedCount => Volatile.Read(ref _timerCreatedCount);

        public override DateTimeOffset GetUtcNow() => new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Increment(ref _timerCreatedCount);
            throw new InvalidOperationException(
                "Autonomous SQL retry back-off must not wait on the application clock."
            );
        }
    }

    private sealed class TransientFakeDbException(string message) : DbException(message)
    {
        public override bool IsTransient => true;
    }

    private sealed class SentinelSecondAttemptException() : Exception("Reached second retry attempt.");

    private sealed class SimpleTableNames(string schema) : IStorageTableNames
    {
        public string GetPublishedTableName() => PostgreSqlDialect.Instance.Qualify(schema, "messaging_published");

        public string GetReceivedTableName() => PostgreSqlDialect.Instance.Qualify(schema, "messaging_received");
    }

    private sealed class FaultingConnection(Action onOpen) : DbConnection
    {
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;

        public override string Database => "test";

        public override string DataSource => "test";

        public override string ServerVersion => "1.0";

        public override ConnectionState State => ConnectionState.Closed;

        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

        public override void Close() { }

        public override void Open() => onOpen();

        public override Task OpenAsync(CancellationToken cancellationToken)
        {
            onOpen();
            return Task.CompletedTask;
        }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
            throw new NotSupportedException();

        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
    }
}
