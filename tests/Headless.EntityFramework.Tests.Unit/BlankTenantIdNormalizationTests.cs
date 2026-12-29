// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog;
using Headless.Domain;
using Headless.EntityFramework;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// A blank ambient tenant identifier (<c>""</c> or whitespace) represents no tenant on every EF Core
/// tenant filter and stamping path, matching <see cref="HeadlessEntitySaveEntryProcessor"/> guards.
/// </summary>
public sealed class BlankTenantIdNormalizationTests : TestBase
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task should_query_host_rows_when_current_tenant_id_is_blank(string blankTenantId)
    {
        // given
        await using var harness = await Harness.CreateAsync(guardReads: false, guardWrites: false);
        var tenantGuid = Guid.CreateVersion7();

        var seedDb = harness.CreateContext();
        seedDb.StringRows.AddRange(
            new StringTenantRow
            {
                Id = Guid.CreateVersion7(),
                Name = "host-str",
                TenantId = null,
            },
            new StringTenantRow
            {
                Id = Guid.CreateVersion7(),
                Name = "tenant-str",
                TenantId = "tenant-a",
            }
        );
        seedDb.TypedRows.AddRange(
            new TypedTenantRow
            {
                Id = Guid.CreateVersion7(),
                Name = "host-guid",
                TenantId = null,
            },
            new TypedTenantRow
            {
                Id = Guid.CreateVersion7(),
                Name = "tenant-guid",
                TenantId = tenantGuid,
            }
        );
        await seedDb.SaveChangesAsync(AbortToken);

        // when
        using var scope = harness.CurrentTenant.Change(blankTenantId);
        var readDb = harness.CreateContext();
        var stringRows = await readDb.StringRows.ToListAsync(AbortToken);
        var typedRows = await readDb.TypedRows.ToListAsync(AbortToken);

        // then
        stringRows.Should().ContainSingle().Which.Name.Should().Be("host-str");
        typedRows.Should().ContainSingle().Which.Name.Should().Be("host-guid");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task should_return_no_rows_for_required_typed_tenant_when_guard_reads_is_off_and_tenant_id_is_blank(
        string blankTenantId
    )
    {
        // given
        await using var harness = await Harness.CreateAsync(guardReads: false, guardWrites: false);
        var tenantGuid = Guid.CreateVersion7();

        var seedDb = harness.CreateContext();
        seedDb.RequiredTypedRows.Add(
            new RequiredTypedTenantRow
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantGuid,
                Name = "scoped",
            }
        );
        await seedDb.SaveChangesAsync(AbortToken);

        // when
        using var scope = harness.CurrentTenant.Change(blankTenantId);
        var rows = await harness.CreateContext().RequiredTypedRows.ToListAsync(AbortToken);

        // then
        rows.Should().BeEmpty();
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("", true)]
    [InlineData("   ", true)]
    public async Task should_stamp_null_host_tenant_when_inserting_multi_tenant_entity_with_blank_tenant_id(
        string blankTenantId,
        bool guardWritesWithBypass
    )
    {
        // given
        await using var harness = await Harness.CreateAsync(guardReads: false, guardWrites: guardWritesWithBypass);
        using var tenantScope = harness.CurrentTenant.Change(blankTenantId);
        using var bypassScope = guardWritesWithBypass ? harness.Bypass.BeginBypass() : null;

        var db = harness.CreateContext();
        var stringRow = new StringTenantRow { Id = Guid.CreateVersion7(), Name = "new-host-str" };
        var typedRow = new TypedTenantRow { Id = Guid.CreateVersion7(), Name = "new-host-guid" };
        db.StringRows.Add(stringRow);
        db.TypedRows.Add(typedRow);

        // when
        await db.SaveChangesAsync(AbortToken);

        // then
        var verifyDb = harness.CreateContext();
        var savedString = await verifyDb
            .StringRows.IgnoreMultiTenancyFilter()
            .AsNoTracking()
            .SingleAsync(x => x.Id == stringRow.Id, AbortToken);
        var savedTyped = await verifyDb
            .TypedRows.IgnoreMultiTenancyFilter()
            .AsNoTracking()
            .SingleAsync(x => x.Id == typedRow.Id, AbortToken);
        savedString.TenantId.Should().BeNull();
        savedTyped.TenantId.Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task should_capture_null_tenant_id_in_audit_log_and_context_when_current_tenant_id_is_blank(
        string blankTenantId
    )
    {
        // given
        await using var harness = await Harness.CreateAsync(guardReads: false, guardWrites: false);
        using var scope = harness.CurrentTenant.Change(blankTenantId);

        var db = harness.CreateContext();
        var row = new StringTenantRow { Id = Guid.CreateVersion7(), Name = "audited-host-row" };
        db.StringRows.Add(row);

        // when
        await db.SaveChangesAsync(AbortToken);

        // then
        db.TenantId.Should().BeNull();
        harness
            .AuditStore.Saved.Should()
            .ContainSingle(a =>
                string.Equals(a.EntityId, row.Id.ToString(), StringComparison.Ordinal)
                && a.ChangeType == AuditChangeType.Created
            )
            .Which.TenantId.Should()
            .BeNull();
    }

    [Fact]
    public async Task should_keep_non_blank_tenant_id_for_queries_and_inserts()
    {
        // given
        await using var harness = await Harness.CreateAsync(guardReads: false, guardWrites: false);
        var tenantGuid = Guid.CreateVersion7();

        // when
        using (harness.CurrentTenant.Change(tenantGuid.ToString()))
        {
            var db = harness.CreateContext();
            var stringRow = new StringTenantRow { Id = Guid.CreateVersion7(), Name = "t-str" };
            db.StringRows.Add(stringRow);
            db.TypedRows.Add(new TypedTenantRow { Id = Guid.CreateVersion7(), Name = "t-guid" });
            await db.SaveChangesAsync(AbortToken);

            var readDb = harness.CreateContext();
            readDb.TenantId.Should().Be(tenantGuid.ToString());
            (await readDb.StringRows.SingleAsync(AbortToken)).TenantId.Should().Be(tenantGuid.ToString());
            (await readDb.TypedRows.SingleAsync(AbortToken)).TenantId.Should().Be(tenantGuid);
            harness
                .AuditStore.Saved.Should()
                .ContainSingle(a => string.Equals(a.EntityId, stringRow.Id.ToString(), StringComparison.Ordinal))
                .Which.TenantId.Should()
                .Be(tenantGuid.ToString());
        }
    }

    public sealed class StringTenantRow : Entity<Guid>, IMultiTenant
    {
        public string Name { get; set; } = "";

        public string? TenantId { get; set; }
    }

    public sealed class TypedTenantRow : Entity<Guid>, IMultiTenant
    {
        public string Name { get; set; } = "";

        public Guid? TenantId { get; set; }

        string? IMultiTenant.TenantId => TenantId?.ToString();
    }

    public sealed class RequiredTypedTenantRow : Entity<Guid>
    {
        public string Name { get; set; } = "";

        public Guid TenantId { get; set; }
    }

    public sealed class TenantTestDbContext(DbContextOptions options) : HeadlessDbContext(options)
    {
        public DbSet<StringTenantRow> StringRows => Set<StringTenantRow>();

        public DbSet<TypedTenantRow> TypedRows => Set<TypedTenantRow>();

        public DbSet<RequiredTypedTenantRow> RequiredTypedRows => Set<RequiredTypedTenantRow>();

        public override string DefaultSchema => "";

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<StringTenantRow>().IsAudited();
            modelBuilder.Entity<TypedTenantRow>().Property(x => x.TenantId).HasConversion<string>();
            modelBuilder
                .Entity<RequiredTypedTenantRow>()
                .IsTenantOwned()
                .Property(x => x.TenantId)
                .HasConversion<string>();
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

        public ICurrentTenant CurrentTenant => _provider.GetRequiredService<ICurrentTenant>();

        public ITenantWriteGuardBypass Bypass => _provider.GetRequiredService<ITenantWriteGuardBypass>();

        public static async Task<Harness> CreateAsync(bool guardReads, bool guardWrites)
        {
            var harness = new Harness();
            await harness._connection.OpenAsync(AbortToken);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IAuditLogStore>(harness.AuditStore);
            services.Configure<AuditLogOptions>(options =>
            {
                options.IsEnabled = true;
                options.AuditByDefault = false;
            });
            services.PostConfigure<TenantGuardOptions>(options =>
            {
                options.GuardReads = guardReads;
                options.GuardWrites = guardWrites;
            });
            services.AddHeadlessDbContext<TenantTestDbContext>(options => options.UseSqlite(harness._connection));
            harness._provider = services.BuildServiceProvider();
            await harness.CreateContext().Database.EnsureCreatedAsync(AbortToken);

            return harness;
        }

        public TenantTestDbContext CreateContext()
        {
            var scope = _provider.CreateAsyncScope();
            _scopes.Add(scope);
            return scope.ServiceProvider.GetRequiredService<TenantTestDbContext>();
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
