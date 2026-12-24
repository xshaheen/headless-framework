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

    private sealed class RegistrationTestDbContext(DbContextOptions<RegistrationTestDbContext> options)
        : DbContext(options);
}
