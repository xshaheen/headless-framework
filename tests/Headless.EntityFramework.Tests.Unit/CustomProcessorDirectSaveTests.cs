// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog;
using Headless.Domain;
using Headless.EntityFramework;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// A custom <see cref="IHeadlessSaveEntryProcessor"/> can add new entities or mutate CLR properties during
/// a direct (non-transactional) save. Those additions and mutations must be reflected in both audit-log
/// capture and <c>HasLocalizedSearchColumn</c> synchronization.
/// </summary>
public sealed class CustomProcessorDirectSaveTests : TestBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_audit_entity_added_by_custom_processor_on_direct_save(bool synchronous)
    {
        // given: saving an unaudited trigger entity; the custom processor adds an audited companion entity
        await using var harness = await Harness.CreateAsync(ProcessorMode.AddAuditedCompanion);
        var db = harness.CreateContext();
        var trigger = new UnauditedTrigger { Id = Guid.CreateVersion7(), Label = "go" };
        db.Triggers.Add(trigger);

        // when
        _ = synchronous ? db.SaveChanges() : await db.SaveChangesAsync(AbortToken);

        // then
        var companions = await harness.CreateContext().AuditedItems.AsNoTracking().ToListAsync(AbortToken);
        companions.Should().ContainSingle().Which.Name.Should().Be("added-by-processor");
        harness
            .AuditStore.Saved.Should()
            .ContainSingle(entry =>
                string.Equals(entry.EntityId, companions[0].Id.ToString(), StringComparison.Ordinal)
                && entry.ChangeType == AuditChangeType.Created
            );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_audit_unchanged_entity_mutated_by_custom_processor_on_direct_save(bool synchronous)
    {
        // given: an audited item is tracked Unchanged alongside an unaudited trigger
        await using var harness = await Harness.CreateAsync(ProcessorMode.MutateTrackedAuditedItem);
        var seedDb = harness.CreateContext();
        var existing = new AuditedItem { Id = Guid.CreateVersion7(), Name = "before" };
        seedDb.AuditedItems.Add(existing);
        await seedDb.SaveChangesAsync(AbortToken);
        harness.AuditStore.Saved.Clear();

        var db = harness.CreateContext();
        _ = await db.AuditedItems.SingleAsync(x => x.Id == existing.Id, AbortToken);
        db.Triggers.Add(new UnauditedTrigger { Id = Guid.CreateVersion7(), Label = "go" });

        // when
        _ = synchronous ? db.SaveChanges() : await db.SaveChangesAsync(AbortToken);

        // then
        var reloaded = await harness
            .CreateContext()
            .AuditedItems.AsNoTracking()
            .SingleAsync(x => x.Id == existing.Id, AbortToken);
        reloaded.Name.Should().Be("mutated-by-processor");
        harness
            .AuditStore.Saved.Should()
            .ContainSingle(entry =>
                string.Equals(entry.EntityId, existing.Id.ToString(), StringComparison.Ordinal)
                && entry.ChangeType == AuditChangeType.Updated
                && entry.ChangedFields != null
                && entry.ChangedFields.Contains(nameof(AuditedItem.Name))
            );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_sync_localized_search_columns_for_entities_mutated_and_added_by_custom_processor_on_direct_save(
        bool synchronous
    )
    {
        // given: auditing disabled (pure direct save); custom processor mutates an existing LocalizedText
        // property and adds a second localized entity
        await using var harness = await Harness.CreateAsync(ProcessorMode.MutateAndAddLocalized, enableAudit: false);
        var seedDb = harness.CreateContext();
        var existing = new LocalizedProduct
        {
            Id = Guid.CreateVersion7(),
            Title = new LocalizedText([new KeyValuePair<string, string>("en", "Old Title")]),
        };
        seedDb.Products.Add(existing);
        await seedDb.SaveChangesAsync(AbortToken);

        var db = harness.CreateContext();
        var tracked = await db.Products.SingleAsync(x => x.Id == existing.Id, AbortToken);
        tracked.Tag = "trigger-update";

        // when
        _ = synchronous ? db.SaveChanges() : await db.SaveChangesAsync(AbortToken);

        // then
        var all = await harness.CreateContext().Products.AsNoTracking().ToListAsync(AbortToken);
        all.Should().HaveCount(2);

        var updated = all.Single(x => x.Id == existing.Id);
        updated.TitleSearch.Should().Be(updated.Title.ToSearchText());

        var added = all.Single(x => x.Id != existing.Id);
        added.TitleSearch.Should().Be(added.Title.ToSearchText());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_audit_and_sync_localized_search_for_custom_processor_changes_in_caller_owned_transaction(
        bool synchronous
    )
    {
        // given: caller owns the transaction, so post-processor capture and localized search sync run after drain
        await using var harness = await Harness.CreateAsync(ProcessorMode.MutateAndAddLocalized, enableAudit: true);
        var seedDb = harness.CreateContext();
        var existing = new LocalizedProduct
        {
            Id = Guid.CreateVersion7(),
            Title = new LocalizedText([new KeyValuePair<string, string>("en", "Old Title")]),
        };
        seedDb.Products.Add(existing);
        await seedDb.SaveChangesAsync(AbortToken);
        harness.AuditStore.Saved.Clear();

        var db = harness.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync(AbortToken);
        var tracked = await db.Products.SingleAsync(x => x.Id == existing.Id, AbortToken);
        tracked.Tag = "trigger-update";

        // when
        _ = synchronous ? db.SaveChanges() : await db.SaveChangesAsync(AbortToken);
        await transaction.CommitAsync(AbortToken);

        // then: both mutated and processor-added products have synced search columns and one audit row each
        var all = await harness.CreateContext().Products.AsNoTracking().ToListAsync(AbortToken);
        all.Should().HaveCount(2);

        var updated = all.Single(x => x.Id == existing.Id);
        updated.TitleSearch.Should().Be(updated.Title.ToSearchText());

        var added = all.Single(x => x.Id != existing.Id);
        added.TitleSearch.Should().Be(added.Title.ToSearchText());

        harness.AuditStore.Saved.Should().HaveCount(2);
        harness
            .AuditStore.Saved.Should()
            .ContainSingle(entry =>
                string.Equals(entry.EntityId, updated.Id.ToString(), StringComparison.Ordinal)
                && entry.ChangeType == AuditChangeType.Updated
                && entry.ChangedFields != null
                && entry.ChangedFields.Contains(nameof(LocalizedProduct.Title))
                && entry.ChangedFields.Contains(nameof(LocalizedProduct.TitleSearch))
            );
        harness
            .AuditStore.Saved.Should()
            .ContainSingle(entry =>
                string.Equals(entry.EntityId, added.Id.ToString(), StringComparison.Ordinal)
                && entry.ChangeType == AuditChangeType.Created
            );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_capture_audit_rows_only_once_on_self_transactional_audited_save_with_custom_processor(
        bool synchronous
    )
    {
        // given: an audited entity with a transformed sensitive property forces a self-opened transaction
        // when a custom processor is registered (with no handled domain events or integration events)
        var transformCalls = 0;
        await using var harness = await Harness.CreateAsync(
            ProcessorMode.NoOp,
            enableAudit: true,
            sensitiveValueTransformer: context =>
            {
                transformCalls++;
                return $"masked:{context.Value}";
            }
        );
        var db = harness.CreateContext();
        var item = new AuditedItem { Id = Guid.CreateVersion7(), Name = "secret" };
        db.AuditedItems.Add(item);

        // when
        _ = synchronous ? db.SaveChanges() : await db.SaveChangesAsync(AbortToken);

        // then: audit capture ran once (not twice across pre-transaction and post-drain paths)
        transformCalls.Should().Be(1);
        harness
            .AuditStore.Saved.Should()
            .ContainSingle(entry =>
                string.Equals(entry.EntityId, item.Id.ToString(), StringComparison.Ordinal)
                && entry.ChangeType == AuditChangeType.Created
            );
    }

    private enum ProcessorMode
    {
        NoOp,
        AddAuditedCompanion,
        MutateTrackedAuditedItem,
        MutateAndAddLocalized,
    }

    public sealed class UnauditedTrigger : Entity<Guid>
    {
        public string Label { get; set; } = "";
    }

    public sealed class AuditedItem : Entity<Guid>
    {
        public string Name { get; set; } = "";
    }

    public sealed class LocalizedProduct : Entity<Guid>
    {
        public string Tag { get; set; } = "";

        public LocalizedText Title { get; set; } = LocalizedText.Empty;

        public string? TitleSearch { get; set; }
    }

    public sealed class DirectSaveDbContext(DbContextOptions options) : HeadlessDbContext(options)
    {
        public DbSet<UnauditedTrigger> Triggers => Set<UnauditedTrigger>();

        public DbSet<AuditedItem> AuditedItems => Set<AuditedItem>();

        public DbSet<LocalizedProduct> Products => Set<LocalizedProduct>();

        public override string DefaultSchema => "";

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<AuditedItem>(entity =>
            {
                entity.IsAudited();
                entity.Property(x => x.Name).IsAuditSensitive(SensitiveDataStrategy.Transform);
            });
            modelBuilder
                .Entity<LocalizedProduct>()
                .IsAudited()
                .HasLocalizedSearchColumn(x => x.Title, x => x.TitleSearch);
        }
    }

    private sealed record ProcessorConfig(ProcessorMode Mode);

    private sealed class MutatingProcessor(ProcessorConfig config) : IHeadlessSaveEntryProcessor
    {
        public void Process(EntityEntry entry, HeadlessSaveEntryContext context)
        {
            switch (config.Mode)
            {
                case ProcessorMode.AddAuditedCompanion
                    when entry is { Entity: UnauditedTrigger, State: EntityState.Added }:
                    context.DbContext.Add(new AuditedItem { Id = Guid.CreateVersion7(), Name = "added-by-processor" });
                    break;
                case ProcessorMode.MutateTrackedAuditedItem
                    when entry is { Entity: AuditedItem item, State: EntityState.Unchanged }:
                    item.Name = "mutated-by-processor";
                    break;
                case ProcessorMode.MutateAndAddLocalized
                    when entry is { Entity: LocalizedProduct product, State: EntityState.Modified }:
                    product.Title = new LocalizedText([
                        new KeyValuePair<string, string>("en", "Processor Updated"),
                        new KeyValuePair<string, string>("ar", "محدث"),
                    ]);
                    context.DbContext.Add(
                        new LocalizedProduct
                        {
                            Id = Guid.CreateVersion7(),
                            Tag = "new",
                            Title = new LocalizedText([
                                new KeyValuePair<string, string>("en", "Processor Added"),
                                new KeyValuePair<string, string>("ar", "جديد"),
                            ]),
                        }
                    );
                    break;
            }
        }
    }

    private sealed class RecordingAuditStore : IAuditLogStore
    {
        public List<AuditLogEntryData> Saved { get; } = [];

        public bool AddsToSavingContext => false;

        public IReadOnlyList<IAuditLogStoreEntry> Save(IReadOnlyList<AuditLogEntryData> entries, object savingContext)
        {
            Saved.AddRange(entries);
            return [];
        }

        public Task<IReadOnlyList<IAuditLogStoreEntry>> SaveAsync(
            IReadOnlyList<AuditLogEntryData> entries,
            object savingContext,
            CancellationToken cancellationToken = default
        )
        {
            Saved.AddRange(entries);
            return Task.FromResult<IReadOnlyList<IAuditLogStoreEntry>>([]);
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly SqliteConnection _connection = new("Data Source=:memory:");
        private readonly List<AsyncServiceScope> _scopes = [];
        private ServiceProvider _provider = null!;

        public RecordingAuditStore AuditStore { get; } = new();

        public static async Task<Harness> CreateAsync(
            ProcessorMode mode,
            bool enableAudit = true,
            Func<SensitiveValueContext, object?>? sensitiveValueTransformer = null
        )
        {
            var harness = new Harness();
            await harness._connection.OpenAsync(AbortToken);

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(new ProcessorConfig(mode));

            if (enableAudit)
            {
                services.AddSingleton<IAuditLogStore>(harness.AuditStore);
                services.Configure<AuditLogOptions>(options =>
                {
                    options.IsEnabled = true;
                    options.AuditByDefault = false;
                    options.SensitiveValueTransformer = sensitiveValueTransformer ?? (static context => context.Value);
                });
            }

            services.AddHeadlessDbContext<DirectSaveDbContext>(
                options => options.UseSqlite(harness._connection),
                headless => headless.AddSaveEntryProcessor<MutatingProcessor>(ServiceLifetime.Singleton)
            );

            harness._provider = services.BuildServiceProvider();
            await harness.CreateContext().Database.EnsureCreatedAsync(AbortToken);

            return harness;
        }

        public DirectSaveDbContext CreateContext()
        {
            var scope = _provider.CreateAsyncScope();
            _scopes.Add(scope);
            return scope.ServiceProvider.GetRequiredService<DirectSaveDbContext>();
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var scope in _scopes)
            {
                await scope.DisposeAsync();
            }

            await _provider.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
