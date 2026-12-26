// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless;
using Headless.Caching;
using Headless.Hosting;
using Headless.MultiTenancy;
using Headless.Permissions;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Tests;

/// <summary>
/// <c>SeedPermissionGrantsAsync</c> on every database engine: the grants it writes are the ones the store reads, in
/// one statement, on the context's transaction, and never hidden by a status cached before them.
/// </summary>
public abstract class PermissionGrantSeedConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : IPermissionsStorageFixture
{
    private const string _Schema = "permissions_seed";
    private const string _Role = PermissionGrantProviderNames.Role;

    [Theory]
    [InlineData(0, 0)]
    [InlineData(72, 1)]
    [InlineData(1000, 1)]
    [InlineData(1001, 2)]
    public async Task should_grant_every_name_in_one_insert_per_thousand(int count, int expectedInserts)
    {
        // given
        using var host = await _StartHostAsync(new TestCurrentTenant());
        await fixture.CreateInsertCommandCounterAsync(_Schema, AbortToken);
        await using var db = _CreateContext(host);
        var names = Enumerable.Range(0, count).Select(index => $"Seed.Permission.{index}").ToArray();

        // when
        await db.SeedPermissionGrantsAsync(names, _Role, "admin", tenantId: null, AbortToken);

        // then
        var stored = await _Repository(host).GetListAsync(_Role, "admin", AbortToken);
        stored.Select(x => x.Name).Should().BeEquivalentTo(names);
        stored.Should().OnlyContain(x => x.IsGranted && x.TenantId == null && x.UpdatedAt == null);
        stored.Should().OnlyHaveUniqueItems(x => x.Id);
        (await fixture.ReadInsertCommandCountAsync(_Schema, AbortToken)).Should().Be(expectedInserts);
    }

    [Fact]
    public async Task should_stamp_grants_with_the_registered_clock_and_grant_a_repeated_name_once()
    {
        // given
        var now = new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var clock = Substitute.For<TimeProvider>();
        clock.GetUtcNow().Returns(now);
        using var host = await _StartHostAsync(new TestCurrentTenant());
        await using var services = new ServiceCollection().AddSingleton(clock).BuildServiceProvider();
        await using var db = _CreateContext(services);

        // when
        await db.SeedPermissionGrantsAsync(["Users.Create", "Users.Create"], _Role, "admin", null, AbortToken);

        // then
        var stored = await _Repository(host).GetListAsync(_Role, "admin", AbortToken);
        stored.Should().ContainSingle().Which.CreatedAt.Should().Be(now);
    }

    [Fact]
    public async Task should_write_to_the_given_tenant_and_replace_its_cached_status_whatever_the_ambient_tenant()
    {
        // given a check cached "undefined" for tenant-a, and another tenant is ambient when the test seeds
        var tenant = new TestCurrentTenant { Id = "tenant-a" };
        using var host = await _StartHostAsync(tenant);
        var store = _CreateStore(host, tenant);
        (await store.IsGrantedAsync("Users.Create", _Role, "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
        var cache = host.Services.GetRequiredService<ICache<PermissionGrantCacheItem>>();
        var cacheKey = PermissionGrantCacheItem.CalculateCacheKey("Users.Create", _Role, "admin");
        (await cache.GetAsync(cacheKey, AbortToken)).HasValue.Should().BeTrue();
        tenant.Id = "tenant-b";
        await using var db = _CreateContext(host);

        // when
        await db.SeedPermissionGrantsAsync(["Users.Create"], _Role, "admin", "tenant-a", AbortToken);

        // then
        tenant.Id.Should().Be("tenant-b");
        (await store.IsGrantedAsync("Users.Create", _Role, "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
        tenant.Id = "tenant-a";
        (await store.IsGrantedAsync("Users.Create", _Role, "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
    }

    [Fact]
    public async Task should_roll_back_with_the_contexts_transaction()
    {
        // given
        using var host = await _StartHostAsync(new TestCurrentTenant());
        await using var db = _CreateContext(host);

        // when
        await using (var transaction = await db.Database.BeginTransactionAsync(AbortToken))
        {
            await db.SeedPermissionGrantsAsync(["Users.Create"], _Role, "admin", null, AbortToken);
            (await db.Set<PermissionGrantRecord>().CountAsync(AbortToken)).Should().Be(1);
            await transaction.RollbackAsync(AbortToken);
        }

        // then
        (await _Repository(host).GetListAsync(_Role, "admin", AbortToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_fail_and_write_nothing_when_the_subject_already_holds_one_of_the_names()
    {
        // given
        using var host = await _StartHostAsync(new TestCurrentTenant());
        await using var db = _CreateContext(host);
        await db.SeedPermissionGrantsAsync(["Users.Create"], _Role, "admin", null, AbortToken);

        // when
        var act = async () =>
            await db.SeedPermissionGrantsAsync(["Users.Delete", "Users.Create"], _Role, "admin", null, AbortToken);

        // then
        await act.Should().ThrowAsync<DbException>();
        (await _Repository(host).GetListAsync(_Role, "admin", AbortToken))
            .Should()
            .ContainSingle()
            .Which.Name.Should()
            .Be("Users.Create");
    }

    [Fact]
    public async Task should_replace_the_cached_statuses_of_the_statements_written_before_a_failed_one()
    {
        // given a cached "undefined" for a name in the first statement, and a conflict in the second
        var tenant = new TestCurrentTenant();
        using var host = await _StartHostAsync(tenant);
        var store = _CreateStore(host, tenant);
        await using var db = _CreateContext(host);
        await db.SeedPermissionGrantsAsync(["Users.Delete"], _Role, "admin", null, AbortToken);
        (await store.IsGrantedAsync("Users.Create", _Role, "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
        string[] names =
        [
            "Users.Create",
            .. Enumerable.Range(0, 999).Select(index => $"Seed.Permission.{index}"),
            "Users.Delete",
        ];

        // when
        var act = async () => await db.SeedPermissionGrantsAsync(names, _Role, "admin", null, AbortToken);

        // then
        await act.Should().ThrowAsync<DbException>();
        (await store.IsGrantedAsync("Users.Create", _Role, "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
    }

    [Fact]
    public async Task should_refuse_keys_a_database_would_change_and_a_model_without_grants()
    {
        // given
        await using var services = new ServiceCollection().BuildServiceProvider();
        await using var db = _CreateContext(services);
        var builder = new DbContextOptionsBuilder<UnmappedDbContext>();
        fixture.UseEntityFrameworkProvider(builder, fixture.ConnectionString);
        await using var unmapped = new UnmappedDbContext(builder.Options);

        // when
        var paddedName = async () =>
            await db.SeedPermissionGrantsAsync(["Users.Create "], _Role, "admin", null, AbortToken);
        var paddedKey = async () =>
            await db.SeedPermissionGrantsAsync(["Users.Create"], _Role, "admin ", null, AbortToken);
        var paddedTenant = async () =>
            await db.SeedPermissionGrantsAsync(["Users.Create"], _Role, "admin", "a ", AbortToken);
        var emptyTenant = async () =>
            await db.SeedPermissionGrantsAsync(["Users.Create"], _Role, "admin", "", AbortToken);
        var noGrants = async () =>
            await unmapped.SeedPermissionGrantsAsync(["Users.Create"], _Role, "admin", null, AbortToken);

        // then
        await paddedName.Should().ThrowAsync<ArgumentException>().WithParameterName("permissionNames");
        await paddedKey.Should().ThrowAsync<ArgumentException>().WithParameterName("providerKey");
        await paddedTenant.Should().ThrowAsync<ArgumentException>().WithParameterName("tenantId");
        await emptyTenant.Should().ThrowAsync<ArgumentException>().WithParameterName("tenantId");
        await noGrants
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*UnmappedDbContext*ConfigureHeadlessPermissions*");
    }

    private async Task<IHost> _StartHostAsync(TestCurrentTenant tenant)
    {
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        var host = fixture.CreateHost(_Schema, configureServices: services =>
            services.AddSingleton<ICurrentTenant>(tenant)
        );
        await host.StartAsync(AbortToken);

        return host;
    }

    private SeedDbContext _CreateContext(IHost host)
    {
        return _CreateContext(host.Services);
    }

    private SeedDbContext _CreateContext(IServiceProvider services)
    {
        var builder = new DbContextOptionsBuilder<SeedDbContext>().UseApplicationServiceProvider(services);
        fixture.UseEntityFrameworkProvider(builder, fixture.ConnectionString);

        return new SeedDbContext(builder.Options);
    }

    private static IPermissionGrantRepository _Repository(IHost host)
    {
        return host.Services.GetRequiredService<IPermissionGrantRepository>();
    }

    private static PermissionGrantStore _CreateStore(IHost host, ICurrentTenant tenant)
    {
        // The storage-only host does not register the definition manager's dependencies. The store caches a status only
        // for a defined permission.
        var definitions = Substitute.For<IPermissionDefinitionManager>();
        var permission = new PermissionDefinitionContext()
            .AddGroup("Users")
            .AddChild(Permission.FromRuntimeName("Users.Create"));
        definitions.GetPermissionsAsync(Arg.Any<CancellationToken>()).Returns([permission]);

        return new PermissionGrantStore(
            definitions,
            _Repository(host),
            new SequentialGuidGenerator(SequentialGuidType.Version7),
            host.Services.GetRequiredService<ICache<PermissionGrantCacheItem>>(),
            tenant,
            Options.Create(new PermissionManagementOptions()),
            NullLogger<PermissionGrantStore>.Instance
        );
    }

    private sealed class SeedDbContext(DbContextOptions<SeedDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureHeadlessPermissions(
                new PermissionsStorageOptions { Schema = _Schema },
                HeadlessStorageNaming.ForProvider(Database.ProviderName)
            );
            // The table has no such column, so every test here fails if the insert names a shadow property.
            modelBuilder.Entity<PermissionGrantRecord>().Property<string>("Shadow");
        }
    }

    private sealed class UnmappedDbContext(DbContextOptions<UnmappedDbContext> options) : DbContext(options);
}
