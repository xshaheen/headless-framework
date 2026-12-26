// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Permissions;
using Microsoft.Extensions.DependencyInjection;
using Tests.TestSetup;

namespace Tests;

public sealed class DynamicPermissionDefinitionStoreTests(PermissionsTestFixture fixture) : PermissionsTestBase(fixture)
{
    private static readonly PermissionGroupDefinition _GroupDefinition = TestData.CreateGroupDefinition();

    [Fact]
    public async Task should_save_defined_permissions()
    {
        // given
        await Fixture.ResetAsync();
        var builder = CreateHostBuilder();
        builder.Services.AddPermissionDefinitionProvider<PermissionsDefinitionProvider>();

        builder.Services.Configure<PermissionManagementOptions>(options =>
        {
            options.IsDynamicPermissionStoreEnabled = true;
            options.DynamicDefinitionsMemoryCacheExpiration = TimeSpan.Zero;
        });

        using var host = builder.Build();

        await using var scope = host.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IDynamicPermissionDefinitionStore>();
        var groupsBefore = await store.GetGroupsAsync(AbortToken);
        var definitionsBefore = await store.GetPermissionsAsync(AbortToken);

        // when
        await store.SaveAsync(AbortToken);
        var definitionsAfter = await store.GetPermissionsAsync(AbortToken);
        var groupsAfter = await store.GetGroupsAsync(AbortToken);

        // then
        definitionsBefore.Should().BeEmpty();
        groupsBefore.Should().BeEmpty();
        definitionsAfter.Should().HaveCount(3);
        groupsAfter.Should().ContainSingle();
        groupsAfter[0].Should().BeEquivalentTo(_GroupDefinition);
    }

    [Fact]
    public async Task should_round_trip_advisory_metadata_and_parent_hierarchy()
    {
        // given
        await Fixture.ResetAsync();
        var builder = CreateHostBuilder();
        builder.Services.AddPermissionDefinitionProvider<AdvisoryMetadataPermissionProvider>();
        builder.Services.Configure<PermissionManagementOptions>(options =>
        {
            options.IsDynamicPermissionStoreEnabled = true;
            options.DynamicDefinitionsMemoryCacheExpiration = TimeSpan.Zero;
        });

        using var host = builder.Build();
        await using var scope = host.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IDynamicPermissionDefinitionStore>();

        // when
        await store.SaveAsync(AbortToken);
        var refund = await store.GetOrDefaultAsync("Orders.Refund", AbortToken);
        var manage = await store.GetOrDefaultAsync("Orders.Manage", AbortToken);

        // then
        manage.Should().NotBeNull();
        manage!.IsSecurityCritical.Should().BeFalse();
        manage.DependsOn.Should().BeEmpty();

        refund.Should().NotBeNull();
        refund!.Parent.Should().BeSameAs(manage);
        refund.IsSecurityCritical.Should().BeTrue();
        refund.DependsOn.Should().Equal("Orders.Manage", "Payments.View");
    }

    [UsedImplicitly]
    private sealed class PermissionsDefinitionProvider : IPermissionDefinitionProvider
    {
        public void Define(IPermissionDefinitionContext context)
        {
            context.AddGroup(_GroupDefinition);
        }
    }

    [UsedImplicitly]
    private sealed class AdvisoryMetadataPermissionProvider : IPermissionDefinitionProvider
    {
        public void Define(IPermissionDefinitionContext context)
        {
            var orders = context.AddGroup("Orders", "Orders");
            var manage = orders.AddChild(Permission.FromRuntimeName("Orders.Manage"), "Manage Orders");
            orders.AddChild(Permission.FromRuntimeName("Payments.View"), "View Payments");
            manage
                .AddChild(Permission.FromRuntimeName("Orders.Refund"), "Refund Orders")
                .AddDependencies(
                    Permission.FromRuntimeName("Orders.Manage"),
                    Permission.FromRuntimeName("Payments.View")
                )
                .WithSecurityCritical();
        }
    }
}
