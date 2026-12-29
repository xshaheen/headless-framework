// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Fencing;
using Headless.Hosting;
using Headless.Hosting.Schema;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Notifications;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

[Collection<SqlServerNotificationLedgerFixture>]
public sealed class SqlServerNotificationLedgerConformanceTests(SqlServerNotificationLedgerFixture fixture)
    : NotificationLedgerConformanceTests<SqlServerNotificationLedgerFixture>(fixture)
{
    [Fact]
    public async Task should_commit_and_rollback_ledger_and_messaging_outbox_atomically_via_unit_notifications()
    {
        var observer = new RecordingObserver();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(m =>
        {
            m.UseInMemory();
            m.UseSqlServer(Fixture.PooledConnectionString);
        });
        services.AddHeadlessNotifications(setup =>
        {
            Fixture.ConfigureNotifications(setup);
            setup.UseMessagingDelivery();
            setup.Services.AddSingleton<INotificationSendObserver>(observer);
        });

        await using var provider = services.BuildServiceProvider();
        await new SchemaRunner(provider.GetServices<SchemaContribution>()).ApplyAsync(AbortToken);

        var uowFactory = provider.GetRequiredService<IUnitOfWorkFactory>();
        var inspector = provider.GetRequiredService<INotificationLedgerInspector>();
        var publishedTable = provider.GetRequiredService<IStorageTableNames>().GetPublishedTableName();

        // 1. Committed unit persists both ledger row and Messaging outbox row and notifies observer after commit.
        var committedEventId = $"evt-atomic-{Guid.NewGuid():N}";
        Guid committedSendId = default!;

        await using (var connection = new SqlConnection(Fixture.ConnectionString))
        {
            await connection.OpenAsync(AbortToken);
            await uowFactory.RunAsync(
                connection,
                async (unit, _) =>
                {
                    var dispatched = await unit.Notifications.DispatchAsync(
                        new NotificationRequest
                        {
                            EventId = committedEventId,
                            NotificationType = "orders.shipped",
                            TemplateCode = "order_shipped",
                            Channels = [NotificationChannels.Email],
                            Recipients = [new NotificationRecipient { Kind = "user", Id = "u-sql" }],
                        },
                        AbortToken
                    );

                    var entry = dispatched
                        .Entries.Should()
                        .ContainSingle(e => e.Outcome == NotificationDispatchOutcome.Enqueued)
                        .Subject;
                    committedSendId = entry.SendId!.Value;
                    observer.DispatchedEventIds.Should().NotContain(committedEventId);
                },
                AbortToken
            );
        }

        observer.DispatchedEventIds.Should().Contain(committedEventId);

        var stored = await inspector.GetByKeyAsync(
            null,
            committedEventId,
            NotificationChannels.Email,
            "user",
            "u-sql",
            AbortToken
        );
        stored.Should().NotBeNull();
        stored!.SendStatus.Should().Be(NotificationSendStatus.Pending);

        (await _CountOutboxMessagesAsync(publishedTable, committedSendId)).Should().Be(1);

        // 2. Rolled-back unit leaves neither ledger row nor outbox row and never notifies observer.
        var rolledBackEventId = $"evt-rollback-{Guid.NewGuid():N}";
        Guid rolledBackSendId = default!;

        await using (var connection = new SqlConnection(Fixture.ConnectionString))
        {
            await connection.OpenAsync(AbortToken);
            await uowFactory.RunAsync(
                connection,
                async (unit, _) =>
                {
                    var dispatched = await unit.Notifications.DispatchAsync(
                        new NotificationRequest
                        {
                            EventId = rolledBackEventId,
                            NotificationType = "orders.shipped",
                            TemplateCode = "order_shipped",
                            Channels = [NotificationChannels.Email],
                            Recipients = [new NotificationRecipient { Kind = "user", Id = "u-sql-rb" }],
                        },
                        AbortToken
                    );

                    rolledBackSendId = dispatched.Entries.Single().SendId!.Value;
                    await unit.RollbackAsync();
                },
                AbortToken
            );
        }

        observer.DispatchedEventIds.Should().NotContain(rolledBackEventId);
        (await inspector.GetByIdAsync(rolledBackSendId, AbortToken)).Should().BeNull();
        (await _CountOutboxMessagesAsync(publishedTable, rolledBackSendId)).Should().Be(0);
    }

    [Fact]
    public async Task should_seek_filtered_retention_index_and_avoid_deadlocks_under_rcsi_off_concurrent_callbacks()
    {
        await using var provider = await BuildServicesAsync(setup =>
            setup.ConfigureOptions(o =>
            {
                o.Retention.Window = TimeSpan.FromDays(7);
                o.Retention.BatchSize = 50;
                o.Retention.MaxBatchesPerRun = 5;
            })
        );

        var store = provider.GetRequiredService<INotificationLedgerInspector>();
        _ = store;

        await using var connection = new SqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        // Verify RCSI is OFF (SQL Server default) for this database.
        await using (
            var rcsiCmd = new SqlCommand(
                "SELECT is_read_committed_snapshot_on FROM sys.databases WHERE name = DB_NAME();",
                connection
            )
        )
        {
            Convert
                .ToBoolean(await rcsiCmd.ExecuteScalarAsync(AbortToken), CultureInfo.InvariantCulture)
                .Should()
                .BeFalse();
        }

        // Verify FORCESEEK hits IX_NotificationSends_Retention.
        var table = $"[{HeadlessStorageDefaults.Schema}].[NotificationSends]";
        var sent = (short)NotificationSendStatus.Sent;
        var failed = (short)NotificationSendStatus.Failed;
        var unknown = (short)NotificationSendStatus.Unknown;
        var denied = (short)NotificationSendStatus.Denied;
        var active = (short)RowLeaseState.Active;

        await using (var xmlOn = new SqlCommand("SET STATISTICS XML ON;", connection))
        {
            await xmlOn.ExecuteNonQueryAsync(AbortToken);
        }

        string? planXml = null;
        try
        {
            await using var query = new SqlCommand(
                $"""
                DECLARE @now datetimeoffset(7) = SYSUTCDATETIME();
                WITH doomed AS (
                    SELECT TOP (50) *
                    FROM {table} WITH (FORCESEEK, UPDLOCK, READPAST, ROWLOCK, READCOMMITTEDLOCK)
                    WHERE [SendStatus] IN ({sent}, {failed}, {unknown}, {denied})
                      AND [LeaseState] <> {active}
                      AND [UpdatedAt] <= DATEADD(day, -7, @now)
                )
                DELETE FROM doomed;
                """,
                connection
            );

            await using var reader = await query.ExecuteReaderAsync(AbortToken);
            do
            {
                while (await reader.ReadAsync(AbortToken))
                {
                    if (
                        reader.FieldCount == 1
                        && reader.GetValue(0) is string xml
                        && xml.Contains("ShowPlanXML", StringComparison.Ordinal)
                    )
                    {
                        planXml = xml;
                    }
                }
            } while (await reader.NextResultAsync(AbortToken));
        }
        finally
        {
            await using var xmlOff = new SqlCommand("SET STATISTICS XML OFF;", connection);
            await xmlOff.ExecuteNonQueryAsync(CancellationToken.None);
        }

        planXml.Should().NotBeNull();
        planXml.Should().Contain("IX_NotificationSends_Retention").And.Contain("Index Seek");

        // Concurrent callback updates on live rows + retention purge of aged rows under RCSI = OFF must not deadlock.
        await RunConcurrentCallbacksAndPurgeAsync(provider);
    }

    private async Task<long> _CountOutboxMessagesAsync(string publishedTable, Guid sendId)
    {
        await using var connection = new SqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
#pragma warning disable CA2100 // Table name comes from Messaging's IStorageTableNames, not user input.
        await using var command = new SqlCommand(
            $"SELECT COUNT(*) FROM {publishedTable} WHERE [MessageId] = @messageId;",
            connection
        );
#pragma warning restore CA2100
        command.Parameters.Add(new SqlParameter("messageId", SqlDbType.NVarChar, 200) { Value = sendId.ToString("N") });

        return Convert.ToInt64(await command.ExecuteScalarAsync(AbortToken), CultureInfo.InvariantCulture);
    }

    private sealed class RecordingObserver : INotificationSendObserver
    {
        public List<string> DispatchedEventIds { get; } = [];

        public ValueTask OnDispatchedAsync(
            NotificationRequest request,
            NotificationDispatchResult result,
            CancellationToken cancellationToken
        )
        {
            DispatchedEventIds.Add(result.EventId);

            return ValueTask.CompletedTask;
        }
    }
}
