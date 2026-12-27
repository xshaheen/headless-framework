// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Headless.AuditLog;
using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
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

    private sealed class SqliteContextFactory(DbContextOptions<AuditStoreDbContext> options)
        : IDbContextFactory<AuditStoreDbContext>
    {
        public AuditStoreDbContext CreateDbContext() => new(options);
    }
}
