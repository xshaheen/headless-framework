// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Permissions;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests.Setup;

public sealed class PermissionGrantProviderRegistrationTests : TestBase
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void should_list_a_built_in_provider_once_when_the_app_adds_it_too(bool beforeAddHeadlessPermissions)
    {
        // given
        var services = new ServiceCollection();

        // when
        if (beforeAddHeadlessPermissions)
        {
            services.AddPermissionGrantProvider<RolePermissionGrantProvider>();
            services.AddHeadlessPermissions(setup => setup.UseEntityFramework<RegistrationTestDbContext>());
        }
        else
        {
            services.AddHeadlessPermissions(setup => setup.UseEntityFramework<RegistrationTestDbContext>());
            services.AddPermissionGrantProvider<RolePermissionGrantProvider>();
        }

        using var provider = services.BuildServiceProvider();

        // then
        provider
            .GetRequiredService<IOptions<PermissionManagementProvidersOptions>>()
            .Value.GrantProviders.Should()
            .Equal(typeof(RolePermissionGrantProvider), typeof(UserPermissionGrantProvider));
    }

    [Fact]
    public void should_register_permissions_core_when_a_custom_grant_store_is_registered_first()
    {
        // given
        var customStore = Substitute.For<IPermissionGrantStore>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContextFactory<RegistrationTestDbContext>();
        services.AddSingleton(Substitute.For<Headless.Caching.ICache>());
        services.AddSingleton(Substitute.For<Headless.DistributedLocks.IDistributedLock>());
        services.AddSingleton(Substitute.For<Headless.IGuidGenerator>());
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(customStore);

        // when
        services.AddHeadlessPermissions(setup => setup.UseEntityFramework<RegistrationTestDbContext>());
        using var provider = services.BuildServiceProvider();

        // then
        provider.GetRequiredService<IPermissionGrantStore>().Should().BeSameAs(customStore);
        provider.GetService<IPermissionManager>().Should().NotBeNull();
        provider.GetService<IPermissionDefinitionManager>().Should().NotBeNull();
    }

    [Fact]
    public async Task should_deduplicate_repeated_definition_provider_registrations()
    {
        // given
        var services = new ServiceCollection();
        services.AddPermissionDefinitionProvider<SamplePermissionDefinitionProvider>();
        services.AddPermissionDefinitionProvider<SamplePermissionDefinitionProvider>();
        services.AddHeadlessPermissions(setup => setup.UseEntityFramework<RegistrationTestDbContext>());
        await using var provider = services.BuildServiceProvider();

        // when
        var store = provider.GetRequiredService<IStaticPermissionDefinitionStore>();
        var groups = await store.GetGroupsAsync(AbortToken);

        // then
        groups.Should().ContainSingle(g => string.Equals(g.Name, "Sample", StringComparison.Ordinal));
        provider
            .GetRequiredService<IOptions<PermissionManagementProvidersOptions>>()
            .Value.DefinitionProviders.Should()
            .ContainSingle(t => t == typeof(SamplePermissionDefinitionProvider));
    }

    private sealed class SamplePermissionDefinitionProvider : IPermissionDefinitionProvider
    {
        public void Define(IPermissionDefinitionContext context)
        {
            context.AddGroup("Sample").AddChild("Sample.Read");
        }
    }

    private sealed class RegistrationTestDbContext(DbContextOptions<RegistrationTestDbContext> options)
        : DbContext(options);
}
