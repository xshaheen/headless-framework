// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog;
using Headless.Domain;
using Headless.EntityFramework;
using Headless.EntityFramework.Internal;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class EfStoreUpdateTests : TestBase
{
    [Fact]
    public async Task should_stamp_updated_at_instead_of_rewinding_on_stale_detached_update_in_headless_db_context()
    {
        // given two concurrent readers holding a row stamped at T1, and the first writer commits at T2
        var t0 = new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);
        var t1 = t0.AddMinutes(5);
        var t2 = t1.AddMinutes(5);
        var t3 = t2.AddMinutes(5);
        var clock = new FakeTimeProvider(t0);
        var captured = new List<(string? Before, string? After)>();
        var captureInterceptor = new ValueChangeCaptureInterceptor(captured);

        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddHeadlessDomainEventDispatcher();
        services.AddHeadlessDbContextPool<ManagedAuditedDbContext>(options =>
            options.UseSqlite(connection).AddInterceptors(captureInterceptor)
        );
        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IDbContextFactory<ManagedAuditedDbContext>>();

        var id = Guid.NewGuid();
        await using (var init = await factory.CreateDbContextAsync(AbortToken))
        {
            await init.Database.EnsureCreatedAsync(AbortToken);
            init.Add(new AuditedRecord { Id = id, Value = "v0" });
            await init.SaveChangesAsync(AbortToken);
        }

        // First update at T1 so UpdatedAt = T1 on both stale reads.
        clock.SetUtcNow(t1);
        await using (var setupUpdate = await factory.CreateDbContextAsync(AbortToken))
        {
            var row = await setupUpdate.Set<AuditedRecord>().AsNoTracking().SingleAsync(x => x.Id == id, AbortToken);
            row.Value = "v1";
            await setupUpdate.UpdateFromStoredAsync([row], AbortToken);
            await setupUpdate.SaveChangesAsync(AbortToken);
        }

        AuditedRecord firstReader;
        AuditedRecord secondReader;
        await using (var read = await factory.CreateDbContextAsync(AbortToken))
        {
            firstReader = await read.Set<AuditedRecord>().AsNoTracking().SingleAsync(x => x.Id == id, AbortToken);
            secondReader = await read.Set<AuditedRecord>().AsNoTracking().SingleAsync(x => x.Id == id, AbortToken);
        }

        firstReader.UpdatedAt.Should().Be(t1);
        secondReader.UpdatedAt.Should().Be(t1);

        // Writer 1 commits at T2.
        clock.SetUtcNow(t2);
        await using (var writer1 = await factory.CreateDbContextAsync(AbortToken))
        {
            firstReader.Value = "v2";
            await writer1.UpdateFromStoredAsync([firstReader], AbortToken);
            await writer1.SaveChangesAsync(AbortToken);
        }

        // when Writer 2 saves its stale detached copy (UpdatedAt = T1) at T3
        captured.Clear();
        clock.SetUtcNow(t3);
        await using (var writer2 = await factory.CreateDbContextAsync(AbortToken))
        {
            secondReader.Value = "v3";
            await writer2.UpdateFromStoredAsync([secondReader], AbortToken);
            await writer2.SaveChangesAsync(AbortToken);
        }

        // then UpdatedAt advances to T3 instead of rewinding to T1, and OriginalValues keeps Writer 1's value
        await using var verify = await factory.CreateDbContextAsync(AbortToken);
        var stored = await verify.Set<AuditedRecord>().AsNoTracking().SingleAsync(x => x.Id == id, AbortToken);
        stored.Value.Should().Be("v3");
        stored.UpdatedAt.Should().Be(t3);
        captured.Should().Equal(("v2", "v3"));
    }

    [Fact]
    public async Task should_keep_stored_updated_at_on_stale_detached_update_in_plain_db_context()
    {
        // given a stored row at T2 and a detached record carrying stale UpdatedAt = T1
        var t1 = new DateTimeOffset(2026, 1, 1, 10, 5, 0, TimeSpan.Zero);
        var t2 = t1.AddMinutes(5);

        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        var options = new DbContextOptionsBuilder<PlainAuditedDbContext>().UseSqlite(connection).Options;

        var id = Guid.NewGuid();
        await using (var init = new PlainAuditedDbContext(options))
        {
            await init.Database.EnsureCreatedAsync(AbortToken);
            init.Add(
                new AuditedRecord
                {
                    Id = id,
                    Value = "v2",
                    UpdatedAt = t2,
                }
            );
            await init.SaveChangesAsync(AbortToken);
        }

        var stale = new AuditedRecord
        {
            Id = id,
            Value = "v3",
            UpdatedAt = t1,
        };

        // when saved through a plain DbContext without HeadlessAuditSaveEntryProcessor
        await using (var writer = new PlainAuditedDbContext(options))
        {
            await writer.UpdateFromStoredAsync([stale], AbortToken);
            await writer.SaveChangesAsync(AbortToken);
        }

        // then the stored UpdatedAt (T2) is kept rather than rewound to T1
        await using var verify = new PlainAuditedDbContext(options);
        var stored = await verify.Set<AuditedRecord>().AsNoTracking().SingleAsync(x => x.Id == id, AbortToken);
        stored.Value.Should().Be("v3");
        stored.UpdatedAt.Should().Be(t2);
    }

    [Fact]
    public async Task should_capture_stored_old_values_for_audit_log_on_update_from_stored()
    {
        // given an audited entity saved in an earlier context
        var store = new RecordingAuditLogStore();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<AuditLogOptions>(static options => options.IsEnabled = true);
        services.AddSingleton<IAuditLogStore>(store);
        services.AddHeadlessDomainEventDispatcher();
        services.AddHeadlessDbContextPool<ManagedAuditedDbContext>(options => options.UseSqlite(connection));
        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IDbContextFactory<ManagedAuditedDbContext>>();

        var id = Guid.NewGuid();
        await using (var init = await factory.CreateDbContextAsync(AbortToken))
        {
            await init.Database.EnsureCreatedAsync(AbortToken);
            init.Add(new AuditedRecord { Id = id, Value = "v1" });
            await init.SaveChangesAsync(AbortToken);
        }

        store.Saved.Clear();

        // when a detached copy is updated through UpdateFromStoredAsync
        await using (var writer = await factory.CreateDbContextAsync(AbortToken))
        {
            var detached = new AuditedRecord { Id = id, Value = "v2" };
            await writer.UpdateFromStoredAsync([detached], AbortToken);
            await writer.SaveChangesAsync(AbortToken);
        }

        // then audit capture diffs against the stored row instead of treating originals as unknown
        var entry = store.Saved.Should().ContainSingle().Subject;
        entry.Action.Should().Be(AuditActionNames.Updated);
        entry.ChangeType.Should().Be(AuditChangeType.Updated);
        entry.ChangedFields.Should().Equal(nameof(AuditedRecord.Value));
        entry
            .OldValues.Should()
            .ContainSingle()
            .Which.Should()
            .Be(new KeyValuePair<string, object?>(nameof(AuditedRecord.Value), "v1"));
        entry
            .NewValues.Should()
            .ContainSingle()
            .Which.Should()
            .Be(new KeyValuePair<string, object?>(nameof(AuditedRecord.Value), "v2"));
    }

    private sealed class AuditedRecord : AggregateRoot<Guid>, ICreateAudit, IUpdateAudit
    {
        public string Value { get; set; } = "";
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset? UpdatedAt { get; set; }
    }

    private sealed class ManagedAuditedDbContext(DbContextOptions<ManagedAuditedDbContext> options)
        : HeadlessDbContext(options)
    {
        public override string DefaultSchema => "";

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<AuditedRecord>().IsAudited();
            base.OnModelCreating(modelBuilder);
        }
    }

    private sealed class RecordingAuditLogStore : IAuditLogStore
    {
        public List<AuditLogEntryData> Saved { get; } = [];

        public bool AddsToSavingContext => false;

        public IReadOnlyList<IAuditLogStoreEntry> Save(IReadOnlyList<AuditLogEntryData> entries, object savingContext)
        {
            Saved.AddRange(entries);
            return [.. entries.Select(static _ => NoopEntry.Instance)];
        }

        public Task<IReadOnlyList<IAuditLogStoreEntry>> SaveAsync(
            IReadOnlyList<AuditLogEntryData> entries,
            object savingContext,
            CancellationToken cancellationToken = default
        ) => Task.FromResult(Save(entries, savingContext));

        private sealed class NoopEntry : IAuditLogStoreEntry
        {
            public static readonly NoopEntry Instance = new();

            public void DiscardPendingChanges() { }

            public void ReleaseAfterCommit() { }
        }
    }

    private sealed class PlainAuditedDbContext(DbContextOptions<PlainAuditedDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<AuditedRecord>();
    }

    private sealed class ValueChangeCaptureInterceptor(List<(string? Before, string? After)> captured)
        : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (eventData.Context is not null)
            {
                foreach (var entry in eventData.Context.ChangeTracker.Entries<AuditedRecord>())
                {
                    if (entry.State == EntityState.Modified)
                    {
                        var property = entry.Property(nameof(AuditedRecord.Value));
                        captured.Add(((string?)property.OriginalValue, (string?)property.CurrentValue));
                    }
                }
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}
