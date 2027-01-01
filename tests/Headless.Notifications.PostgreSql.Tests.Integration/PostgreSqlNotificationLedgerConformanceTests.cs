// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Hosting;
using Headless.Hosting.Schema;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Notifications;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Tests;

[Collection<PostgreSqlNotificationLedgerFixture>]
public sealed class PostgreSqlNotificationLedgerConformanceTests(PostgreSqlNotificationLedgerFixture fixture)
    : NotificationLedgerConformanceTests<PostgreSqlNotificationLedgerFixture>(fixture)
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
            m.UsePostgreSql(Fixture.PooledConnectionString);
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

        await using (var connection = new NpgsqlConnection(Fixture.ConnectionString))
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
                            Recipients = [new NotificationRecipient { Kind = "user", Id = "u-pg" }],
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
            "u-pg",
            AbortToken
        );
        stored.Should().NotBeNull();
        stored!.SendStatus.Should().Be(NotificationSendStatus.Pending);

        (await _CountOutboxMessagesAsync(publishedTable, committedSendId)).Should().Be(1);

        // 2. Rolled-back unit leaves neither ledger row nor outbox row and never notifies observer.
        var rolledBackEventId = $"evt-rollback-{Guid.NewGuid():N}";
        Guid rolledBackSendId = default!;

        await using (var connection = new NpgsqlConnection(Fixture.ConnectionString))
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
                            Recipients = [new NotificationRecipient { Kind = "user", Id = "u-pg-rb" }],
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
    public async Task should_use_filtered_retention_index_in_postgresql_query_plan()
    {
        await using var provider = await BuildServicesAsync();

        await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        await using var disableSeqScan = new NpgsqlCommand("SET enable_seqscan = off;", connection);
        await disableSeqScan.ExecuteNonQueryAsync(AbortToken);

        var table = $"\"{HeadlessStorageDefaults.Schema}\".notification_sends";
        var sent = (short)NotificationSendStatus.Sent;
        var failed = (short)NotificationSendStatus.Failed;
        var unknown = (short)NotificationSendStatus.Unknown;
        var denied = (short)NotificationSendStatus.Denied;
        var active = (short)RowLeaseState.Active;

        await using var explain = new NpgsqlCommand(
            $"""
            EXPLAIN (FORMAT JSON)
            SELECT id
            FROM {table}
            WHERE send_status IN ({sent}, {failed}, {unknown}, {denied})
              AND lease_state <> {active}
              AND updated_at <= clock_timestamp() - interval '7 days'
            LIMIT 500
            FOR UPDATE SKIP LOCKED;
            """,
            connection
        );

        var planJson = (string)(await explain.ExecuteScalarAsync(AbortToken))!;
        planJson.Should().Contain("ix_notification_sends_retention");
    }

    [Theory]
    [InlineData(
        "AND reference_kind = 'receipt' AND reference_id = '42' AND reference_id IS NOT NULL",
        "ix_notification_sends_reference"
    )]
    [InlineData("", "ix_notification_sends_tenant_inspect")]
    public async Task should_list_sends_from_an_index_without_sorting(string referenceFilter, string index)
    {
        await using var provider = await BuildServicesAsync();

        await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        // The table holds a few rows, which a sequential scan always reads faster.
        await using var disableSeqScan = new NpgsqlCommand("SET enable_seqscan = off;", connection);
        await disableSeqScan.ExecuteNonQueryAsync(AbortToken);

        await using var explain = new NpgsqlCommand(
            $"""
            EXPLAIN (FORMAT JSON)
            SELECT id
            FROM "{HeadlessStorageDefaults.Schema}".notification_sends
            WHERE tenant_id = 't-plan' {referenceFilter}
            ORDER BY created_at DESC, id DESC
            LIMIT 51;
            """,
            connection
        );

        var planJson = (string)(await explain.ExecuteScalarAsync(AbortToken))!;
        planJson.Should().Contain(index).And.NotContain("\"Sort\"");
    }

    private async Task<long> _CountOutboxMessagesAsync(string publishedTable, Guid sendId)
    {
        await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
#pragma warning disable CA2100 // Table name comes from Messaging's IStorageTableNames, not user input.
        await using var command = new NpgsqlCommand(
            $"SELECT COUNT(*) FROM {publishedTable} WHERE message_id = @messageId;",
            connection
        );
#pragma warning restore CA2100
        command.Parameters.AddWithValue("messageId", sendId.ToString("N"));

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
