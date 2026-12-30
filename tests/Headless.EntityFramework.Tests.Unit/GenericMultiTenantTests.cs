// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Domain;
using Headless.EntityFramework;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class GenericMultiTenantTests : TestBase
{
    [Fact]
    public async Task should_discover_generic_multi_tenant_entities_with_expected_nullability_and_concurrency_tokens()
    {
        await using var harness = await Harness.CreateAsync(guardReads: false, guardWrites: false);
        var model = harness.CreateContext().Model;

        var order = model.FindEntityType(typeof(Order))!;
        order.IsTenantOwned().Should().BeTrue();
        order.GetTenantPropertyName().Should().Be(nameof(Order.TenantId));
        order.FindProperty(nameof(Order.TenantId))!.IsNullable.Should().BeFalse();
        order.FindProperty(nameof(Order.TenantId))!.IsConcurrencyToken.Should().BeTrue();

        var hostSetting = model.FindEntityType(typeof(HostSetting))!;
        hostSetting.IsTenantOwned().Should().BeTrue();
        hostSetting.GetTenantPropertyName().Should().Be(nameof(HostSetting.TenantId));
        hostSetting.FindProperty(nameof(HostSetting.TenantId))!.IsNullable.Should().BeTrue();
        hostSetting.FindProperty(nameof(HostSetting.TenantId))!.IsConcurrencyToken.Should().BeTrue();

        var structOrder = model.FindEntityType(typeof(StructOrder))!;
        structOrder.IsTenantOwned().Should().BeTrue();
        structOrder.FindProperty(nameof(StructOrder.TenantId))!.IsNullable.Should().BeFalse();

        var nullableStructSetting = model.FindEntityType(typeof(NullableStructSetting))!;
        nullableStructSetting.IsTenantOwned().Should().BeTrue();
        nullableStructSetting.FindProperty(nameof(NullableStructSetting.TenantId))!.IsNullable.Should().BeTrue();

        var stringOrder = model.FindEntityType(typeof(StrictStringOrder))!;
        stringOrder.IsTenantOwned().Should().BeTrue();
        stringOrder.FindProperty(nameof(StrictStringOrder.TenantId))!.IsNullable.Should().BeFalse();

        var optedOut = model.FindEntityType(typeof(OptedOutOrder))!;
        optedOut.IsTenantOwned().Should().BeFalse();
        optedOut.GetTenantPropertyName().Should().BeNull();

        var customNamed = model.FindEntityType(typeof(CustomPropertyOrder))!;
        customNamed.IsTenantOwned().Should().BeTrue();
        customNamed.GetTenantPropertyName().Should().Be(nameof(CustomPropertyOrder.OrgId));

        var ownedAddress = model.GetEntityTypes().Single(x => x.ClrType == typeof(ShippingAddress));
        ownedAddress.IsTenantOwned().Should().BeTrue();
        ownedAddress.GetTenantOwnerEntityType().Should().BeSameAs(order);
    }

    [Fact]
    public async Task should_filter_and_round_trip_required_and_nullable_generic_multi_tenant_entities()
    {
        await using var harness = await Harness.CreateAsync(guardReads: false, guardWrites: false);

        using (harness.CurrentTenant.Change("org-a"))
        {
            var db = harness.CreateContext();
            db.Orders.Add(
                new Order
                {
                    Id = new OrderId("order-a"),
                    TenantId = new OrganizationId("org-a"),
                    Name = "A",
                }
            );
            db.HostSettings.Add(new HostSetting { Id = Guid.CreateVersion7(), Name = "setting-a" });
            db.StructOrders.Add(new StructOrder { Id = Guid.CreateVersion7(), TenantId = default });
            db.NullableStructSettings.Add(new NullableStructSetting { Id = Guid.CreateVersion7(), Name = "struct-a" });
            await db.SaveChangesAsync(AbortToken);
        }

        using (harness.CurrentTenant.Change("org-b"))
        {
            var db = harness.CreateContext();
            db.Orders.Add(
                new Order
                {
                    Id = new OrderId("order-b"),
                    TenantId = new OrganizationId("org-b"),
                    Name = "B",
                }
            );
            db.HostSettings.Add(new HostSetting { Id = Guid.CreateVersion7(), Name = "setting-b" });
            db.StructOrders.Add(new StructOrder { Id = Guid.CreateVersion7(), TenantId = default });
            await db.SaveChangesAsync(AbortToken);
        }

        using (harness.CurrentTenant.Change(null))
        {
            var db = harness.CreateContext();
            db.HostSettings.Add(new HostSetting { Id = Guid.CreateVersion7(), Name = "host-only" });
            db.NullableStructSettings.Add(
                new NullableStructSetting { Id = Guid.CreateVersion7(), Name = "host-struct" }
            );
            await db.SaveChangesAsync(AbortToken);
        }

        using (harness.CurrentTenant.Change("org-a"))
        {
            var db = harness.CreateContext();
            var order = await db.Orders.SingleAsync(AbortToken);
            order.Id.Should().Be(new OrderId("order-a"));
            order.TenantId.Should().Be(new OrganizationId("org-a"));

            var setting = await db.HostSettings.SingleAsync(AbortToken);
            setting.Name.Should().Be("setting-a");
            setting.TenantId.Should().Be(new OrganizationId("org-a"));

            var structOrder = await db.StructOrders.SingleAsync(AbortToken);
            structOrder.TenantId.Should().Be(new OrganizationKey("org-a"));

            var nullableStruct = await db.NullableStructSettings.SingleAsync(AbortToken);
            nullableStruct.TenantId.Should().Be(new OrganizationKey("org-a"));

            (await db.Orders.IgnoreMultiTenancyFilter().CountAsync(AbortToken)).Should().Be(2);
        }

        using (harness.CurrentTenant.Change(null))
        {
            var db = harness.CreateContext();
            (await db.Orders.ToListAsync(AbortToken)).Should().BeEmpty();
            (await db.StructOrders.ToListAsync(AbortToken)).Should().BeEmpty();
            (await db.HostSettings.SingleAsync(AbortToken)).Name.Should().Be("host-only");
            (await db.NullableStructSettings.SingleAsync(AbortToken)).Name.Should().Be("host-struct");
        }
    }

    [Fact]
    public async Task should_stamp_unstamped_generic_multi_tenant_entities_with_and_without_write_guard()
    {
        foreach (var guardWrites in new[] { false, true })
        {
            await using var harness = await Harness.CreateAsync(guardReads: false, guardWrites: guardWrites);

            using (harness.CurrentTenant.Change("org-stamp"))
            {
                var db = harness.CreateContext();
                var order = new Order
                {
                    Id = new OrderId("order-stamped"),
                    TenantId = null!,
                    Name = "stamped",
                };
                var setting = new HostSetting { Id = Guid.CreateVersion7(), Name = "stamped-setting" };
                var structOrder = new StructOrder { Id = Guid.CreateVersion7(), TenantId = default };
                var strictString = new StrictStringOrder { Id = Guid.CreateVersion7(), TenantId = null! };

                db.Orders.Add(order);
                db.HostSettings.Add(setting);
                db.StructOrders.Add(structOrder);
                db.StrictStringOrders.Add(strictString);

                if (guardWrites)
                {
                    // GuardWrites stamps during tracking, before SaveChangesAsync.
                    order.TenantId.Should().Be(new OrganizationId("org-stamp"));
                    setting.TenantId.Should().Be(new OrganizationId("org-stamp"));
                    structOrder.TenantId.Should().Be(new OrganizationKey("org-stamp"));
                    strictString.TenantId.Should().Be("org-stamp");
                }

                await db.SaveChangesAsync(AbortToken);
            }

            using (harness.CurrentTenant.Change("org-stamp"))
            {
                var verify = harness.CreateContext();
                (await verify.Orders.SingleAsync(AbortToken)).TenantId.Should().Be(new OrganizationId("org-stamp"));
                (await verify.HostSettings.SingleAsync(AbortToken))
                    .TenantId.Should()
                    .Be(new OrganizationId("org-stamp"));
                (await verify.StructOrders.SingleAsync(AbortToken))
                    .TenantId.Should()
                    .Be(new OrganizationKey("org-stamp"));
                (await verify.StrictStringOrders.SingleAsync(AbortToken)).TenantId.Should().Be("org-stamp");
            }
        }
    }

    [Fact]
    public async Task should_enforce_read_guard_on_required_generic_entities_while_allowing_nullable_host_reads()
    {
        await using var harness = await Harness.CreateAsync(guardReads: true, guardWrites: true);

        using (harness.CurrentTenant.Change("org-a"))
        {
            var seed = harness.CreateContext();
            seed.Orders.Add(
                new Order
                {
                    Id = new OrderId("order-1"),
                    TenantId = new OrganizationId("org-a"),
                    Name = "A",
                }
            );
            seed.StructOrders.Add(
                new StructOrder { Id = Guid.CreateVersion7(), TenantId = new OrganizationKey("org-a") }
            );
            await seed.SaveChangesAsync(AbortToken);
        }

        using (harness.CurrentTenant.Change(null))
        using (harness.Bypass.BeginBypass())
        {
            var seedHost = harness.CreateContext();
            seedHost.HostSettings.Add(new HostSetting { Id = Guid.CreateVersion7(), Name = "host" });
            seedHost.NullableStructSettings.Add(
                new NullableStructSetting { Id = Guid.CreateVersion7(), Name = "host-s" }
            );
            await seedHost.SaveChangesAsync(AbortToken);
        }

        foreach (var missingTenant in new[] { null, "", "   " })
        {
            using var _ = harness.CurrentTenant.Change(missingTenant);
            var db = harness.CreateContext();

            await db
                .Orders.Invoking(x => x.ToListAsync(AbortToken))
                .Should()
                .ThrowAsync<MissingTenantContextException>();
            await db
                .StructOrders.Invoking(x => x.ToListAsync(AbortToken))
                .Should()
                .ThrowAsync<MissingTenantContextException>();
            await db
                .StrictStringOrders.Invoking(x => x.ToListAsync(AbortToken))
                .Should()
                .ThrowAsync<MissingTenantContextException>();

            // IgnoreMultiTenancyFilter lifts the read guard.
            (await db.Orders.IgnoreMultiTenancyFilter().CountAsync(AbortToken)).Should().Be(1);

            // Nullable host-optional variants keep returning host rows.
            (await db.HostSettings.SingleAsync(AbortToken)).Name.Should().Be("host");
            (await db.NullableStructSettings.SingleAsync(AbortToken)).Name.Should().Be("host-s");
        }
    }

    [Fact]
    public async Task should_enforce_write_guard_for_missing_tenant_cross_tenant_writes_and_owned_updates()
    {
        await using var harness = await Harness.CreateAsync(guardReads: true, guardWrites: true);

        using (harness.CurrentTenant.Change(null))
        {
            var db = harness.CreateContext();
            var addWithoutTenant = () =>
                db.Orders.Add(
                    new Order
                    {
                        Id = new OrderId("missing"),
                        TenantId = null!,
                        Name = "missing",
                    }
                );
            addWithoutTenant.Should().Throw<MissingTenantContextException>();
        }

        using (harness.CurrentTenant.Change("org-a"))
        {
            var db = harness.CreateContext();
            db.Orders.Add(
                new Order
                {
                    Id = new OrderId("order-a"),
                    TenantId = new OrganizationId("org-a"),
                    Name = "A",
                    Address = new ShippingAddress { City = "Cairo" },
                }
            );
            await db.SaveChangesAsync(AbortToken);
        }

        // Cross-tenant add
        using (harness.CurrentTenant.Change("org-a"))
        {
            var db = harness.CreateContext();
            db.Orders.Add(
                new Order
                {
                    Id = new OrderId("forged"),
                    TenantId = new OrganizationId("org-b"),
                    Name = "forged",
                }
            );
            await db.Invoking(x => x.SaveChangesAsync(AbortToken)).Should().ThrowAsync<CrossTenantWriteException>();
        }

        // Cross-tenant update and owned mutation
        using (harness.CurrentTenant.Change("org-a"))
        {
            var db = harness.CreateContext();
            var order = await db.Orders.SingleAsync(AbortToken);
            order.Address.City = "Alexandria";

            using (harness.CurrentTenant.Change("org-b"))
            {
                await db.Invoking(x => x.SaveChangesAsync(AbortToken)).Should().ThrowAsync<CrossTenantWriteException>();
            }
        }

        // Cross-tenant delete
        using (harness.CurrentTenant.Change("org-b"))
        {
            var db = harness.CreateContext();
            var order = await db.Orders.IgnoreMultiTenancyFilter().SingleAsync(AbortToken);
            db.Orders.Remove(order);
            await db.Invoking(x => x.SaveChangesAsync(AbortToken)).Should().ThrowAsync<CrossTenantWriteException>();
        }

        // Opted-out entity is not blocked without a tenant.
        using (harness.CurrentTenant.Change(null))
        {
            var db = harness.CreateContext();
            db.OptedOutOrders.Add(
                new OptedOutOrder { Id = Guid.CreateVersion7(), TenantId = new OrganizationId("org-a") }
            );
            await db.SaveChangesAsync(AbortToken);
            (await db.OptedOutOrders.CountAsync(AbortToken)).Should().Be(1);
        }
    }

    [Fact]
    public async Task should_reject_unmapped_or_non_string_converted_generic_multi_tenant_keys()
    {
        await using var unmappedConnection = new SqliteConnection("Data Source=:memory:");
        await unmappedConnection.OpenAsync(AbortToken);

        var buildUnmapped = () =>
        {
            var options = new DbContextOptionsBuilder<UnmappedGenericTenantContext>()
                .UseSqlite(unmappedConnection)
                .Options;
            using var db = new UnmappedGenericTenantContext(options);
            _ = db.Model;
        };

        buildUnmapped
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*is not mapped*value converter that stores a string*");

        var buildExplicitOnly = () =>
        {
            var options = new DbContextOptionsBuilder<ExplicitOnlyGenericTenantContext>()
                .UseSqlite(unmappedConnection)
                .Options;
            using var db = new ExplicitOnlyGenericTenantContext(options);
            _ = db.Model;
        };

        buildExplicitOnly
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*is not mapped*value converter that stores a string*");

        var buildBinary = () =>
        {
            var options = new DbContextOptionsBuilder<BinaryGenericTenantContext>()
                .UseSqlite(unmappedConnection)
                .Options;
            using var db = new BinaryGenericTenantContext(options);
            _ = db.Model;
        };

        buildBinary.Should().Throw<InvalidOperationException>().WithMessage("*must be a string*converter*");
    }

    [Fact]
    public void should_classify_multi_tenant_types_and_key_types_accurately()
    {
        HeadlessTenantPolicyExtensions.IsMultiTenantType(typeof(Order)).Should().BeTrue();
        HeadlessTenantPolicyExtensions.IsMultiTenantType(typeof(HostSetting)).Should().BeTrue();
        HeadlessTenantPolicyExtensions.IsMultiTenantType(typeof(IMultiTenant<OrganizationId>)).Should().BeTrue();
        HeadlessTenantPolicyExtensions.IsMultiTenantType(typeof(IMultiTenant)).Should().BeTrue();
        HeadlessTenantPolicyExtensions.IsMultiTenantType(typeof(DualMultiTenantRow)).Should().BeTrue();
        HeadlessTenantPolicyExtensions.IsMultiTenantType(typeof(ShippingAddress)).Should().BeFalse();

        HeadlessTenantPolicyExtensions.FindMultiTenantKeyType(typeof(Order)).Should().Be<OrganizationId>();
        HeadlessTenantPolicyExtensions
            .FindMultiTenantKeyType(typeof(IMultiTenant<OrganizationId>))
            .Should()
            .Be<OrganizationId>();
        HeadlessTenantPolicyExtensions.FindMultiTenantKeyType(typeof(DualMultiTenantRow)).Should().Be<OrganizationId>();
        HeadlessTenantPolicyExtensions.FindMultiTenantKeyType(typeof(ShippingAddress)).Should().BeNull();
    }

    public sealed record OrderId(string Value);

    public sealed record OrganizationId(string Value);

    public readonly record struct OrganizationKey(string Value);

    public readonly record struct UnmappedKey(string Value);

    public sealed class OrderIdConverter()
        : ValueConverter<OrderId, string>(id => id.Value, value => new OrderId(value));

    public sealed class OrganizationIdConverter()
        : ValueConverter<OrganizationId, string>(id => id.Value, value => new OrganizationId(value));

    public sealed class OrganizationKeyConverter()
        : ValueConverter<OrganizationKey, string>(id => id.Value, value => new OrganizationKey(value));

    public sealed class ShippingAddress
    {
        public string City { get; set; } = "";
    }

    public sealed class Order : AggregateRoot<OrderId>, IMultiTenant<OrganizationId>
    {
        public required OrganizationId TenantId { get; init; }

        public string Name { get; set; } = "";

        public ShippingAddress Address { get; set; } = new();
    }

    public sealed class HostSetting : AggregateRoot<Guid>, IMultiTenant<OrganizationId?>
    {
        public OrganizationId? TenantId { get; set; }

        public string Name { get; set; } = "";
    }

    public sealed class StructOrder : Entity<Guid>, IMultiTenant<OrganizationKey>
    {
        public required OrganizationKey TenantId { get; init; }
    }

    public sealed class NullableStructSetting : Entity<Guid>, IMultiTenant<OrganizationKey?>
    {
        public OrganizationKey? TenantId { get; set; }

        public string Name { get; set; } = "";
    }

    public sealed class StrictStringOrder : Entity<Guid>, IMultiTenant<string>
    {
        public required string TenantId { get; init; }
    }

    public sealed class OptedOutOrder : Entity<Guid>, IMultiTenant<OrganizationId>
    {
        public required OrganizationId TenantId { get; init; }
    }

    public sealed class CustomPropertyOrder : Entity<Guid>, IMultiTenant<OrganizationId>
    {
        public required OrganizationId OrgId { get; init; }

        OrganizationId IMultiTenant<OrganizationId>.TenantId => OrgId;
    }

    public sealed class DualMultiTenantRow : IMultiTenant, IMultiTenant<OrganizationId>
    {
        public required OrganizationId TenantId { get; init; }

        string? IMultiTenant<string?>.TenantId => TenantId.Value;
    }

    private sealed class UnmappedKeyOrder : Entity<Guid>, IMultiTenant<UnmappedKey>
    {
        public required UnmappedKey TenantId { get; init; }
    }

    private sealed class ExplicitOnlyGenericOrder : Entity<Guid>, IMultiTenant<UnmappedKey>
    {
        UnmappedKey IMultiTenant<UnmappedKey>.TenantId => default;
    }

    private sealed class BinaryKeyOrder : Entity<Guid>, IMultiTenant<Guid>
    {
        public required Guid TenantId { get; init; }
    }

    private sealed class UnmappedGenericTenantContext(DbContextOptions<UnmappedGenericTenantContext> options)
        : HeadlessDbContext(options)
    {
        public override string DefaultSchema => "";

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<UnmappedKeyOrder>();
        }
    }

    private sealed class ExplicitOnlyGenericTenantContext(DbContextOptions<ExplicitOnlyGenericTenantContext> options)
        : HeadlessDbContext(options)
    {
        public override string DefaultSchema => "";

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<ExplicitOnlyGenericOrder>();
        }
    }

    private sealed class BinaryGenericTenantContext(DbContextOptions<BinaryGenericTenantContext> options)
        : HeadlessDbContext(options)
    {
        public override string DefaultSchema => "";

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<BinaryKeyOrder>().Property(x => x.TenantId).HasConversion<byte[]>();
        }
    }

    public sealed class GenericTenantDbContext(DbContextOptions<GenericTenantDbContext> options)
        : HeadlessDbContext(options)
    {
        public DbSet<Order> Orders => Set<Order>();

        public DbSet<HostSetting> HostSettings => Set<HostSetting>();

        public DbSet<StructOrder> StructOrders => Set<StructOrder>();

        public DbSet<NullableStructSetting> NullableStructSettings => Set<NullableStructSetting>();

        public DbSet<StrictStringOrder> StrictStringOrders => Set<StrictStringOrder>();

        public DbSet<OptedOutOrder> OptedOutOrders => Set<OptedOutOrder>();

        public DbSet<CustomPropertyOrder> CustomPropertyOrders => Set<CustomPropertyOrder>();

        public override string DefaultSchema => "";

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
        {
            base.ConfigureConventions(configurationBuilder);
            configurationBuilder.Properties<OrderId>().HaveConversion<OrderIdConverter>().HaveMaxLength(64);
            configurationBuilder
                .Properties<OrganizationId>()
                .HaveConversion<OrganizationIdConverter>()
                .HaveMaxLength(64);
            configurationBuilder
                .Properties<OrganizationKey>()
                .HaveConversion<OrganizationKeyConverter>()
                .HaveMaxLength(64);
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Order>().OwnsOne(x => x.Address);
            modelBuilder.Entity<HostSetting>();
            modelBuilder.Entity<StructOrder>();
            modelBuilder.Entity<NullableStructSetting>();
            modelBuilder.Entity<StrictStringOrder>();
            modelBuilder.Entity<OptedOutOrder>().IsNotTenantOwned();
            modelBuilder.Entity<CustomPropertyOrder>().IsTenantOwned(nameof(CustomPropertyOrder.OrgId));
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly SqliteConnection _connection = new("Data Source=:memory:");
        private readonly List<AsyncServiceScope> _scopes = [];
        private ServiceProvider _provider = null!;

        public ICurrentTenant CurrentTenant => _provider.GetRequiredService<ICurrentTenant>();

        public ITenantWriteGuardBypass Bypass => _provider.GetRequiredService<ITenantWriteGuardBypass>();

        public static async Task<Harness> CreateAsync(bool guardReads, bool guardWrites)
        {
            var harness = new Harness();
            await harness._connection.OpenAsync(AbortToken);

            var services = new ServiceCollection();
            services.AddLogging();
            services.PostConfigure<TenantGuardOptions>(options =>
            {
                options.GuardReads = guardReads;
                options.GuardWrites = guardWrites;
            });
            services
                .AddHeadlessDbContext<GenericTenantDbContext>(options => options.UseSqlite(harness._connection))
                .AddDomainEvents();

            harness._provider = services.BuildServiceProvider(validateScopes: true);
            await harness.CreateContext().Database.EnsureCreatedAsync(AbortToken);

            return harness;
        }

        public GenericTenantDbContext CreateContext()
        {
            var scope = _provider.CreateAsyncScope();
            _scopes.Add(scope);
            return scope.ServiceProvider.GetRequiredService<GenericTenantDbContext>();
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
