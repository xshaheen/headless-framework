// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog;
using Headless.Domain;
using Headless.EntityFramework;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class DetachedUpdateAuditCaptureTests : TestBase
{
    [Fact]
    public async Task should_capture_detached_update_with_new_values_and_omitted_old_values_including_sensitive_properties()
    {
        var store = new RecordingStore();
        var transformCalls = 0;

        await using var harness = await Harness.CreateAsync(store, configureAudit: options =>
        {
            options.SensitiveValueTransformer = ctx =>
            {
                transformCalls++;
                return $"t:{ctx.Value}";
            };
        });

        var id = Guid.CreateVersion7();
        await using (var seedScope = harness.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<DetachedAuditDbContext>();
            seedDb.Orders.Add(
                new AuditedOrder
                {
                    Id = id,
                    CustomerName = "Alice",
                    Amount = 10m,
                    Email = "alice@example.com",
                    Secret = "s1",
                    Phone = "555-0001",
                    LastComputedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                }
            );
            await seedDb.SaveChangesAsync(AbortToken);
        }

        store.Saved.Clear();
        transformCalls = 0;

        await using var scope = harness.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DetachedAuditDbContext>();

        // Detached DbContext.Update: EF sets OriginalValue == CurrentValue, so no prior DB values are known.
        var detached = new AuditedOrder
        {
            Id = id,
            CustomerName = "Alice Updated",
            Amount = 25m,
            Email = "alice2@example.com",
            Secret = "s2",
            Phone = "555-0002",
            LastComputedAt = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc),
        };
        db.Update(detached);
        await db.SaveChangesAsync(AbortToken);

        var entry = store.Saved.Should().ContainSingle().Subject;
        entry.Action.Should().Be(AuditActionNames.Updated);
        entry.ChangeType.Should().Be(AuditChangeType.Updated);
        entry.EntityId.Should().Be(id.ToString());
        entry.OldValues.Should().BeNull();
        entry.ChangedFields.Should().BeEquivalentTo(["CustomerName", "Amount", "Email", "Secret"]);
        entry.NewValues.Should().NotBeNull();
        entry.NewValues!["CustomerName"].Should().Be("Alice Updated");
        entry.NewValues["Amount"].Should().Be(25m);
        entry.NewValues["Email"].Should().Be("***");
        entry.NewValues["Secret"].Should().Be("t:s2");
        entry.NewValues.Should().NotContainKey("Phone").And.NotContainKey("LastComputedAt");
        transformCalls.Should().Be(1);

        // Once saved, the entity has known original values: a no-op Update writes no audit row.
        store.Saved.Clear();
        transformCalls = 0;
        db.Update(detached);
        await db.SaveChangesAsync(AbortToken);
        store.Saved.Should().BeEmpty();
        transformCalls.Should().Be(0);

        // A subsequent real change on the same tracked entity records both OldValues and NewValues.
        detached.Amount = 99m;
        await db.SaveChangesAsync(AbortToken);
        var followUp = store.Saved.Should().ContainSingle().Subject;
        followUp.ChangedFields.Should().Equal("Amount");
        followUp.OldValues.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, object?>("Amount", 25m));
        followUp.NewValues.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, object?>("Amount", 99m));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_capture_attach_plus_is_modified_detached_update_only_for_marked_properties(
        bool synchronous
    )
    {
        var store = new RecordingStore();
        await using var harness = await Harness.CreateAsync(store);

        var id = Guid.CreateVersion7();
        await using (var seedScope = harness.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<DetachedAuditDbContext>();
            seedDb.Orders.Add(
                new AuditedOrder
                {
                    Id = id,
                    CustomerName = "Alice",
                    Amount = 10m,
                    Email = "alice@example.com",
                    Secret = "s1",
                    Phone = "555-0001",
                }
            );
            await seedDb.SaveChangesAsync(AbortToken);
        }

        store.Saved.Clear();

        await using var scope = harness.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DetachedAuditDbContext>();

        var stub = new AuditedOrder { Id = id, Amount = 42m };
        db.Attach(stub);
        db.Entry(stub).Property(x => x.Amount).IsModified = true;

        _ = synchronous ? db.SaveChanges() : await db.SaveChangesAsync(AbortToken);

        var entry = store.Saved.Should().ContainSingle().Subject;
        entry.Action.Should().Be(AuditActionNames.Updated);
        entry.OldValues.Should().BeNull();
        entry.ChangedFields.Should().Equal("Amount");
        entry.NewValues.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, object?>("Amount", 42m));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task should_keep_unknown_original_values_when_accept_all_changes_on_success_is_false(
        bool synchronous,
        bool explicitTransaction
    )
    {
        var store = new RecordingStore();
        await using var harness = await Harness.CreateAsync(store);

        var id = Guid.CreateVersion7();
        await using (var seedScope = harness.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<DetachedAuditDbContext>();
            seedDb.Orders.Add(
                new AuditedOrder
                {
                    Id = id,
                    CustomerName = "Real",
                    Amount = 10m,
                    Email = "real@example.com",
                    Secret = "s1",
                    Phone = "555-0001",
                }
            );
            await seedDb.SaveChangesAsync(AbortToken);
        }

        store.Saved.Clear();

        await using var scope = harness.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DetachedAuditDbContext>();

        await using var transaction = explicitTransaction ? await db.Database.BeginTransactionAsync(AbortToken) : null;

        // Attach a stub with an unverified value ("Fake") while the database holds "Real".
        var stub = new AuditedOrder
        {
            Id = id,
            CustomerName = "Fake",
            Amount = 10m,
        };
        db.Attach(stub);
        stub.CustomerName = "First";

        _ = synchronous
            ? db.SaveChanges(acceptAllChangesOnSuccess: false)
            : await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, AbortToken);

        store.Saved.Should().ContainSingle().Which.OldValues.Should().BeNull();
        store.Saved.Clear();

        // Save 1 did not call AcceptAllChanges(), so OriginalValues["CustomerName"] is still "Fake".
        // Save 2 must still omit OldValues instead of fabricating OldValues["CustomerName"] = "Fake".
        stub.CustomerName = "Second";

        _ = synchronous
            ? db.SaveChanges(acceptAllChangesOnSuccess: true)
            : await db.SaveChangesAsync(acceptAllChangesOnSuccess: true, AbortToken);

        if (transaction is not null)
        {
            await transaction.CommitAsync(AbortToken);
        }

        var secondEntry = store.Saved.Should().ContainSingle().Subject;
        secondEntry.OldValues.Should().BeNull();
        secondEntry.ChangedFields.Should().Contain("CustomerName");
        secondEntry.NewValues!["CustomerName"].Should().Be("Second");
    }

    [Fact]
    public async Task should_keep_no_op_suppression_for_queried_entities_and_forget_detached_state_on_detach_clear_and_pool_return()
    {
        var store = new RecordingStore();
        await using var harness = await Harness.CreateAsync(store, pooled: true);

        var id = Guid.CreateVersion7();
        await using (var seedScope = harness.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<DetachedAuditDbContext>();
            seedDb.Orders.Add(
                new AuditedOrder
                {
                    Id = id,
                    CustomerName = "Alice",
                    Amount = 10m,
                    Email = "alice@example.com",
                    Secret = "s1",
                    Phone = "555-0001",
                }
            );
            await seedDb.SaveChangesAsync(AbortToken);
        }

        store.Saved.Clear();

        // Lease 1: queried no-op Update writes no row; Attach + Detach / Clear leaves no stale state;
        // leaving an attached stub unsaved when returning to the pool must not leak into Lease 2.
        DetachedAuditDbContext firstInstance;
        await using (var scope1 = harness.CreateScope())
        {
            var db1 = scope1.ServiceProvider.GetRequiredService<DetachedAuditDbContext>();
            firstInstance = db1;

            var loaded = await db1.Orders.SingleAsync(x => x.Id == id, AbortToken);
            db1.Update(loaded);
            await db1.SaveChangesAsync(AbortToken);
            store.Saved.Should().BeEmpty();

            db1.Entry(loaded).State = EntityState.Detached;

            var attachedAndDetached = new AuditedOrder { Id = id, Amount = 10m };
            db1.Attach(attachedAndDetached);
            db1.Entry(attachedAndDetached).State = EntityState.Detached;

            var attachedAndCleared = new AuditedOrder { Id = id, Amount = 10m };
            db1.Attach(attachedAndCleared);
            db1.ChangeTracker.Clear();

            var reloadedAfterClear = await db1.Orders.SingleAsync(x => x.Id == id, AbortToken);
            db1.Update(reloadedAfterClear);
            await db1.SaveChangesAsync(AbortToken);
            store.Saved.Should().BeEmpty();

            db1.ChangeTracker.Clear();

            // Leave a detached entity tracked without saving before returning the pooled instance.
            db1.Attach(new AuditedOrder { Id = id, Amount = 10m });
        }

        // Lease 2: reuses the pooled context instance; queried no-op still writes no row, while a fresh detached update does.
        await using (var scope2 = harness.CreateScope())
        {
            var db2 = scope2.ServiceProvider.GetRequiredService<DetachedAuditDbContext>();
            db2.Should().BeSameAs(firstInstance);

            var loaded = await db2.Orders.SingleAsync(x => x.Id == id, AbortToken);
            db2.Update(loaded);
            await db2.SaveChangesAsync(AbortToken);
            store.Saved.Should().BeEmpty();

            db2.ChangeTracker.Clear();

            var detached = new AuditedOrder { Id = id, Amount = 77m };
            db2.Attach(detached);
            db2.Entry(detached).Property(x => x.Amount).IsModified = true;
            await db2.SaveChangesAsync(AbortToken);

            var entry = store.Saved.Should().ContainSingle().Subject;
            entry.OldValues.Should().BeNull();
            entry.ChangedFields.Should().Equal("Amount");
            entry
                .NewValues.Should()
                .ContainSingle()
                .Which.Should()
                .Be(new KeyValuePair<string, object?>("Amount", 77m));
        }
    }

    public sealed class AuditedOrder : Entity<Guid>
    {
        public string CustomerName { get; set; } = "";
        public decimal Amount { get; set; }
        public string Email { get; set; } = "";
        public string Secret { get; set; } = "";
        public string Phone { get; set; } = "";
        public DateTime LastComputedAt { get; set; }
    }

    public sealed class DetachedAuditDbContext(DbContextOptions<DetachedAuditDbContext> options)
        : HeadlessDbContext(options)
    {
        public DbSet<AuditedOrder> Orders => Set<AuditedOrder>();

        public override string? DefaultSchema => null;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            var order = modelBuilder.Entity<AuditedOrder>();
            order.IsAudited();
            order.Property(e => e.Email).IsAuditSensitive();
            order.Property(e => e.Secret).IsAuditSensitive(SensitiveDataStrategy.Transform);
            order.Property(e => e.Phone).IsAuditSensitive(SensitiveDataStrategy.Exclude);
            order.Property(e => e.LastComputedAt).ExcludeFromAudit();
        }
    }

    private sealed class RecordingStore : IAuditLogStore
    {
        public List<AuditLogEntryData> Saved { get; } = [];

        public bool AddsToSavingContext => false;

        public IReadOnlyList<IAuditLogStoreEntry> Save(IReadOnlyList<AuditLogEntryData> entries, object savingContext)
        {
            Saved.AddRange(entries);
            return [.. entries.Select(_ => NoopEntry.Instance)];
        }

        public Task<IReadOnlyList<IAuditLogStoreEntry>> SaveAsync(
            IReadOnlyList<AuditLogEntryData> entries,
            object savingContext,
            CancellationToken cancellationToken = default
        ) => Task.FromResult(Save(entries, savingContext));
    }

    private sealed class NoopEntry : IAuditLogStoreEntry
    {
        public static readonly NoopEntry Instance = new();

        public void DiscardPendingChanges() { }

        public void ReleaseAfterCommit() { }
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly SqliteConnection _connection = new("Data Source=:memory:");
        private ServiceProvider _provider = null!;

        public static async Task<Harness> CreateAsync(
            RecordingStore store,
            bool pooled = false,
            Action<AuditLogOptions>? configureAudit = null
        )
        {
            var harness = new Harness();
            await harness._connection.OpenAsync(AbortToken);

            var services = new ServiceCollection();
            services.AddLogging();
            services.Configure<AuditLogOptions>(options =>
            {
                options.IsEnabled = true;
                options.SensitiveValueTransformer = static ctx => $"t:{ctx.Value}";
                configureAudit?.Invoke(options);
            });
            services.AddSingleton<IAuditLogStore>(store);

            if (pooled)
            {
                services.AddHeadlessDbContextPool<DetachedAuditDbContext>(options =>
                    options.UseSqlite(harness._connection)
                );
            }
            else
            {
                services.AddHeadlessDbContext<DetachedAuditDbContext>(options =>
                    options.UseSqlite(harness._connection)
                );
            }

            harness._provider = services.BuildServiceProvider();

            await using var initScope = harness._provider.CreateAsyncScope();
            var db = initScope.ServiceProvider.GetRequiredService<DetachedAuditDbContext>();
            await db.Database.EnsureCreatedAsync(AbortToken);

            return harness;
        }

        public AsyncServiceScope CreateScope() => _provider.CreateAsyncScope();

        public async ValueTask DisposeAsync()
        {
            await _provider.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
