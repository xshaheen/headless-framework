// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.AuditLog;
using Headless.Context;
using Headless.EntityFramework;
using Headless.Hosting;
using Headless.MultiTenancy;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Tests.Fixture;

namespace Tests;

public sealed class AuditLogMultiContextIntegrationTests : TestBase
{
    [Fact]
    public async Task should_commit_explicit_audit_entry_atomically_on_additional_context_and_discard_on_rollback()
    {
        // given
        var (sp, conn) = await _CreateMultiContextAsync();
        await using var _ = conn;
        await using var __ = sp;

        // when — commit through secondary context
        await using (var scope = sp.CreateAsyncScope())
        {
            var secondary = scope.ServiceProvider.GetRequiredService<SecondaryAuditTestDbContext>();
            var secondaryAudit = scope.ServiceProvider.GetRequiredService<IAuditLog<SecondaryAuditTestDbContext>>();

            await using var tx = await secondary.Database.BeginTransactionAsync(AbortToken);
            secondary.Notes.Add(new SecondaryNote { Id = Guid.NewGuid(), Text = "committed" });
            await secondaryAudit.LogAsync(
                new AuditLogWriteRequest { Action = "secondary.committed", EntityId = "note-1" },
                AbortToken
            );
            await secondary.SaveChangesAsync(AbortToken);
            await tx.CommitAsync(AbortToken);
        }

        // when — roll back through secondary context
        await using (var scope = sp.CreateAsyncScope())
        {
            var secondary = scope.ServiceProvider.GetRequiredService<SecondaryAuditTestDbContext>();
            var secondaryAudit = scope.ServiceProvider.GetRequiredService<IAuditLog<SecondaryAuditTestDbContext>>();

            await using var tx = await secondary.Database.BeginTransactionAsync(AbortToken);
            await secondaryAudit.LogAsync(
                new AuditLogWriteRequest { Action = "secondary.rolled_back", EntityId = "note-2" },
                AbortToken
            );
            await secondary.SaveChangesAsync(AbortToken);
            await tx.RollbackAsync(AbortToken);
        }

        // then — committed entry is visible through both contexts' readers; rolled-back entry is absent
        var primaryReader = sp.GetRequiredService<IReadAuditLog<PrimaryAuditTestDbContext>>();
        var secondaryReader = sp.GetRequiredService<IReadAuditLog<SecondaryAuditTestDbContext>>();

        var fromPrimary = await primaryReader.QueryAsync(
            new AuditLogQuery { Action = "secondary.committed" },
            AbortToken
        );
        var fromSecondary = await secondaryReader.QueryAsync(
            new AuditLogQuery { ActionPrefix = "secondary." },
            AbortToken
        );

        fromPrimary.Items.Should().ContainSingle().Which.EntityId.Should().Be("note-1");
        fromSecondary.Items.Should().ContainSingle().Which.Action.Should().Be("secondary.committed");
    }

    [Fact]
    public async Task should_write_standalone_audit_entry_on_additional_context_without_flushing_pending_changes()
    {
        // given
        var (sp, conn) = await _CreateMultiContextAsync();
        await using var _ = conn;
        await using var __ = sp;

        await using var scope = sp.CreateAsyncScope();
        var secondary = scope.ServiceProvider.GetRequiredService<SecondaryAuditTestDbContext>();
        var secondaryWriter = scope.ServiceProvider.GetRequiredService<IAuditLogWriter<SecondaryAuditTestDbContext>>();
        secondary.Notes.Add(new SecondaryNote { Id = Guid.NewGuid(), Text = "unsaved" });

        // when
        await secondaryWriter.WriteAsync(
            new AuditLogWriteRequest
            {
                Action = "secondary.denied",
                Success = false,
                ErrorCode = "forbidden",
            },
            AbortToken
        );

        // then
        var secondaryReader = sp.GetRequiredService<IReadAuditLog<SecondaryAuditTestDbContext>>();
        var page = await secondaryReader.QueryAsync(new AuditLogQuery { Action = "secondary.denied" }, AbortToken);
        page.Items.Should().ContainSingle().Which.ErrorCode.Should().Be("forbidden");

        await using var verifyScope = sp.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<SecondaryAuditTestDbContext>();
        (await verifyDb.Notes.CountAsync(AbortToken)).Should().Be(0);
    }

    [Fact]
    public async Task should_record_only_actually_changed_fields_on_full_entity_update_round_trip()
    {
        // given
        var (sp, conn) = await AuditIntegrationFixture.CreateAsync();
        await using var _ = conn;
        await using var __ = sp;

        var orderId = Guid.NewGuid();
        await using (var setupScope = sp.CreateAsyncScope())
        {
            var db = setupScope.ServiceProvider.GetRequiredService<AuditTestDbContext>();
            db.Orders.Add(
                new Order
                {
                    Id = orderId,
                    CustomerName = "Alice",
                    Email = "alice@example.com",
                    Amount = 42m,
                }
            );
            await db.SaveChangesAsync(AbortToken);
        }

        // when — simulate UserManager.UpdateAsync / DbContext.Update marking every property modified
        await using (var updateScope = sp.CreateAsyncScope())
        {
            var db = updateScope.ServiceProvider.GetRequiredService<AuditTestDbContext>();
            var order = await db.Orders.SingleAsync(x => x.Id == orderId, AbortToken);
            order.Amount = 55m;
            db.Update(order);
            await db.SaveChangesAsync(AbortToken);
        }

        // when — full no-op DbContext.Update where no value actually changed
        await using (var noopScope = sp.CreateAsyncScope())
        {
            var db = noopScope.ServiceProvider.GetRequiredService<AuditTestDbContext>();
            var order = await db.Orders.SingleAsync(x => x.Id == orderId, AbortToken);
            db.Update(order);
            await db.SaveChangesAsync(AbortToken);
        }

        // then — only one update row exists, and it lists only Amount (not CustomerName, Email, or IsDeleted)
        var reader = sp.GetRequiredService<IReadAuditLog<AuditTestDbContext>>();
        var updates = await reader.QueryAsync(new AuditLogQuery { Action = AuditActionNames.Updated }, AbortToken);
        var entry = updates.Items.Should().ContainSingle().Subject;
        entry.ChangedFields.Should().Equal("Amount");
        entry.OldValues.Should().ContainSingle().Which.Key.Should().Be("Amount");
        entry.NewValues.Should().ContainSingle().Which.Key.Should().Be("Amount");
    }

    private static async Task<(ServiceProvider Sp, SqliteConnection Conn)> _CreateMultiContextAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(AuditIntegrationFixture.Now));
        services.AddSingleton<ICurrentTenant>(new TestCurrentTenant { Id = AuditIntegrationFixture.TenantId });
        services.AddSingleton<ICurrentUser>(
            new TestCurrentUser
            {
                IsAuthenticated = true,
                UserId = new Headless.Primitives.UserId(AuditIntegrationFixture.UserId),
            }
        );
        services.AddSingleton<IGuidGenerator>(new SequentialGuidGenerator(SequentialGuidType.Version7));
        services.AddHeadlessDbContextServices();
        services.AddSingleton(connection);

        void configureOptions(DbContextOptionsBuilder opts) => opts.UseSqlite(connection);

        services.AddHeadlessDbContext<PrimaryAuditTestDbContext>(configureOptions);
        services.AddHeadlessDbContext<SecondaryAuditTestDbContext>(configureOptions);

        services.AddHeadlessAuditLog(setup =>
        {
            setup.UseEntityFramework<PrimaryAuditTestDbContext>();
            setup.AddAuditContext<SecondaryAuditTestDbContext>();
        });

        var sp = services.BuildServiceProvider();

        await using var scope = sp.CreateAsyncScope();
        var primary = scope.ServiceProvider.GetRequiredService<PrimaryAuditTestDbContext>();
        await primary.Database.EnsureCreatedAsync();

        var secondary = scope.ServiceProvider.GetRequiredService<SecondaryAuditTestDbContext>();
        await secondary.Database.ExecuteSqlRawAsync(
            """CREATE TABLE IF NOT EXISTS "SecondaryNotes" ("Id" TEXT NOT NULL PRIMARY KEY, "Text" TEXT NOT NULL);"""
        );

        return (sp, connection);
    }

    private sealed class PrimaryAuditTestDbContext(
        DbContextOptions<PrimaryAuditTestDbContext> options,
        IOptions<AuditLogStorageOptions> auditLogStorage
    ) : HeadlessDbContext(options)
    {
        public override string DefaultSchema => "";

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.ConfigureHeadlessAuditLog(
                auditLogStorage.Value,
                HeadlessStorageNaming.ForProvider(Database.ProviderName)
            );
            modelBuilder.Entity<AuditLogEntry>(b =>
            {
                b.HasKey(e => e.Id);
                b.Property(e => e.Id).ValueGeneratedOnAdd();
            });
        }
    }

    private sealed class SecondaryNote
    {
        public Guid Id { get; set; }
        public string Text { get; set; } = "";
    }

    private sealed class SecondaryAuditTestDbContext(
        DbContextOptions<SecondaryAuditTestDbContext> options,
        IOptions<AuditLogStorageOptions> auditLogStorage
    ) : HeadlessDbContext(options)
    {
        public DbSet<SecondaryNote> Notes => Set<SecondaryNote>();

        public override string DefaultSchema => "";

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<SecondaryNote>(b =>
            {
                b.ToTable("SecondaryNotes");
                b.Property(e => e.Id).ValueGeneratedNever();
                b.IsAudited();
            });

            modelBuilder.ConfigureHeadlessAuditLog(
                auditLogStorage.Value,
                HeadlessStorageNaming.ForProvider(Database.ProviderName)
            );
            modelBuilder.Entity<AuditLogEntry>(b =>
            {
                b.ToTable(t => t.ExcludeFromMigrations());
                b.HasKey(e => e.Id);
                b.Property(e => e.Id).ValueGeneratedOnAdd();
            });
        }
    }
}
