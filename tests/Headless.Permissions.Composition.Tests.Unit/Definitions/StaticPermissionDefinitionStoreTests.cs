// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Permissions;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Definitions;

public sealed class StaticPermissionDefinitionStoreTests : TestBase
{
    #region GetAllPermissionsAsync

    [Fact]
    public async Task should_load_permissions_from_all_providers()
    {
        // given
        var provider1 = new TestPermissionProvider("Group1", ["Permission1", "Permission2"]);
        var provider2 = new TestPermissionProvider("Group2", ["Permission3"]);
        var sut = _CreateStore(provider1, provider2);

        // when
        var permissions = await sut.GetAllPermissionsAsync(AbortToken);

        // then
        permissions.Should().HaveCount(3);
        permissions.Select(p => p.Name).Should().Contain(["Permission1", "Permission2", "Permission3"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_run_a_provider_once_when_it_is_registered_twice(bool handFirst)
    {
        // given
        IServiceCollection services = new ServiceCollection();
        var hand = ServiceDescriptor.Singleton<IPermissionDefinitionProvider, CountingProvider>();

        if (handFirst)
        {
            services.Add(hand);
        }

        // The generated module makes this call for every provider of its project.
        services.AddPermissionDefinitionProvider<CountingProvider>();
        services.AddPermissionDefinitionProvider<CountingProvider>();

        if (!handFirst)
        {
            services.Add(hand);
        }

        var sut = _CreateStore(services);
        CountingProvider.Runs.Value = [];

        // when
        await sut.GetAllPermissionsAsync(AbortToken);

        // then
        CountingProvider.Runs.Value.Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_run_every_object_that_the_host_made_in_place_of_the_one_of_the_module(bool handFirst)
    {
        // given
        CountingProvider[] made = [new(), new()];
        var services = new ServiceCollection();

        if (!handFirst)
        {
            services.AddPermissionDefinitionProvider<CountingProvider>();
        }

        services.AddSingleton<IPermissionDefinitionProvider>(_ => made[0]);
        services.AddSingleton<IPermissionDefinitionProvider>(made[1]);

        if (handFirst)
        {
            services.AddPermissionDefinitionProvider<CountingProvider>();
        }

        var sut = _CreateStore(services);
        CountingProvider.Runs.Value = [];

        // when
        await sut.GetAllPermissionsAsync(AbortToken);

        // then
        CountingProvider.Runs.Value.Should().Equal(made);
    }

    [Fact]
    public async Task should_run_a_provider_that_the_host_registered_as_scoped()
    {
        // given - the container refuses a scoped object outside a scope
        var services = new ServiceCollection();
        services.AddScoped<CountingProvider>();
        services.AddPermissionDefinitionProvider<CountingProvider>();
        services.AddScoped<IPermissionDefinitionProvider, CountingProvider>();
        var sut = _CreateStore(services);
        CountingProvider.Runs.Value = [];

        // when
        await sut.GetAllPermissionsAsync(AbortToken);

        // then
        CountingProvider.Runs.Value.Should().ContainSingle();
    }

    [Fact]
    public async Task should_run_the_object_of_the_host_when_it_registered_the_provider_itself()
    {
        // given
        var services = new ServiceCollection();
        var hand = new CountingProvider();
        services.AddSingleton(hand);
        services.AddPermissionDefinitionProvider<CountingProvider>();
        var sut = _CreateStore(services);
        CountingProvider.Runs.Value = [];

        // when
        await sut.GetAllPermissionsAsync(AbortToken);

        // then
        CountingProvider.Runs.Value.Should().ContainSingle().Which.Should().BeSameAs(hand);
    }

    [Fact]
    public async Task should_cache_static_permissions()
    {
        // given
        var provider = new TestPermissionProvider("Group1", ["Permission1"]);
        var sut = _CreateStore(provider);

        // when
        var firstCall = await sut.GetAllPermissionsAsync(AbortToken);
        var secondCall = await sut.GetAllPermissionsAsync(AbortToken);

        // then
        firstCall.Should().BeSameAs(secondCall);
    }

    [Fact]
    public async Task should_return_permission_by_name()
    {
        // given
        var provider = new TestPermissionProvider("Group1", ["Permission1", "Permission2"]);
        var sut = _CreateStore(provider);

        // when
        var permission = await sut.GetOrDefaultPermissionAsync("Permission1", AbortToken);

        // then
        permission.Should().NotBeNull();
        permission!.Name.Should().Be("Permission1");
    }

    [Fact]
    public async Task should_return_null_for_unknown_permission()
    {
        // given
        var provider = new TestPermissionProvider("Group1", ["Permission1"]);
        var sut = _CreateStore(provider);

        // when
        var permission = await sut.GetOrDefaultPermissionAsync("Unknown", AbortToken);

        // then
        permission.Should().BeNull();
    }

    #endregion

    #region GetGroupsAsync

    [Fact]
    public async Task should_return_all_groups()
    {
        // given
        var provider1 = new TestPermissionProvider("Group1", ["Permission1"]);
        var provider2 = new TestPermissionProvider("Group2", ["Permission2"]);
        var sut = _CreateStore(provider1, provider2);

        // when
        var groups = await sut.GetGroupsAsync(AbortToken);

        // then
        groups.Should().HaveCount(2);
        groups.Select(g => g.Name).Should().Contain(["Group1", "Group2"]);
    }

    [Fact]
    public async Task should_return_all_permissions_flat()
    {
        // given
        var provider = new TestPermissionProviderWithChildren();
        var sut = _CreateStore(provider);

        // when
        var permissions = await sut.GetAllPermissionsAsync(AbortToken);

        // then
        permissions.Should().HaveCount(3);
        permissions.Select(p => p.Name).Should().Contain(["Parent", "Child1", "Child2"]);
    }

    #endregion

    #region Dependency Graph & Startup Validation

    [Fact]
    public async Task should_throw_when_permission_depends_on_unknown_permission()
    {
        // given
        var sut = _CreateStore(new UnknownDependencyPermissionProvider());

        // when
        var getAll = () => sut.GetAllPermissionsAsync(AbortToken);
        var getGroups = () => sut.GetGroupsAsync(AbortToken);
        var getOne = () => sut.GetOrDefaultPermissionAsync("Orders.Refund", AbortToken);

        // then
        await getAll
            .Should()
            .ThrowExactlyAsync<InvalidOperationException>()
            .WithMessage("*Orders.Refund*Payments.Missing*");
        await getGroups
            .Should()
            .ThrowExactlyAsync<InvalidOperationException>()
            .WithMessage("*Orders.Refund*Payments.Missing*");
        await getOne
            .Should()
            .ThrowExactlyAsync<InvalidOperationException>()
            .WithMessage("*Orders.Refund*Payments.Missing*");
    }

    [Fact]
    public async Task should_throw_when_permission_depends_on_itself()
    {
        // given
        var sut = _CreateStore(new SelfCyclePermissionProvider());

        // when
        var act = () => sut.GetAllPermissionsAsync(AbortToken);

        // then
        await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage("*A -> A*");
    }

    [Fact]
    public async Task should_throw_when_dependency_graph_contains_indirect_cycle()
    {
        // given — X -> A -> B -> C -> A (cycle omits the non-cycle prefix X)
        var sut = _CreateStore(new IndirectCyclePermissionProvider());

        // when
        var act = () => sut.GetAllPermissionsAsync(AbortToken);

        // then
        var exception = (await act.Should().ThrowExactlyAsync<InvalidOperationException>()).Which;
        exception.Message.Should().Contain("A -> B -> C -> A");
        exception.Message.Should().NotContain("X ->");
    }

    [Fact]
    public async Task should_allow_diamond_and_multi_parent_dependency_dag()
    {
        // given — D -> [B, C], B -> [A], C -> [A], plus an independent child with multi-parent deps
        var sut = _CreateStore(new DiamondDagPermissionProvider());

        // when
        var permissions = await sut.GetAllPermissionsAsync(AbortToken);
        var d = await sut.GetOrDefaultPermissionAsync("D", AbortToken);

        // then
        permissions.Should().HaveCount(4);
        d.Should().NotBeNull();
        d!.DependsOn.Should().Equal("B", "C");
        d.IsSecurityCritical.Should().BeTrue();
    }

    [Fact]
    public async Task should_throw_on_duplicate_permission_name_when_get_groups_is_called_first()
    {
        // given
        var sut = _CreateStore(new DuplicateNamePermissionProvider());

        // when
        var act = () => sut.GetGroupsAsync(AbortToken);

        // then
        await act.Should()
            .ThrowExactlyAsync<InvalidOperationException>()
            .WithMessage("*Duplicate permission name: Orders.View*");
    }

    [Fact]
    public async Task should_fail_startup_validator_when_static_dependency_graph_is_invalid()
    {
        // given
        var services = new ServiceCollection();
        services.AddPermissionDefinitionProvider<IndirectCyclePermissionProvider>();
        services.AddHeadlessPermissions(setup => setup.UseEntityFramework<StartupValidatorDbContext>());
        await using var provider = services.BuildServiceProvider();

        var validator = provider
            .GetServices<IHeadlessStartupValidator>()
            .Single(static v => v is PermissionDefinitionsStartupValidator);

        // when
        var act = () => validator.ValidateAsync(AbortToken);

        // then
        await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage("*A -> B -> C -> A*");
    }

    [Fact]
    public async Task should_pass_startup_validator_when_static_dependency_graph_is_valid()
    {
        // given
        var services = new ServiceCollection();
        services.AddPermissionDefinitionProvider<DiamondDagPermissionProvider>();
        services.AddHeadlessPermissions(setup => setup.UseEntityFramework<StartupValidatorDbContext>());
        await using var provider = services.BuildServiceProvider();

        var validator = provider
            .GetServices<IHeadlessStartupValidator>()
            .Single(static v => v is PermissionDefinitionsStartupValidator);

        // when
        var act = () => validator.ValidateAsync(AbortToken);

        // then
        await act.Should().NotThrowAsync();
    }

    #endregion

    #region Helpers

    private static StaticPermissionDefinitionStore _CreateStore(params IPermissionDefinitionProvider[] providers)
    {
        var services = new ServiceCollection();

        foreach (var provider in providers)
        {
            services.AddSingleton(provider);
        }

        return _CreateStore(services);
    }

    private static StaticPermissionDefinitionStore _CreateStore(IServiceCollection services) =>
        new(services.BuildServiceProvider(validateScopes: true).GetRequiredService<IServiceScopeFactory>());

#pragma warning disable HA019 // Each test creates or registers the provider it needs, so the module must leave them out.
    private sealed class TestPermissionProvider(string groupName, string[] permissionNames)
        : IPermissionDefinitionProvider
    {
        public void Define(IPermissionDefinitionContext context)
        {
            var group = context.AddGroup(groupName);
            foreach (var name in permissionNames)
            {
                group.AddChild(Permission.FromRuntimeName(name));
            }
        }
    }

    private sealed class CountingProvider : IPermissionDefinitionProvider
    {
        public static AsyncLocal<List<CountingProvider>?> Runs { get; } = new();

        public void Define(IPermissionDefinitionContext context) => Runs.Value!.Add(this);
    }

    private sealed class TestPermissionProviderWithChildren : IPermissionDefinitionProvider
    {
        public void Define(IPermissionDefinitionContext context)
        {
            var group = context.AddGroup("GroupWithChildren");
            var parent = group.AddChild(Permission.FromRuntimeName("Parent"));
            parent.AddChild(Permission.FromRuntimeName("Child1"));
            parent.AddChild(Permission.FromRuntimeName("Child2"));
        }
    }

    private sealed class UnknownDependencyPermissionProvider : IPermissionDefinitionProvider
    {
        public void Define(IPermissionDefinitionContext context)
        {
            var group = context.AddGroup("Orders");
            group
                .AddChild(Permission.FromRuntimeName("Orders.Refund"))
                .AddDependency(Permission.FromRuntimeName("Payments.Missing"));
        }
    }

    private sealed class SelfCyclePermissionProvider : IPermissionDefinitionProvider
    {
        public void Define(IPermissionDefinitionContext context)
        {
            var group = context.AddGroup("Cycle");
            group.AddChild(Permission.FromRuntimeName("A")).AddDependency(Permission.FromRuntimeName("A"));
        }
    }

    private sealed class IndirectCyclePermissionProvider : IPermissionDefinitionProvider
    {
        public void Define(IPermissionDefinitionContext context)
        {
            var group = context.AddGroup("Cycle");
            group.AddChild(Permission.FromRuntimeName("X")).AddDependency(Permission.FromRuntimeName("A"));
            group.AddChild(Permission.FromRuntimeName("A")).AddDependency(Permission.FromRuntimeName("B"));
            group.AddChild(Permission.FromRuntimeName("B")).AddDependency(Permission.FromRuntimeName("C"));
            group.AddChild(Permission.FromRuntimeName("C")).AddDependency(Permission.FromRuntimeName("A"));
        }
    }

    private sealed class DiamondDagPermissionProvider : IPermissionDefinitionProvider
    {
        public void Define(IPermissionDefinitionContext context)
        {
            var group = context.AddGroup("Dag");
            var a = group.AddChild(Permission.FromRuntimeName("A"));
            a.AddChild(Permission.FromRuntimeName("B")).AddDependency(Permission.FromRuntimeName("A"));
            group.AddChild(Permission.FromRuntimeName("C")).AddDependency(Permission.FromRuntimeName("A"));
            group
                .AddChild(Permission.FromRuntimeName("D"))
                .AddDependencies(Permission.FromRuntimeName("B"), Permission.FromRuntimeName("C"))
                .WithSecurityCritical();
        }
    }

    private sealed class DuplicateNamePermissionProvider : IPermissionDefinitionProvider
    {
        public void Define(IPermissionDefinitionContext context)
        {
            var group = context.AddGroup("Orders");
            group.AddChild(Permission.FromRuntimeName("Orders.View"));
            group.AddChild(Permission.FromRuntimeName("Orders.View"));
        }
    }
#pragma warning restore HA019

    private sealed class StartupValidatorDbContext(DbContextOptions<StartupValidatorDbContext> options)
        : DbContext(options);

    #endregion
}
