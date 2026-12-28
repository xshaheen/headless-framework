// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Hosting;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class SetupHeadlessTenancyCatalogTests : TestBase
{
    [Fact]
    public void should_throw_when_catalog_is_configured_with_no_storage_provider()
    {
        // given
        var builder = Host.CreateApplicationBuilder();

        // when
        var act = () => builder.AddHeadlessTenancy(tenancy => tenancy.Catalog(_ => { }));

        // then
        act.Should().Throw<InvalidOperationException>().WithMessage("*exactly one storage provider*");
    }

    [Fact]
    public void should_throw_when_catalog_is_configured_with_two_storage_providers()
    {
        // given
        var builder = Host.CreateApplicationBuilder();

        // when
        var act = () =>
            builder.AddHeadlessTenancy(tenancy =>
                tenancy.Catalog(catalog =>
                {
                    catalog.UseInMemory(_ => { });
                    catalog.UseInMemory(_ => { });
                })
            );

        // then
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void should_record_accessor_capability_when_a_store_is_configured()
    {
        // given
        var builder = Host.CreateApplicationBuilder();

        // when
        builder.AddHeadlessTenancy(tenancy => tenancy.Catalog(catalog => catalog.UseInMemory(_ => { })));

        // then
        var manifest = builder.Services.GetOrAddTenantPostureManifest();
        var seam = manifest.GetSeam(TenantCatalogPosture.Seam);
        seam.Should().NotBeNull();
        seam!.Capabilities.Should().Contain(TenantCatalogPosture.AccessorCapability);
    }

    [Fact]
    public async Task should_replace_the_default_null_accessor_with_the_catalog_backed_accessor()
    {
        // given
        var builder = Host.CreateApplicationBuilder();
        builder.AddHeadlessTenancy(tenancy =>
            tenancy.Catalog(catalog =>
                catalog.UseInMemory(options =>
                    options.Tenants.Add(new TenantInfo("ten_1", "acme", "Acme", isEnabled: true))
                )
            )
        );
        builder.Services.AddHeadlessCaching(setup => setup.UseInMemory());
        // A real host wires ambient tenant context through Api/Jobs/Messaging (each of
        // which references Headless.Core); Headless.MultiTenancy cannot register it itself (a
        // no-cycle architecture constraint), so this test simulates that wiring directly.
        builder.Services.AddSingleton<ICurrentTenantAccessor>(AsyncLocalCurrentTenantAccessor.Instance);
        builder.Services.AddSingleton<ICurrentTenant, CurrentTenant>();

        await using var provider = builder.Services.BuildServiceProvider();

        using var scope = provider.CreateScope();

        // when
        var accessor = scope.ServiceProvider.GetRequiredService<ICurrentTenantInfo>();

        // then
        accessor.Should().BeOfType<TenantCatalogCurrentTenantInfo>();
    }

    [Fact]
    public async Task should_resolve_a_working_catalog_service_end_to_end_through_in_memory_storage()
    {
        // given
        var builder = Host.CreateApplicationBuilder();
        builder.AddHeadlessTenancy(tenancy =>
            tenancy.Catalog(catalog =>
                catalog.UseInMemory(options =>
                    options.Tenants.Add(new TenantInfo("ten_1", "acme", "Acme", isEnabled: true))
                )
            )
        );
        builder.Services.AddHeadlessCaching(setup => setup.UseInMemory());

        await using var provider = builder.Services.BuildServiceProvider();

        using var scope = provider.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ITenantCatalogService>();

        // when
        var outcome = await service.ResolveAsync("acme", AbortToken);

        // then
        outcome.Kind.Should().Be(TenantResolutionKind.Resolved);
        outcome.Tenant!.Id.Should().Be("ten_1");
    }

    [Fact]
    public async Task should_register_the_cache_invalidator_as_a_singleton_that_evicts_the_catalog_cache()
    {
        // given
        var builder = Host.CreateApplicationBuilder();
        builder.AddHeadlessTenancy(tenancy =>
            tenancy.Catalog(catalog =>
                catalog.UseInMemory(options =>
                    options.Tenants.Add(new TenantInfo("ten_1", "acme", "Acme", isEnabled: true))
                )
            )
        );
        builder.Services.AddHeadlessCaching(setup => setup.UseInMemory());

        await using var provider = builder.Services.BuildServiceProvider();
        var cache = provider.GetRequiredService<ICache<TenantIdentifierCacheItem>>();
        using (var scope = provider.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ITenantCatalogService>().ResolveAsync("acme", AbortToken);
        }

        (await cache.GetAsync(TenantIdentifierCacheItem.CalculateCacheKey("acme"), AbortToken))
            .HasValue.Should()
            .BeTrue();

        // when
        var invalidator = provider.GetRequiredService<ITenantCatalogCacheInvalidator>();
        await invalidator.InvalidateIdentifierAsync("acme", AbortToken);

        // then
        invalidator.Should().BeSameAs(provider.GetRequiredService<ITenantCatalogCacheInvalidator>());
        var entry = await cache.GetAsync(TenantIdentifierCacheItem.CalculateCacheKey("acme"), AbortToken);
        entry.HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_seed_the_in_memory_store_from_the_service_provider_aware_overload()
    {
        // given — the Action<TOptions, IServiceProvider> arm of the provider overload trio: seed data
        // that is only available from a registered service.
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton(new TenantSeedSource("ten_1", "acme", "Acme"));
        builder.AddHeadlessTenancy(tenancy =>
            tenancy.Catalog(catalog =>
                catalog.UseInMemory(
                    (options, serviceProvider) =>
                    {
                        var source = serviceProvider.GetRequiredService<TenantSeedSource>();
                        options.Tenants.Add(new TenantInfo(source.Id, source.Identifier, source.Name, isEnabled: true));
                    }
                )
            )
        );
        builder.Services.AddHeadlessCaching(setup => setup.UseInMemory());

        await using var provider = builder.Services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ITenantCatalogService>();

        // when
        var outcome = await service.ResolveAsync("acme", AbortToken);

        // then
        outcome.Kind.Should().Be(TenantResolutionKind.Resolved);
        outcome.Tenant!.Id.Should().Be("ten_1");
        outcome.Tenant.Name.Should().Be("Acme");
    }

    private sealed record TenantSeedSource(string Id, string Identifier, string Name);

    [Fact]
    public async Task should_fail_host_startup_when_in_memory_seeds_have_duplicate_normalized_identifiers()
    {
        // given — the in-memory arm through the full DI wiring. The seed options are validated on start, so a
        // duplicate stops IHost.StartAsync before any request could reach the store; the plain
        // InvalidOperationException constructor guard (InMemoryTenantStoreTests) covers direct construction
        // that bypasses DI.
        var builder = Host.CreateApplicationBuilder();
        builder.AddHeadlessTenancy(tenancy =>
            tenancy.Catalog(catalog =>
                catalog.UseInMemory(options =>
                {
                    options.Tenants.Add(new TenantInfo("ten_1", "Acme", "Acme", isEnabled: true));
                    options.Tenants.Add(new TenantInfo("ten_2", " acme ", "Acme Duplicate", isEnabled: true));
                })
            )
        );
        builder.Services.AddHeadlessCaching(setup => setup.UseInMemory());

        using var host = builder.Build();

        // when
        var act = () => host.StartAsync(AbortToken);

        // then
        await act.Should().ThrowAsync<OptionsValidationException>().WithMessage("*normalize to the same identifier*");
    }

    [Fact]
    public async Task should_fail_host_startup_when_max_identifier_length_exceeds_the_hostname_limit()
    {
        // given
        var builder = Host.CreateApplicationBuilder();
        builder.AddHeadlessTenancy(tenancy =>
            tenancy.Catalog(catalog =>
            {
                catalog.ConfigureOptions(options =>
                    options.MaxIdentifierLength = TenantCatalogOptions.MaxIdentifierLengthLimit + 1
                );
                catalog.UseInMemory(_ => { });
            })
        );
        builder.Services.AddHeadlessCaching(setup => setup.UseInMemory());

        using var host = builder.Build();

        // when
        var act = () => host.StartAsync(AbortToken);

        // then
        await act.Should().ThrowAsync<OptionsValidationException>().WithMessage("*MaxIdentifierLength*");
    }

    [Fact]
    public async Task should_fail_startup_when_an_accessor_only_catalog_has_no_caching_provider()
    {
        // given — a store is configured but the host never called AddHeadlessCaching(...). Accessor-only
        // posture is deliberately not exempt: ICurrentTenantInfo reads go through the same
        // TenantCatalogService and its two ICache<T> dependencies.
        var builder = Host.CreateApplicationBuilder();
        builder.AddHeadlessTenancy(tenancy => tenancy.Catalog(catalog => catalog.UseInMemory(_ => { })));

        await using var provider = builder.Services.BuildServiceProvider();

        // when — the shared Headless.Hosting check runs in StartingAsync, before any StartAsync
        var act = () => _RunStartingAsync(provider);

        // then
        (await act.Should().ThrowAsync<MissingRequiredServiceException>())
            .Which.MissingServices.Should()
            .OnlyContain(missing => missing.Remedy.Contains("AddHeadlessCaching(...)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_start_when_a_catalog_host_registers_a_caching_provider()
    {
        // given
        var builder = Host.CreateApplicationBuilder();
        builder.AddHeadlessTenancy(tenancy => tenancy.Catalog(catalog => catalog.UseInMemory(_ => { })));
        builder.Services.AddHeadlessCaching(setup => setup.UseInMemory());

        await using var provider = builder.Services.BuildServiceProvider();

        // when
        var act = () => _RunStartingAsync(provider);

        // then — the open-generic ICache<> the provider registers satisfies both closed requirements
        await act.Should().NotThrowAsync();
    }

    private static async Task _RunStartingAsync(IServiceProvider provider)
    {
        foreach (var service in provider.GetServices<IHostedService>().OfType<IHostedLifecycleService>())
        {
            await service.StartingAsync(AbortToken);
        }
    }

    [Fact]
    public async Task should_enumerate_seeded_tenants_through_the_directory_capability()
    {
        // given
        var builder = Host.CreateApplicationBuilder();
        builder.AddHeadlessTenancy(tenancy =>
            tenancy.Catalog(catalog =>
                catalog.UseInMemory(options =>
                {
                    options.Tenants.Add(new TenantInfo("ten_1", "acme", "Acme", isEnabled: true));
                    options.Tenants.Add(new TenantInfo("ten_2", "globex", "Globex", isEnabled: false));
                })
            )
        );

        await using var provider = builder.Services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        // when
        var directory = scope.ServiceProvider.GetRequiredService<ITenantDirectory>();
        var all = await directory.GetAllAsync(AbortToken);

        // then
        all.Should().HaveCount(2);
    }

    [Fact]
    public async Task should_preserve_consumer_current_tenant_info_registered_before_add_headless_tenancy()
    {
        // given
        var builder = Host.CreateApplicationBuilder();
        var custom = Substitute.For<ICurrentTenantInfo>();
        builder.Services.AddScoped(_ => custom);

        // when
        builder.AddHeadlessTenancy(tenancy => tenancy.Catalog(catalog => catalog.UseInMemory(_ => { })));
        builder.Services.AddHeadlessCaching(setup => setup.UseInMemory());
        builder.Services.AddSingleton<ICurrentTenantAccessor>(AsyncLocalCurrentTenantAccessor.Instance);
        builder.Services.AddSingleton<ICurrentTenant, CurrentTenant>();

        await using var provider = builder.Services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        // then - Catalog(...) replaces only the NullCurrentTenantInfo fallback, never a consumer's implementation
        scope.ServiceProvider.GetRequiredService<ICurrentTenantInfo>().Should().BeSameAs(custom);
    }

    [Fact]
    public async Task should_fail_startup_with_catalog_resolution_without_store_when_catalog_is_omitted()
    {
        // given - resolution capability recorded without configuring Catalog(...)
        var builder = Host.CreateApplicationBuilder();
        builder.AddHeadlessTenancy(tenancy =>
            tenancy.RecordSeam(
                TenantCatalogPosture.Seam,
                TenantPostureStatus.Enforcing,
                TenantCatalogPosture.ResolutionCapability
            )
        );

        await using var provider = builder.Services.BuildServiceProvider();
        var validator = provider
            .GetServices<IHeadlessStartupValidator>()
            .Single(service =>
                string.Equals(service.GetType().Name, "HeadlessTenancyStartupValidator", StringComparison.Ordinal)
            );

        // when
        var act = () => validator.ValidateAsync(AbortToken);

        // then
        var exception = (await act.Should().ThrowAsync<HeadlessTenancyValidationException>()).Which;
        exception.Diagnostics.Should().Contain(diagnostic => diagnostic.Code == "CATALOG_RESOLUTION_WITHOUT_STORE");
    }
}
