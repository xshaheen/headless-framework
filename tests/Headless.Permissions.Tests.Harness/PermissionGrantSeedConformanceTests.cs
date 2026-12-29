// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless;
using Headless.Caching;
using Headless.MultiTenancy;
using Headless.Permissions;
using Headless.Permissions.Testing;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Tests;

/// <summary>
/// <c>SeedPermissionGrantsAsync</c> on every database engine: the grants it writes through
/// <see cref="IPermissionGrantRepository"/> are the ones the store reads, batched atomically, optionally inside an
/// <see cref="IUnitOfWork"/>, and never hidden by a status cached before them.
/// </summary>
public abstract class PermissionGrantSeedConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : IPermissionsStorageFixture
{
    private const string _Schema = "permissions_seed";
    private const string _Role = PermissionGrantProviderNames.Role;

    [Theory]
    [InlineData(0, 0)]
    [InlineData(72, 1)]
    [InlineData(100, 1)]
    [InlineData(101, 2)]
    public async Task should_grant_every_name_in_atomic_batches(int count, int expectedInserts)
    {
        // given
        using var host = await _StartHostAsync(new TestCurrentTenant());
        if (fixture.SupportsStatementInsertCounter)
        {
            await fixture.CreateInsertCommandCounterAsync(_Schema, AbortToken);
        }

        var names = Enumerable.Range(0, count).Select(index => $"Seed.Permission.{index}").ToArray();

        // when
        await host.Services.SeedPermissionGrantsAsync(names, _Role, "admin", tenantId: null, AbortToken);

        // then
        var stored = await _Repository(host).GetListAsync(_Role, "admin", AbortToken);
        stored.Select(x => x.Name).Should().BeEquivalentTo(names);
        stored.Should().OnlyContain(x => x.IsGranted && x.TenantId == null && x.UpdatedAt == null);
        stored.Should().OnlyHaveUniqueItems(x => x.Id);
        if (fixture.SupportsStatementInsertCounter)
        {
            (await fixture.ReadInsertCommandCountAsync(_Schema, AbortToken)).Should().Be(expectedInserts);
        }
    }

    [Fact]
    public async Task should_stamp_grants_with_the_registered_clock_and_grant_a_repeated_name_once()
    {
        // given
        var now = new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var clock = Substitute.For<TimeProvider>();
        clock.GetUtcNow().Returns(now);
        using var host = await _StartHostAsync(new TestCurrentTenant(), services => services.AddSingleton(clock));

        // when
        await host.Services.SeedPermissionGrantsAsync(
            ["Users.Create", "Users.Create"],
            _Role,
            "admin",
            null,
            AbortToken
        );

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

        // when
        await host.Services.SeedPermissionGrantsAsync(["Users.Create"], _Role, "admin", "tenant-a", AbortToken);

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
    public async Task should_roll_back_and_commit_with_an_enlisted_unit_and_evict_cache_only_on_commit()
    {
        // given — cache "undefined" for Users.Create under tenant-a
        var tenant = new TestCurrentTenant { Id = "tenant-a" };
        using var host = await _StartHostAsync(tenant);
        var store = _CreateStore(host, tenant);
        var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
        (await store.IsGrantedAsync("Users.Create", _Role, "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
        await using var connection = fixture.CreateConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        // when — enlisted seed rolls back: rows are discarded and cache stays untouched
        await fixture.RunUnitOfWorkAsync(
            factory,
            connection,
            async unit =>
            {
                await host.Services.SeedPermissionGrantsAsync(
                    unit,
                    ["Users.Create"],
                    _Role,
                    "admin",
                    "tenant-a",
                    AbortToken
                );
                await unit.RollbackAsync();
            },
            AbortToken
        );

        (await _Repository(host).GetListAsync(_Role, "admin", AbortToken)).Should().BeEmpty();
        (await store.IsGrantedAsync("Users.Create", _Role, "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);

        // when — enlisted seed commits: rows persist and cached "undefined" is evicted on completion
        await fixture.RunUnitOfWorkAsync(
            factory,
            connection,
            unit =>
                host.Services.SeedPermissionGrantsAsync(unit, ["Users.Create"], _Role, "admin", "tenant-a", AbortToken),
            AbortToken
        );

        // then
        (await _Repository(host).GetListAsync(_Role, "admin", AbortToken))
            .Should()
            .ContainSingle()
            .Which.Name.Should()
            .Be("Users.Create");
        (await store.IsGrantedAsync("Users.Create", _Role, "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
    }

    [Fact]
    public async Task should_fail_and_write_nothing_when_the_subject_already_holds_one_of_the_names()
    {
        // given — a conflict in a second 100-row batch must roll back the entire atomic insert
        using var host = await _StartHostAsync(new TestCurrentTenant());
        await host.Services.SeedPermissionGrantsAsync(["Users.Create"], _Role, "admin", null, AbortToken);
        string[] names = [.. Enumerable.Range(0, 100).Select(index => $"Seed.Permission.{index}"), "Users.Create"];

        // when
        var act = async () => await host.Services.SeedPermissionGrantsAsync(names, _Role, "admin", null, AbortToken);

        // then
        await act.Should().ThrowAsync<DbException>();
        (await _Repository(host).GetListAsync(_Role, "admin", AbortToken))
            .Should()
            .ContainSingle()
            .Which.Name.Should()
            .Be("Users.Create");
    }

    [Fact]
    public async Task should_refuse_keys_a_database_would_change_and_a_provider_without_a_repository()
    {
        // given
        using var host = await _StartHostAsync(new TestCurrentTenant());
        await using var emptyServices = new ServiceCollection().BuildServiceProvider();

        // when
        var paddedName = async () =>
            await host.Services.SeedPermissionGrantsAsync(["Users.Create "], _Role, "admin", null, AbortToken);
        var paddedKey = async () =>
            await host.Services.SeedPermissionGrantsAsync(["Users.Create"], _Role, "admin ", null, AbortToken);
        var paddedTenant = async () =>
            await host.Services.SeedPermissionGrantsAsync(["Users.Create"], _Role, "admin", "a ", AbortToken);
        var emptyTenant = async () =>
            await host.Services.SeedPermissionGrantsAsync(["Users.Create"], _Role, "admin", "", AbortToken);
        var noRepository = async () =>
            await emptyServices.SeedPermissionGrantsAsync(["Users.Create"], _Role, "admin", null, AbortToken);

        // then
        await paddedName.Should().ThrowAsync<ArgumentException>().WithParameterName("permissionNames");
        await paddedKey.Should().ThrowAsync<ArgumentException>().WithParameterName("providerKey");
        await paddedTenant.Should().ThrowAsync<ArgumentException>().WithParameterName("tenantId");
        await emptyTenant.Should().ThrowAsync<ArgumentException>().WithParameterName("tenantId");
        await noRepository
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*IPermissionGrantRepository*AddHeadlessPermissions*");
    }

    [Fact]
    public async Task should_use_registered_guid_generator_when_seeding()
    {
        // given
        var expectedId = Guid.Parse("01960000-0000-7000-8000-000000000042");
        var guidGenerator = Substitute.For<IGuidGenerator>();
        guidGenerator.Create().Returns(expectedId);
        using var host = await _StartHostAsync(new TestCurrentTenant(), services =>
            services.AddSingleton(guidGenerator)
        );

        // when
        await host.Services.SeedPermissionGrantsAsync(["Users.Create"], _Role, "admin", tenantId: null, AbortToken);

        // then
        var stored = await _Repository(host).GetListAsync(_Role, "admin", AbortToken);
        stored.Should().ContainSingle().Which.Id.Should().Be(expectedId);
    }

    [Fact]
    public async Task should_evict_cache_on_commit_even_when_seeding_service_scope_is_disposed_first()
    {
        // given — warm "undefined" cache entry under tenant-a
        var tenant = new TestCurrentTenant { Id = "tenant-a" };
        using var host = await _StartHostAsync(tenant);
        var store = _CreateStore(host, tenant);
        var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
        (await store.IsGrantedAsync("Users.Create", _Role, "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
        await using var connection = fixture.CreateConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        // when — seed using a short-lived scope that is disposed before the unit commits
        await fixture.RunUnitOfWorkAsync(
            factory,
            connection,
            async unit =>
            {
                await using var scope = host.Services.CreateAsyncScope();
                await scope.ServiceProvider.SeedPermissionGrantsAsync(
                    unit,
                    ["Users.Create"],
                    _Role,
                    "admin",
                    "tenant-a",
                    AbortToken
                );
            },
            AbortToken
        );

        // then — OnCompleted ran cleanly without ObjectDisposedException and evicted the stale cache entry
        (await store.IsGrantedAsync("Users.Create", _Role, "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
    }

    [Fact]
    public async Task should_validate_unit_and_arguments_on_enlisted_seeding_including_empty_batches()
    {
        // given
        using var host = await _StartHostAsync(new TestCurrentTenant());
        var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();

        // when — completed unit must be rejected even on an empty names batch
        await using var connection = fixture.CreateConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        IUnitOfWork? completedUnit = null;
        await fixture.RunUnitOfWorkAsync(
            factory,
            connection,
            unit =>
            {
                completedUnit = unit;
                return Task.CompletedTask;
            },
            AbortToken
        );

        var services = host.Services;
        var completedEmptyAct = async () =>
            await services.SeedPermissionGrantsAsync(completedUnit!, [], _Role, "admin", tenantId: null, AbortToken);

        // then
        await completedEmptyAct.Should().ThrowAsync<InvalidOperationException>();

        // when — wrong database unit must be rejected on both empty and non-empty batches
        await using var otherConnection = fixture.CreateConnection(fixture.OtherDatabaseConnectionString);
        await otherConnection.OpenAsync(AbortToken);
        await fixture.RunUnitOfWorkAsync(
            factory,
            otherConnection,
            async wrongDbUnit =>
            {
                var wrongDbEmptyAct = () =>
                    host.Services.SeedPermissionGrantsAsync(
                        wrongDbUnit,
                        [],
                        _Role,
                        "admin",
                        tenantId: null,
                        AbortToken
                    );
                var wrongDbNonEmptyAct = () =>
                    host.Services.SeedPermissionGrantsAsync(
                        wrongDbUnit,
                        ["Users.Create"],
                        _Role,
                        "admin",
                        tenantId: null,
                        AbortToken
                    );
                var paddedKeyAct = () =>
                    host.Services.SeedPermissionGrantsAsync(
                        wrongDbUnit,
                        ["Users.Create"],
                        _Role,
                        "admin ",
                        tenantId: null,
                        AbortToken
                    );

                await wrongDbEmptyAct.Should().ThrowAsync<InvalidOperationException>();
                await wrongDbNonEmptyAct.Should().ThrowAsync<InvalidOperationException>();
                await paddedKeyAct.Should().ThrowAsync<ArgumentException>().WithParameterName("providerKey");
            },
            AbortToken
        );
    }

    private async Task<IHost> _StartHostAsync(
        TestCurrentTenant tenant,
        Action<IServiceCollection>? configureServices = null
    )
    {
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        var host = fixture.CreateHost(_Schema, configureServices: services =>
        {
            services.AddSingleton<ICurrentTenant>(tenant);
            configureServices?.Invoke(services);
        });
        await host.StartAsync(AbortToken);

        return host;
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
}
