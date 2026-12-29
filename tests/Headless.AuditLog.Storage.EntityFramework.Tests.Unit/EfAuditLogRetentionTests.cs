// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics.Metrics;
using Headless.AuditLog;
using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class EfAuditLogRetentionTests : TestBase
{
    [Fact]
    public async Task should_drain_expired_audit_entries_via_retention_runner_and_emit_metrics()
    {
        // given
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync(AbortToken);

        var dbOptions = new DbContextOptionsBuilder<AuditStoreDbContext>().UseSqlite(conn).Options;
        await using (var setupDb = new AuditStoreDbContext(dbOptions))
        {
            await setupDb.Database.EnsureCreatedAsync(AbortToken);
        }

        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);

        await using (var seedDb = new AuditStoreDbContext(dbOptions))
        {
            for (var i = 0; i < 5; i++)
            {
                seedDb
                    .Set<AuditLogEntry>()
                    .Add(
                        new AuditLogEntry { Action = "entity.updated", CreatedAt = now.AddDays(-(10 + i)).UtcDateTime }
                    );
            }

            seedDb
                .Set<AuditLogEntry>()
                .Add(new AuditLogEntry { Action = "entity.created", CreatedAt = now.AddDays(-2).UtcDateTime });

            await seedDb.SaveChangesAsync(AbortToken);
        }

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IDbContextFactory<AuditStoreDbContext>>(new SqliteContextFactory(dbOptions));
        services.AddHeadlessAuditLog(setup =>
        {
            setup.UseEntityFramework<AuditStoreDbContext>();
            setup.ConfigureRetention(o =>
            {
                o.Window = TimeSpan.FromDays(7);
                o.BatchSize = 2;
                o.MaxBatchesPerRun = 2;
            });
        });

        await using var provider = services.BuildServiceProvider();
        var meterFactory = provider.GetRequiredService<IMeterFactory>();
        var auditPurgedMeasurements = new ConcurrentQueue<(long Value, string? Storage)>();
        var retentionDeletedMeasurements = new ConcurrentQueue<(long Value, string? Target)>();

        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (
                ReferenceEquals(instrument.Meter.Scope, meterFactory)
                && (
                    string.Equals(instrument.Name, AuditLogMetrics.RowsPurgedName, StringComparison.Ordinal)
                    || string.Equals(instrument.Name, "headless.retention.deleted", StringComparison.Ordinal)
                )
            )
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>(
            (instrument, value, tags, _) =>
            {
                if (string.Equals(instrument.Name, AuditLogMetrics.RowsPurgedName, StringComparison.Ordinal))
                {
                    string? storage = null;
                    foreach (var tag in tags)
                    {
                        if (string.Equals(tag.Key, AuditLogMetrics.TagStorage, StringComparison.Ordinal))
                        {
                            storage = tag.Value as string;
                        }
                    }

                    auditPurgedMeasurements.Enqueue((value, storage));
                }
                else
                {
                    string? target = null;
                    foreach (var tag in tags)
                    {
                        if (string.Equals(tag.Key, "headless.retention.target", StringComparison.Ordinal))
                        {
                            target = tag.Value as string;
                        }
                    }

                    retentionDeletedMeasurements.Enqueue((value, target));
                }
            }
        );

        var runner = provider.GetRequiredService<IRetentionRunner>();
        listener.Start();

        // when — first pass capped at 2 batches of 2 rows = 4 deleted out of 5 expired
        var first = await runner.RunAsync(AuditLogRetentionTarget.TargetName, AbortToken);

        // then
        first.Status.Should().Be(RetentionTargetStatus.Succeeded);
        first.DeletedCount.Should().Be(4);
        first.BatchesExecuted.Should().Be(2);
        first.HasMore.Should().BeTrue();
        auditPurgedMeasurements
            .Should()
            .Equal((2L, AuditLogMetrics.StorageEntityFramework), (2L, AuditLogMetrics.StorageEntityFramework));
        retentionDeletedMeasurements
            .Should()
            .ContainSingle()
            .Which.Should()
            .Be((4L, AuditLogRetentionTarget.TargetName));

        // when — second pass deletes the last expired row and keeps the fresh row
        var second = await runner.RunAsync(AuditLogRetentionTarget.TargetName, AbortToken);

        // then
        second.Status.Should().Be(RetentionTargetStatus.Succeeded);
        second.DeletedCount.Should().Be(1);
        second.BatchesExecuted.Should().Be(1);
        second.HasMore.Should().BeFalse();

        await using var verifyDb = new AuditStoreDbContext(dbOptions);
        var remaining = await verifyDb.Set<AuditLogEntry>().ToListAsync(AbortToken);
        remaining.Should().ContainSingle().Which.Action.Should().Be("entity.created");
    }

    [Fact]
    public async Task should_close_purge_window_in_finally_when_ef_purge_fails_and_return_zero_on_extreme_older_than()
    {
        // given — no AuditLogEntries table created so ExecuteDeleteAsync fails after OpenPurgeWindowAsync runs
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync(AbortToken);
        var dbOptions = new DbContextOptionsBuilder<AuditStoreDbContext>().UseSqlite(conn).Options;
        await using var metricServices = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var retention = new TrackingWindowEfRetention(
            new SqliteContextFactory(dbOptions),
            new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero)),
            new AuditLogMetrics(metricServices.GetRequiredService<IMeterFactory>())
        );

        // Extreme olderThan exceeding now - DateTimeOffset.MinValue returns 0 without throwing underflow
        (await retention.PurgeAsync(TimeSpan.MaxValue, limit: 10, AbortToken)).Should().Be(0);
        retention.Opened.Should().Be(0);

        // When ExecuteDeleteAsync throws, ClosePurgeWindowAsync still runs in finally after transaction rollback
        var act = () => retention.PurgeAsync(TimeSpan.FromDays(7), limit: 10, AbortToken);

        await act.Should().ThrowAsync<SqliteException>();
        retention.Opened.Should().Be(1);
        retention.Closed.Should().Be(1);
        retention.ClosedOutsideTransaction.Should().BeTrue();

        // Even when OpenPurgeWindowAsync itself throws (e.g. timeout after server set SESSION_CONTEXT), cleanup still runs
        retention.ThrowOnOpen = true;
        var openAct = () => retention.PurgeAsync(TimeSpan.FromDays(7), limit: 10, AbortToken);

        await openAct.Should().ThrowAsync<InvalidOperationException>().WithMessage("Open timed out");
        retention.Opened.Should().Be(2);
        retention.Closed.Should().Be(2);
        retention.ClosedOutsideTransaction.Should().BeTrue();
    }

    [Fact]
    public async Task should_keep_connection_string_backed_connection_open_for_finally_cleanup_and_close_afterward()
    {
        // given — connection-string-backed DbContext starts closed so EF owns the connection lifecycle
        var connectionString = $"Data Source=ef_retention_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        var tracker = new ConnectionLifecycleInterceptor();
        var dbOptions = new DbContextOptionsBuilder<AuditStoreDbContext>()
            .UseSqlite(connectionString)
            .AddInterceptors(tracker)
            .Options;
        await using var metricServices = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var retention = new TrackingWindowEfRetention(
            new SqliteContextFactory(dbOptions),
            new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero)),
            new AuditLogMetrics(metricServices.GetRequiredService<IMeterFactory>())
        )
        {
            ExecuteSqlOnClose = true,
        };

        // when — missing AuditLogEntries table makes ExecuteDeleteAsync fail after OpenPurgeWindowAsync
        var act = () => retention.PurgeAsync(TimeSpan.FromDays(7), limit: 10, AbortToken);

        // then — cleanup runs on the exact same open connection without reopening, and the connection closes afterward
        await act.Should().ThrowAsync<SqliteException>();
        retention.Opened.Should().Be(1);
        retention.Closed.Should().Be(1);
        retention.ClosedOutsideTransaction.Should().BeTrue();
        retention.ConnectionStateDuringClose.Should().Be(ConnectionState.Open);
        tracker.OpenedCount.Should().Be(1);
        tracker.ClosedCount.Should().Be(1);
    }

    [Fact]
    public async Task should_skip_close_purge_window_when_connection_is_no_longer_open_in_finally()
    {
        // given — connection-string-backed DbContext where the underlying connection closes during a fault
        var connectionString = $"Data Source=ef_retention_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        var tracker = new ConnectionLifecycleInterceptor();
        var dbOptions = new DbContextOptionsBuilder<AuditStoreDbContext>()
            .UseSqlite(connectionString)
            .AddInterceptors(tracker)
            .Options;
        await using var metricServices = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var retention = new TrackingWindowEfRetention(
            new SqliteContextFactory(dbOptions),
            new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero)),
            new AuditLogMetrics(metricServices.GetRequiredService<IMeterFactory>())
        )
        {
            CloseConnectionAndThrowOnOpen = true,
        };

        // when
        var act = () => retention.PurgeAsync(TimeSpan.FromDays(7), limit: 10, AbortToken);

        // then — finally does not run ClosePurgeWindowAsync or reopen a new connection
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("Connection dropped");
        retention.Opened.Should().Be(1);
        retention.Closed.Should().Be(0);
        tracker.OpenedCount.Should().Be(1);
    }

    [Fact]
    public async Task should_translate_cancelled_database_exception_to_operation_canceled_and_still_close_purge_window()
    {
        // given — simulate SQL Server reporting mid-flight cancel as DbException while token is cancelled
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync(AbortToken);

        var setupOptions = new DbContextOptionsBuilder<AuditStoreDbContext>().UseSqlite(conn).Options;
        await using (var setupDb = new AuditStoreDbContext(setupOptions))
        {
            await setupDb.Database.EnsureCreatedAsync(AbortToken);
        }

        using var cts = new CancellationTokenSource();
        var cancelFault = new FakeDbException("Operation cancelled by user.");
        var interceptor = new MidFlightCancelCommandInterceptor(cts, cancelFault);
        var dbOptions = new DbContextOptionsBuilder<AuditStoreDbContext>()
            .UseSqlite(conn)
            .AddInterceptors(interceptor)
            .Options;

        await using var metricServices = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var retention = new TrackingWindowEfRetention(
            new SqliteContextFactory(dbOptions),
            new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero)),
            new AuditLogMetrics(metricServices.GetRequiredService<IMeterFactory>())
        );

        // when — mid-flight cancel during ExecuteDeleteAsync
        var cancelAct = () => retention.PurgeAsync(TimeSpan.FromDays(7), limit: 10, cts.Token);

        // then — translated to OperationCanceledException carrying inner DbException and token, and window still closes
        var caught = await cancelAct.Should().ThrowAsync<OperationCanceledException>();
        caught.Which.CancellationToken.Should().Be(cts.Token);
        caught.Which.InnerException.Should().BeSameAs(cancelFault);
        retention.Opened.Should().Be(1);
        retention.Closed.Should().Be(1);
        retention.ClosedOutsideTransaction.Should().BeTrue();

        // when — uncancelled DbException propagates unchanged
        interceptor.CancelBeforeThrowing = false;
        var faultAct = () => retention.PurgeAsync(TimeSpan.FromDays(7), limit: 10, AbortToken);

        // then
        (await faultAct.Should().ThrowAsync<FakeDbException>()).Which.Should().BeSameAs(cancelFault);
    }

    [Fact]
    public async Task should_translate_cancelled_database_exception_to_operation_canceled_in_ef_read_audit_log()
    {
        // given
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync(AbortToken);

        var setupOptions = new DbContextOptionsBuilder<AuditStoreDbContext>().UseSqlite(conn).Options;
        await using (var setupDb = new AuditStoreDbContext(setupOptions))
        {
            await setupDb.Database.EnsureCreatedAsync(AbortToken);
        }

        using var cts = new CancellationTokenSource();
        var cancelFault = new FakeDbException("Operation cancelled by user.");
        var interceptor = new MidFlightCancelCommandInterceptor(cts, cancelFault);
        var dbOptions = new DbContextOptionsBuilder<AuditStoreDbContext>()
            .UseSqlite(conn)
            .AddInterceptors(interceptor)
            .Options;

        var reader = new EfReadAuditLog<AuditStoreDbContext>(new SqliteContextFactory(dbOptions));

        // when — mid-flight cancel during query execution
        var cancelAct = () => reader.QueryAsync(new AuditLogQuery(), cts.Token);

        // then — translated to OperationCanceledException carrying inner DbException and token
        var caught = await cancelAct.Should().ThrowAsync<OperationCanceledException>();
        caught.Which.CancellationToken.Should().Be(cts.Token);
        caught.Which.InnerException.Should().BeSameAs(cancelFault);

        // when — uncancelled DbException propagates unchanged
        interceptor.CancelBeforeThrowing = false;
        var faultAct = () => reader.QueryAsync(new AuditLogQuery(), AbortToken);

        // then
        (await faultAct.Should().ThrowAsync<FakeDbException>()).Which.Should().BeSameAs(cancelFault);
    }

    private sealed class FakeDbException(string message) : DbException(message);

    private sealed class MidFlightCancelCommandInterceptor(CancellationTokenSource cts, DbException fault)
        : DbCommandInterceptor
    {
        public bool CancelBeforeThrowing { get; set; } = true;

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (CancelBeforeThrowing)
            {
                cts.Cancel();
            }

            throw fault;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            if (CancelBeforeThrowing)
            {
                cts.Cancel();
            }

            throw fault;
        }
    }

    private sealed class TrackingWindowEfRetention(
        IDbContextFactory<AuditStoreDbContext> dbFactory,
        TimeProvider timeProvider,
        AuditLogMetrics metrics
    )
        : EfAuditLogRetention<AuditStoreDbContext>(
            dbFactory,
            Microsoft.Extensions.Options.Options.Create(new AuditLogStorageOptions()),
            timeProvider,
            metrics
        )
    {
        public int Opened { get; private set; }
        public int Closed { get; private set; }
        public bool ClosedOutsideTransaction { get; private set; }
        public ConnectionState ConnectionStateDuringClose { get; private set; }
        public bool ThrowOnOpen { get; set; }
        public bool CloseConnectionAndThrowOnOpen { get; set; }
        public bool ExecuteSqlOnClose { get; set; }

        protected override async Task OpenPurgeWindowAsync(
            AuditStoreDbContext context,
            CancellationToken cancellationToken
        )
        {
            Opened++;
            if (CloseConnectionAndThrowOnOpen)
            {
                await context.Database.GetDbConnection().CloseAsync().ConfigureAwait(false);
                throw new InvalidOperationException("Connection dropped");
            }

            if (ThrowOnOpen)
            {
                throw new InvalidOperationException("Open timed out");
            }
        }

        protected override async Task ClosePurgeWindowAsync(
            AuditStoreDbContext context,
            CancellationToken cancellationToken
        )
        {
            Closed++;
            ClosedOutsideTransaction = context.Database.CurrentTransaction is null;
            ConnectionStateDuringClose = context.Database.GetDbConnection().State;

            if (ExecuteSqlOnClose)
            {
                await context.Database.ExecuteSqlRawAsync("SELECT 1;", cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private sealed class ConnectionLifecycleInterceptor : DbConnectionInterceptor
    {
        public int OpenedCount { get; private set; }
        public int ClosedCount { get; private set; }

        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
        {
            OpenedCount++;
        }

        public override Task ConnectionOpenedAsync(
            DbConnection connection,
            ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            OpenedCount++;
            return Task.CompletedTask;
        }

        public override void ConnectionClosed(DbConnection connection, ConnectionEndEventData eventData)
        {
            ClosedCount++;
        }

        public override Task ConnectionClosedAsync(DbConnection connection, ConnectionEndEventData eventData)
        {
            ClosedCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class SqliteContextFactory(DbContextOptions<AuditStoreDbContext> options)
        : IDbContextFactory<AuditStoreDbContext>
    {
        public AuditStoreDbContext CreateDbContext() => new(options);
    }
}
