// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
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
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_commit_and_rollback_ledger_and_messaging_outbox_atomically_via_unit_notifications(
        bool planned
    )
    {
        DateTimeOffset? sendAt = planned ? new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero) : null;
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
                            SendAt = sendAt,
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
        (await _GetOutboxDueAtAsync(publishedTable, committedSendId)).Should().Be(sendAt);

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
                            SendAt = sendAt,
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
        var cancelled = (short)NotificationSendStatus.Cancelled;
        var active = (short)RowLeaseState.Active;

        await using var explain = new NpgsqlCommand(
            $"""
            EXPLAIN (FORMAT JSON)
            SELECT id
            FROM {table}
            WHERE send_status IN ({sent}, {failed}, {unknown}, {denied}, {cancelled})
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
        "send_status IN (0, 2) AND lease_state <> {0} AND due_at <= now() AND (due_at <= now() - interval '1 hour' OR (expires_at IS NOT NULL AND expires_at <= now())) ORDER BY due_at, id",
        "ix_notification_sends_pending_abandoned",
        "due_at"
    )]
    [InlineData(
        "reference_kind = 'order' AND reference_id = '42' AND reference_id IS NOT NULL AND tenant_id = 't-plan' AND send_status IN (0, 2)",
        "ix_notification_sends_reference",
        "reference_id"
    )]
    public async Task should_bound_the_index_by_the_due_time_or_the_reference(string filter, string index, string bound)
    {
        await using var provider = await BuildServicesAsync();

        await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        // For a few rows, scanning the table or sorting a bitmap is cheaper than reading the index in order.
        await using var preferOrderedIndex = new NpgsqlCommand(
            "SET enable_seqscan = off; SET enable_bitmapscan = off; SET enable_sort = off;",
            connection
        );
        await preferOrderedIndex.ExecuteNonQueryAsync(AbortToken);

        var condition = string.Format(CultureInfo.InvariantCulture, filter, (short)RowLeaseState.Active);
#pragma warning disable CA2100 // The text is built from constants and the inline test data only.
        await using var explain = new NpgsqlCommand(
            $"EXPLAIN (FORMAT JSON) SELECT id FROM \"{HeadlessStorageDefaults.Schema}\".notification_sends WHERE {condition};",
            connection
        );
#pragma warning restore CA2100

        using var plan = JsonDocument.Parse((string)(await explain.ExecuteScalarAsync(AbortToken))!);
        var scan = plan.RootElement[0].GetProperty("Plan");
        scan.GetProperty("Index Name").GetString().Should().Be(index);
        scan.GetProperty("Index Cond").GetString().Should().Contain(bound);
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

        // For a few matching rows, scanning or sorting them is cheaper than reading an index in order. A plan still
        // sorts with these settings off when no index has the order.
        await using var preferOrderedIndex = new NpgsqlCommand(
            "SET enable_seqscan = off; SET enable_bitmapscan = off; SET enable_sort = off;",
            connection
        );
        await preferOrderedIndex.ExecuteNonQueryAsync(AbortToken);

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

    [Theory]
    [InlineData(
        "SELECT COUNT(*) FROM (SELECT 1 AS hit FROM {0} WHERE send_status = 3 ORDER BY (SELECT NULL) LIMIT 10001) AS counted;"
    )]
    [InlineData("SELECT id FROM {0} WHERE send_status = 3 ORDER BY created_at DESC, id DESC LIMIT 51;")]
    public async Task should_read_one_status_from_its_index_without_sorting(string query)
    {
        await using var provider = await BuildServicesAsync();

        await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        // For a few matching rows, scanning or sorting them is cheaper than reading an index in order. A plan still
        // sorts with these settings off when no index has the order.
        await using var preferOrderedIndex = new NpgsqlCommand(
            "SET enable_seqscan = off; SET enable_bitmapscan = off; SET enable_sort = off;",
            connection
        );
        await preferOrderedIndex.ExecuteNonQueryAsync(AbortToken);

        var table = $"\"{HeadlessStorageDefaults.Schema}\".notification_sends";
#pragma warning disable CA2100 // The text is built from constants and the inline test data only.
        await using var explain = new NpgsqlCommand(
            "EXPLAIN (FORMAT JSON) " + string.Format(CultureInfo.InvariantCulture, query, table),
            connection
        );
#pragma warning restore CA2100

        var planJson = (string)(await explain.ExecuteScalarAsync(AbortToken))!;
        planJson.Should().Contain("ix_notification_sends_status_inspect").And.NotContain("\"Sort\"");
    }

    [Fact]
    public async Task should_cap_only_the_status_that_has_more_rows_than_the_cap()
    {
        await using var provider = await BuildServicesAsync();
        await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        // Exactly the cap failed, one more than the cap sent.
        await using var insert = new NpgsqlCommand(
            $"""
            INSERT INTO "{HeadlessStorageDefaults.Schema}".notification_sends
                (id, tenant_id, event_id, notification_type, template_code, channel, recipient_kind, recipient_id,
                 send_status, created_at, updated_at)
            SELECT gen_random_uuid(), 't-cap', 'evt-' || n, 'type', 'template', 'email', 'user', 'u',
                   CASE WHEN n <= @cap THEN 3 ELSE 1 END, now(), now()
            FROM generate_series(1, 2 * @cap + 1) AS n;
            """,
            connection
        );
        insert.Parameters.AddWithValue("cap", NotificationLedgerCount.DefaultCap);
        await insert.ExecuteNonQueryAsync(AbortToken);

        using var probe = new CommandProbe(static () => Task.CompletedTask);
        var counts = await provider
            .GetRequiredService<INotificationLedgerInspector>()
            .CountAsync(new NotificationLedgerQuery { Tenant = NotificationTenantFilter.Of("t-cap") }, AbortToken);

        counts.Failed.Should().Be(new NotificationLedgerCount(NotificationLedgerCount.DefaultCap, Capped: false));
        counts.Sent.Should().Be(new NotificationLedgerCount(NotificationLedgerCount.DefaultCap, Capped: true));
        counts.Total.Capped.Should().BeTrue();
        // The same numbers come from a query that reads every row and is cut afterwards, so check the limit it sent.
        probe
            .CommandText!.Split("@CountLimit")
            .Should()
            .HaveCount(Enum.GetValues<NotificationSendStatus>().Length + 1, "every status has its own row limit");

        using var oneStatusProbe = new CommandProbe(static () => Task.CompletedTask);
        var onlyFailed = await provider
            .GetRequiredService<INotificationLedgerInspector>()
            .CountAsync(
                new NotificationLedgerQuery
                {
                    Tenant = NotificationTenantFilter.Of("t-cap"),
                    SendStatus = NotificationSendStatus.Failed,
                },
                AbortToken
            );

        onlyFailed.Total.Should().Be(counts.Failed);
        oneStatusProbe.CommandText.Should().Contain("@CountLimit").And.NotContain("@QuerySendStatus");
    }

    private async Task<DateTimeOffset?> _GetOutboxDueAtAsync(string publishedTable, Guid sendId)
    {
        await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
#pragma warning disable CA2100 // Table name comes from Messaging's IStorageTableNames, not user input.
        await using var command = new NpgsqlCommand(
            $"SELECT expires_at FROM {publishedTable} WHERE message_id = @messageId;",
            connection
        );
#pragma warning restore CA2100
        command.Parameters.AddWithValue("messageId", sendId.ToString("N"));
        await using var reader = await command.ExecuteReaderAsync(AbortToken);
        (await reader.ReadAsync(AbortToken)).Should().BeTrue();

        return await reader.IsDBNullAsync(0, AbortToken)
            ? null
            : await reader.GetFieldValueAsync<DateTimeOffset>(0, AbortToken);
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
