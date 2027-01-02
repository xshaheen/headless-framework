// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Xml.Linq;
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
            "u-sql",
            AbortToken
        );
        stored.Should().NotBeNull();
        stored!.SendStatus.Should().Be(NotificationSendStatus.Pending);

        (await _CountOutboxMessagesAsync(publishedTable, committedSendId)).Should().Be(1);
        (await _GetOutboxDueAtAsync(publishedTable, committedSendId)).Should().Be(sendAt);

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
        var cancelled = (short)NotificationSendStatus.Cancelled;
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
                    WHERE [SendStatus] IN ({sent}, {failed}, {unknown}, {denied}, {cancelled})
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

    [Fact]
    public async Task should_seek_due_sends_only_when_sweeping()
    {
        await using var provider = await BuildServicesAsync();

        await provider.GetRequiredService<INotificationAbandonmentSweeper>().SweepAsync(AbortToken);

        (await _ReadSeekColumnsAsync("%@AbandonmentTimeout%", "IX_NotificationSends_PendingAbandoned"))
            .Should()
            .Contain("DueAt");
    }

    [Fact]
    public async Task should_not_deadlock_when_sweeps_read_the_due_times_that_workers_move()
    {
        await using var provider = await BuildServicesAsync();
        var before = await _CountDeadlocksAsync();

        await RunConcurrentSweepsAndPostponesAsync(provider);

        // The store tries a deadlock victim again, so only the server's own count shows that one happened.
        (await _CountDeadlocksAsync()).Should().Be(before);
    }

    [Fact]
    public async Task should_seek_the_reference_when_cancelling()
    {
        await using var provider = await BuildServicesAsync();

        await provider
            .GetRequiredService<INotificationDispatcher>()
            .CancelAsync(new NotificationReference("order", "o-plan"), AbortToken);

        (await _ReadSeekColumnsAsync("%CancelRequested] = CASE%", "IX_NotificationSends_Reference"))
            .Should()
            .Contain(["ReferenceKind", "ReferenceId"]);
    }

    [Theory]
    [InlineData(
        "AND [ReferenceKind] = @kind AND [ReferenceId] = @id AND [ReferenceId] IS NOT NULL",
        "IX_NotificationSends_Reference"
    )]
    [InlineData("", "IX_NotificationSends_TenantInspect")]
    public async Task should_seek_an_index_and_not_sort_when_listing_sends(string referenceFilter, string index)
    {
        await using var provider = await BuildServicesAsync();

        await using var connection = new SqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        await using (var xmlOn = new SqlCommand("SET STATISTICS XML ON;", connection))
        {
            await xmlOn.ExecuteNonQueryAsync(AbortToken);
        }

        // FORCESEEK fails the query when no index can seek on the predicate, whatever the table size.
#pragma warning disable CA2100 // The text is built from constants and the inline test data only.
        await using var query = new SqlCommand(
            $"""
            SELECT TOP (51) [Id]
            FROM [{HeadlessStorageDefaults.Schema}].[NotificationSends] WITH (FORCESEEK, INDEX({index}))
            WHERE [TenantId] = @tenant {referenceFilter}
            ORDER BY [CreatedAt] DESC, [Id] DESC;
            """,
            connection
        );
#pragma warning restore CA2100
        query.Parameters.Add(new SqlParameter("tenant", SqlDbType.NVarChar, 128) { Value = "t-plan" });
        query.Parameters.Add(new SqlParameter("kind", SqlDbType.NVarChar, 64) { Value = "receipt" });
        query.Parameters.Add(new SqlParameter("id", SqlDbType.NVarChar, 256) { Value = "42" });

        string? planXml = null;
        await using (var reader = await query.ExecuteReaderAsync(AbortToken))
        {
            do
            {
                while (await reader.ReadAsync(AbortToken))
                {
                    if (reader.GetValue(0) is string xml && xml.Contains("ShowPlanXML", StringComparison.Ordinal))
                    {
                        planXml = xml;
                    }
                }
            } while (await reader.NextResultAsync(AbortToken));
        }

        planXml.Should().Contain("Index Seek").And.NotContain("PhysicalOp=\"Sort\"");
    }

    [Theory]
    [InlineData(
        "SELECT COUNT(*) FROM (SELECT 1 AS hit FROM {0} WHERE [SendStatus] = 3 ORDER BY (SELECT NULL) OFFSET 0 ROWS FETCH NEXT 10001 ROWS ONLY) AS counted;"
    )]
    [InlineData("SELECT TOP (51) [Id] FROM {0} WHERE [SendStatus] = 3 ORDER BY [CreatedAt] DESC, [Id] DESC;")]
    public async Task should_read_one_status_from_its_index_without_sorting(string text)
    {
        await using var provider = await BuildServicesAsync();

        await using var connection = new SqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        await using (var xmlOn = new SqlCommand("SET STATISTICS XML ON;", connection))
        {
            await xmlOn.ExecuteNonQueryAsync(AbortToken);
        }

        // FORCESEEK fails the query when the index cannot seek on the predicate, whatever the table size.
        var table =
            $"[{HeadlessStorageDefaults.Schema}].[NotificationSends] WITH (FORCESEEK, INDEX(IX_NotificationSends_StatusInspect))";
#pragma warning disable CA2100 // The text is built from constants and the inline test data only.
        await using var query = new SqlCommand(string.Format(CultureInfo.InvariantCulture, text, table), connection);
#pragma warning restore CA2100

        string? planXml = null;
        await using (var reader = await query.ExecuteReaderAsync(AbortToken))
        {
            do
            {
                while (await reader.ReadAsync(AbortToken))
                {
                    if (reader.GetValue(0) is string xml && xml.Contains("ShowPlanXML", StringComparison.Ordinal))
                    {
                        planXml = xml;
                    }
                }
            } while (await reader.NextResultAsync(AbortToken));
        }

        planXml.Should().Contain("Index Seek").And.NotContain("PhysicalOp=\"Sort\"");
    }

    [Fact]
    public async Task should_cap_only_the_status_that_has_more_rows_than_the_cap()
    {
        await using var provider = await BuildServicesAsync();
        await using var connection = new SqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        // Exactly the cap failed, one more than the cap sent.
        await using var insert = new SqlCommand(
            $"""
            WITH digits AS (SELECT v FROM (VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) AS d(v)),
            numbers AS (
                SELECT TOP (2 * @cap + 1) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM digits a CROSS JOIN digits b CROSS JOIN digits c CROSS JOIN digits d CROSS JOIN digits e
            )
            INSERT INTO [{HeadlessStorageDefaults.Schema}].[NotificationSends]
                ([Id], [TenantId], [EventId], [NotificationType], [TemplateCode], [Channel], [RecipientKind],
                 [RecipientId], [SendStatus], [CreatedAt], [UpdatedAt])
            SELECT NEWID(), N't-cap', CONCAT(N'evt-', n), N'type', N'template', N'email', N'user', N'u',
                   CASE WHEN n <= @cap THEN 3 ELSE 1 END, SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET()
            FROM numbers;
            """,
            connection
        );
        insert.Parameters.Add(new SqlParameter("cap", SqlDbType.Int) { Value = NotificationLedgerCount.DefaultCap });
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

    [Fact]
    public async Task should_not_report_locked_ledger_row_as_missing_on_get_by_id_or_key()
    {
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
        });

        await using var provider = services.BuildServiceProvider();
        await new SchemaRunner(provider.GetServices<SchemaContribution>()).ApplyAsync(AbortToken);

        var dispatcher = provider.GetRequiredService<INotificationDispatcher>();
        var inspector = provider.GetRequiredService<INotificationLedgerInspector>();

        var eventId = $"evt-locked-{Guid.NewGuid():N}";
        var dispatched = await dispatcher.DispatchAsync(
            new NotificationRequest
            {
                TenantId = "t-lock",
                EventId = eventId,
                NotificationType = "orders.shipped",
                TemplateCode = "order_shipped",
                Channels = [NotificationChannels.Email],
                Recipients = [new NotificationRecipient { Kind = "user", Id = "u-lock" }],
            },
            AbortToken
        );
        var sendId = dispatched.Entries.Should().ContainSingle().Subject.SendId!.Value;

        var table = $"[{HeadlessStorageDefaults.Schema}].[NotificationSends]";

        async Task<NotificationSendRecord?> readWhileRowLockedAsync(Func<Task<NotificationSendRecord?>> read)
        {
            await using var holder = new SqlConnection(Fixture.ConnectionString);
            await holder.OpenAsync(AbortToken);
            await using var transaction = (SqlTransaction)await holder.BeginTransactionAsync(AbortToken);

            // The value has to change: SQL Server may let a read pass the lock of an update that changes nothing.
            short holderSession;
#pragma warning disable CA2100 // Table name is built from a constant default schema and table identifier.
            await using (
                var lockCmd = new SqlCommand(
                    $"UPDATE {table} SET [AttemptCount] = [AttemptCount] + 1 WHERE [Id] = @id; SELECT @@SPID;",
                    holder,
                    transaction
                )
            )
#pragma warning restore CA2100
            {
                lockCmd.Parameters.Add(new SqlParameter("id", SqlDbType.UniqueIdentifier) { Value = sendId });
                holderSession = Convert.ToInt16(
                    await lockCmd.ExecuteScalarAsync(AbortToken),
                    CultureInfo.InvariantCulture
                );
            }

            var readTask = read();

            await using var waiter = new SqlConnection(Fixture.ConnectionString);
            await waiter.OpenAsync(AbortToken);
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);

            var waitBlocked = Task.Run(
                async () =>
                {
                    await using var cmd = new SqlCommand(
                        """
                        WHILE NOT EXISTS (SELECT 1 FROM sys.dm_exec_requests WHERE blocking_session_id = @holder)
                            WAITFOR DELAY '00:00:00.010';
                        SELECT 1;
                        """,
                        waiter
                    );
                    cmd.Parameters.Add(new SqlParameter("holder", SqlDbType.SmallInt) { Value = holderSession });
                    await cmd.ExecuteScalarAsync(waitCts.Token);
                },
                AbortToken
            );

            var firstDone = await Task.WhenAny(waitBlocked, readTask);
            await waitCts.CancelAsync();
            try
            {
                await waitBlocked;
            }
            catch (OperationCanceledException) when (waitCts.IsCancellationRequested)
            {
                // Expected if the read skipped the locked row (READPAST) and finished before waiting.
            }
            catch (SqlException) when (waitCts.IsCancellationRequested)
            {
                // SQL Server surfaces cancelled commands as SqlException.
            }

            await transaction.RollbackAsync(AbortToken);

            var record = await readTask;
            record.Should().NotBeNull();
            firstDone.Should().BeSameAs(waitBlocked);
            return record;
        }

        var byId = await readWhileRowLockedAsync(() => inspector.GetByIdAsync(sendId, AbortToken).AsTask());
        byId!.Id.Should().Be(sendId);

        var byKey = await readWhileRowLockedAsync(() =>
            inspector
                .GetByKeyAsync("t-lock", eventId, NotificationChannels.Email, "user", "u-lock", AbortToken)
                .AsTask()
        );
        byKey!.Id.Should().Be(sendId);
    }

    /// <summary>
    /// The columns an index seek is bounded by, from the plan the server cached for the statement the store
    /// sent.
    /// </summary>
    private async Task<IReadOnlyList<string>> _ReadSeekColumnsAsync(string statement, string index)
    {
        await using var connection = new SqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = new SqlCommand(
            """
            SELECT p.query_plan
            FROM sys.dm_exec_query_stats AS s
            CROSS APPLY sys.dm_exec_sql_text(s.sql_handle) AS t
            CROSS APPLY sys.dm_exec_query_plan(s.plan_handle) AS p
            WHERE t.text LIKE @statement ESCAPE '\' AND t.text NOT LIKE '%dm_exec_query_stats%';
            """,
            connection
        );
        command.Parameters.Add(new SqlParameter("statement", SqlDbType.NVarChar, 400) { Value = statement });

        List<string> columns = [];
        await using var reader = await command.ExecuteReaderAsync(AbortToken);
        while (await reader.ReadAsync(AbortToken))
        {
            var plan = XDocument.Parse(reader.GetString(0));
            columns.AddRange(
                plan.Descendants()
                    .Where(scan =>
                        scan.Name.LocalName is "IndexScan"
                        && scan.Elements()
                            .Any(e =>
                                e.Name.LocalName is "Object"
                                && string.Equals((string?)e.Attribute("Index"), $"[{index}]", StringComparison.Ordinal)
                            )
                    )
                    .Descendants()
                    .Where(static e => e.Name.LocalName is "RangeColumns")
                    .Descendants()
                    .Where(static e => e.Name.LocalName is "ColumnReference")
                    .Select(static e => (string)e.Attribute("Column")!)
            );
        }

        return columns;
    }

    private async Task<long> _CountDeadlocksAsync()
    {
        await using var connection = new SqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = new SqlCommand(
            "SELECT cntr_value FROM sys.dm_os_performance_counters WHERE counter_name = 'Number of Deadlocks/sec' AND instance_name = '_Total';",
            connection
        );

        return Convert.ToInt64(await command.ExecuteScalarAsync(AbortToken), CultureInfo.InvariantCulture);
    }

    private async Task<DateTimeOffset?> _GetOutboxDueAtAsync(string publishedTable, Guid sendId)
    {
        await using var connection = new SqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
#pragma warning disable CA2100 // Table name comes from Messaging's IStorageTableNames, not user input.
        await using var command = new SqlCommand(
            $"SELECT [ExpiresAt] FROM {publishedTable} WHERE [MessageId] = @messageId;",
            connection
        );
#pragma warning restore CA2100
        command.Parameters.Add(new SqlParameter("messageId", SqlDbType.NVarChar, 200) { Value = sendId.ToString("N") });
        await using var reader = await command.ExecuteReaderAsync(AbortToken);
        (await reader.ReadAsync(AbortToken)).Should().BeTrue();

        return await reader.IsDBNullAsync(0, AbortToken)
            ? null
            : await reader.GetFieldValueAsync<DateTimeOffset>(0, AbortToken);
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
