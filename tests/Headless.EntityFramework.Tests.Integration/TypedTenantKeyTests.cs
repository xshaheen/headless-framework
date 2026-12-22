// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Domain;
using Headless.EntityFramework;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>
/// Which converters a typed tenant property may use, and what happens when the ambient tenant does not survive one.
/// </summary>
public sealed class TypedTenantKeyTests : TestBase
{
    [Fact]
    public async Task should_stamp_and_filter_when_only_the_provider_type_is_configured()
    {
        await using var host = await KeyHost<GuidByProviderType>.CreateAsync(AbortToken);
        var tenant = Guid.NewGuid();

        await host.AddAsync(tenant.ToString(), AbortToken);
        await host.AddAsync(Guid.NewGuid().ToString(), AbortToken);

        (await host.ReadAsync(tenant.ToString(), AbortToken)).Should().Equal(tenant);
    }

    [Fact]
    public async Task should_refuse_the_tenant_when_the_converter_changes_it()
    {
        // A converter that folds case would let tenant "ACME" read and write tenant "acme"'s rows.
        await using var host = await KeyHost<LossyKey>.CreateAsync(AbortToken);
        await host.AddAsync("acme", AbortToken);

        await _ShouldRefuseAsync(host, "ACME", "*is not stored unchanged*");
    }

    [Fact]
    public async Task should_refuse_the_tenant_when_the_converter_drops_it()
    {
        // A key that reads back as null would match host rows.
        await using var host = await KeyHost<DroppedKey>.CreateAsync(AbortToken);

        await _ShouldRefuseAsync(host, "tenant-a", "*is not stored unchanged*");
    }

    [Fact]
    public async Task should_refuse_the_tenant_when_the_converter_throws()
    {
        await using var host = await KeyHost<GuidByProviderType>.CreateAsync(AbortToken);

        var exception = await _ShouldRefuseAsync(host, "not-a-guid", "*could not be converted*");
        exception.InnerException.Should().BeOfType<FormatException>();
        exception.Message.Should().NotContain("not-a-guid");
    }

    [Fact]
    public async Task should_refuse_the_tenant_when_it_converts_to_an_unset_struct_key()
    {
        await using var host = await KeyHost<GuidByProviderType>.CreateAsync(AbortToken);

        await _ShouldRefuseAsync(host, Guid.Empty.ToString(), "*is not stored unchanged*");
    }

    [Fact]
    public async Task should_isolate_derived_rows_when_the_converter_comes_from_the_foreign_key_principal()
    {
        await using var host = await KeyHost<InheritedKey>.CreateAsync(AbortToken, guard: true);
        await host.AddAsync("tenant-a", AbortToken);
        await host.AddAsync("tenant-b", AbortToken);

        (await host.ReadAsync("tenant-a", AbortToken)).Should().Equal(new PlainStruct("tenant-a"));
    }

    [Fact]
    public async Task should_reject_owned_changes_from_another_tenant()
    {
        await using var host = await KeyHost<InheritedKey>.CreateAsync(AbortToken, guard: true);
        await host.AddAsync("tenant-a", AbortToken);

        await host.UseAsync("tenant-a", async db =>
        {
            var row = await db.Set<DerivedRow>().SingleAsync(AbortToken);
            row.Details.Note = "own tenant";
            await db.SaveChangesAsync(AbortToken);

            row.Details.Note = "other tenant";
            host.CurrentTenant.Current = "tenant-b";
            await db.Invoking(x => x.SaveChangesAsync(AbortToken)).Should().ThrowAsync<CrossTenantWriteException>();
            return true;
        });
    }

    [Fact]
    public async Task should_read_the_executing_context_when_context_types_share_a_model()
    {
        await using var host = await KeyHost<SharedModelKey>.CreateAsync(AbortToken);
        await host.AddAsync("tenant-a", AbortToken);
        await host.AddAsync("tenant-b", AbortToken);

        await host.UseAsync("tenant-a", async modelOwner =>
        {
            var services = new ServiceCollection();
            services.AddHeadlessDbContext<SharedModelContext>(options =>
                options.UseSqlite(modelOwner.Database.GetDbConnection()).UseModel(modelOwner.Model)
            );
            services.AddSingleton<ICurrentTenant>(new CountingCurrentTenant { Current = "tenant-b" });
            await using var provider = services.BuildServiceProvider(validateScopes: true);
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<SharedModelContext>();

            (await db.Set<Row<PlainStruct>>().Select(x => x.TenantId).ToListAsync(AbortToken))
                .Should()
                .Equal(new PlainStruct("tenant-b"));
            (await db.Set<StringRow>().Select(x => x.TenantId).ToListAsync(AbortToken)).Should().Equal("tenant-b");
            return true;
        });
    }

    [Fact]
    public async Task should_compile_one_plan_and_read_the_tenant_once_per_execution()
    {
        await using var host = await KeyHost<CountedKey>.CreateAsync(AbortToken);
        await host.AddAsync("tenant-a", AbortToken);
        await host.AddAsync("tenant-b", AbortToken);
        host.Compilations = 0;
        host.CurrentTenant.Reads = 0;

        (await host.ReadAsync("tenant-a", AbortToken)).Should().Equal(new PlainStruct("tenant-a"));
        (await host.ReadAsync("tenant-b", AbortToken)).Should().Equal(new PlainStruct("tenant-b"));

        host.Compilations.Should().Be(1);
        host.CurrentTenant.Reads.Should().Be(2);
    }

    [Fact]
    public async Task should_throw_when_the_read_guard_is_on_and_no_tenant_is_set()
    {
        await using var host = await KeyHost<PlainStructKey>.CreateAsync(AbortToken, guard: true);

        var read = () => host.ReadAsync(tenant: null, AbortToken);

        await read.Should().ThrowAsync<MissingTenantContextException>();
    }

    [Fact]
    public async Task should_reject_a_converter_that_does_not_store_a_string()
    {
        var create = () => KeyHost<BinaryKey>.CreateAsync(AbortToken);

        await create.Should().ThrowAsync<InvalidOperationException>().WithMessage("*must be a string*converter*");
    }

    private async Task<InvalidOperationException> _ShouldRefuseAsync<TMapping>(
        KeyHost<TMapping> host,
        string tenant,
        string message
    )
        where TMapping : IKeyMapping
    {
        var add = () => host.AddAsync(tenant, AbortToken);
        await add.Should().ThrowAsync<InvalidOperationException>().WithMessage(message);

        var read = () => host.ReadAsync(tenant, AbortToken);
        return (await read.Should().ThrowAsync<InvalidOperationException>().WithMessage(message)).Which;
    }

    private interface IKeyMapping
    {
        static abstract IRow CreateRow();

        static abstract IQueryable<IRow> Rows(DbContext db);

        static abstract void Configure(ModelBuilder modelBuilder);
    }

    private sealed class GuidByProviderType : IKeyMapping
    {
        public static IRow CreateRow() => new Row<Guid?>();

        public static IQueryable<IRow> Rows(DbContext db) => db.Set<Row<Guid?>>();

        public static void Configure(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Row<Guid?>>().Property(x => x.TenantId).HasConversion<string>();
    }

    private sealed class LossyKey : IKeyMapping
    {
        public static IRow CreateRow() => new Row<ClassKey>();

        public static IQueryable<IRow> Rows(DbContext db) => db.Set<Row<ClassKey>>();

        public static void Configure(ModelBuilder modelBuilder) =>
            modelBuilder
                .Entity<Row<ClassKey>>()
                .Property(x => x.TenantId)
                .HasConversion(key => key!.Value, value => new ClassKey(value.ToLowerInvariant()));
    }

    private sealed class DroppedKey : IKeyMapping
    {
        public static IRow CreateRow() => new Row<ClassKey>();

        public static IQueryable<IRow> Rows(DbContext db) => db.Set<Row<ClassKey>>();

        public static void Configure(ModelBuilder modelBuilder) =>
            modelBuilder
                .Entity<Row<ClassKey>>()
                .Property(x => x.TenantId)
                .HasConversion(new ValueConverter<ClassKey?, string?>(key => key!.Value, _ => null));
    }

    private sealed class PlainStructKey : IKeyMapping
    {
        public static IRow CreateRow() => new Row<PlainStruct>();

        public static IQueryable<IRow> Rows(DbContext db) => db.Set<Row<PlainStruct>>();

        public static void Configure(ModelBuilder modelBuilder) =>
            modelBuilder
                .Entity<Row<PlainStruct>>()
                .Property(x => x.TenantId)
                .HasConversion(key => key.Value, value => new PlainStruct(value));
    }

    // Only the principal's key names a converter; the tenant property gets it through the relationship.
    private sealed class InheritedKey : IKeyMapping
    {
        public static IRow CreateRow() => new DerivedRow();

        public static IQueryable<IRow> Rows(DbContext db) => db.Set<DerivedRow>();

        public static void Configure(ModelBuilder modelBuilder)
        {
            modelBuilder
                .Entity<Principal>()
                .Property(x => x.Id)
                .HasConversion(key => key.Value, value => new PlainStruct(value));
            var root = modelBuilder.Entity<BaseRow>();
            root.IsTenantOwned(nameof(BaseRow.PrincipalId));
            root.HasOne<Principal>().WithMany().HasForeignKey(x => x.PrincipalId);
            root.OwnsOne(x => x.Details);
            modelBuilder.Entity<DerivedRow>();
        }
    }

    private sealed class SharedModelKey : IKeyMapping
    {
        public static IRow CreateRow() => new Row<PlainStruct>();

        public static IQueryable<IRow> Rows(DbContext db) => db.Set<Row<PlainStruct>>();

        public static void Configure(ModelBuilder modelBuilder)
        {
            PlainStructKey.Configure(modelBuilder);
            modelBuilder
                .Entity<StringRow>()
                .HasData(
                    new StringRow { Id = 1, TenantId = "tenant-a" },
                    new StringRow { Id = 2, TenantId = "tenant-b" }
                );
        }
    }

    // EF Core shares compiled plans across contexts of one type. Only the plan count uses this mapping, so no other
    // test's plan is counted.
    private sealed class CountedKey : IKeyMapping
    {
        public static IRow CreateRow() => PlainStructKey.CreateRow();

        public static IQueryable<IRow> Rows(DbContext db) => PlainStructKey.Rows(db);

        public static void Configure(ModelBuilder modelBuilder) => PlainStructKey.Configure(modelBuilder);
    }

    private sealed class BinaryKey : IKeyMapping
    {
        public static IRow CreateRow() => new Row<Guid?>();

        public static IQueryable<IRow> Rows(DbContext db) => db.Set<Row<Guid?>>();

        public static void Configure(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Row<Guid?>>().Property(x => x.TenantId).HasConversion<byte[]>();
    }

    private sealed record ClassKey(string Value);

    // Declares no equality operator, which Expression.Equal requires of a struct.
    private readonly struct PlainStruct(string value) : IEquatable<PlainStruct>
    {
        public string Value { get; } = value;

        public bool Equals(PlainStruct other) => string.Equals(Value, other.Value, StringComparison.Ordinal);

        public override bool Equals(object? obj) => obj is PlainStruct other && Equals(other);

        public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value ?? "");
    }

    private interface IRow
    {
        object? Key { get; }
    }

    private sealed class Row<TKey> : IMultiTenant, IRow
    {
        public Guid Id { get; set; } = Guid.NewGuid();

        public TKey? TenantId { get; set; }

        string? IMultiTenant.TenantId => TenantId?.ToString();

        object? IRow.Key => TenantId;
    }

    private sealed class StringRow : IMultiTenant
    {
        public int Id { get; set; }

        public string? TenantId { get; set; }
    }

    private sealed class Principal
    {
        public PlainStruct Id { get; set; }
    }

    private abstract class BaseRow : IRow
    {
        public Guid Id { get; set; } = Guid.NewGuid();

        public PlainStruct PrincipalId { get; set; }

        public RowDetails Details { get; set; } = new();

        object? IRow.Key => PrincipalId;
    }

    private sealed class DerivedRow : BaseRow;

    private sealed class RowDetails
    {
        public string Note { get; set; } = "";
    }

    private sealed class SharedModelContext(DbContextOptions<SharedModelContext> options) : HeadlessDbContext(options)
    {
        public override string? DefaultSchema => null;
    }

    private sealed class KeyContext<TMapping>(DbContextOptions<KeyContext<TMapping>> options)
        : HeadlessDbContext(options)
        where TMapping : IKeyMapping
    {
        public override string? DefaultSchema => null;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            TMapping.Configure(modelBuilder);
        }
    }

    private sealed class CountingCurrentTenant : ICurrentTenant
    {
        public int Reads { get; set; }

        public string? Current { get; set; }

        public bool IsAvailable => Current is not null;

        public string? Id
        {
            get
            {
                Reads++;
                return Current;
            }
        }

        public string? Name => null;

        public IDisposable Change(string? id, string? name = null) => throw new NotSupportedException();
    }

    private sealed class KeyHost<TMapping> : IAsyncDisposable
        where TMapping : IKeyMapping
    {
        private readonly SqliteConnection _connection = new("Data Source=:memory:;Foreign Keys=False");
        private ServiceProvider _provider = null!;

        public CountingCurrentTenant CurrentTenant { get; } = new();

        public int Compilations { get; set; }

        public static async Task<KeyHost<TMapping>> CreateAsync(CancellationToken cancellationToken, bool guard = false)
        {
            var host = new KeyHost<TMapping>();
            await host._connection.OpenAsync(cancellationToken);
            var builder = Host.CreateApplicationBuilder();
            var services = builder.Services;
            services.AddHeadlessDbContext<KeyContext<TMapping>>(options =>
                options
                    .UseSqlite(host._connection)
                    .LogTo((id, _) => id == CoreEventId.QueryCompilationStarting, _ => host.Compilations++)
            );
            if (guard)
            {
                builder.AddHeadlessTenancy(tenancy =>
                    tenancy.EntityFramework(ef => ef.GuardTenantReads().GuardTenantWrites())
                );
            }

            services.AddSingleton<ICurrentTenant>(host.CurrentTenant);
            host._provider = services.BuildServiceProvider(validateScopes: true);
            await using var scope = host._provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<KeyContext<TMapping>>();
            await db.Database.EnsureCreatedAsync(cancellationToken);
            return host;
        }

        public Task AddAsync(string tenant, CancellationToken cancellationToken) => UseAsync(tenant, db =>
            {
                db.Add(TMapping.CreateRow());
                return db.SaveChangesAsync(cancellationToken);
            });

        public Task<List<object?>> ReadAsync(string? tenant, CancellationToken cancellationToken) =>
            UseAsync(tenant, async db =>
                (await TMapping.Rows(db).ToListAsync(cancellationToken)).ConvertAll(x => x.Key)
            );

        public async Task<TResult> UseAsync<TResult>(string? tenant, Func<DbContext, Task<TResult>> use)
        {
            CurrentTenant.Current = tenant;
            await using var scope = _provider.CreateAsyncScope();
            return await use(scope.ServiceProvider.GetRequiredService<KeyContext<TMapping>>());
        }

        public async ValueTask DisposeAsync()
        {
            await _provider.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
