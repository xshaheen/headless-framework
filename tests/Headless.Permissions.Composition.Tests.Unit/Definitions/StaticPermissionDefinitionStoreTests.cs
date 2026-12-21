// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Permissions;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests.Definitions;

public sealed class StaticPermissionDefinitionStoreTests : TestBase
{
    private readonly IServiceScopeFactory _serviceScopeFactory = Substitute.For<IServiceScopeFactory>();
    private readonly PermissionManagementProvidersOptions _providersOptions = new();

    #region GetAllPermissionsAsync

    [Fact]
    public async Task should_load_permissions_from_all_providers()
    {
        // given
        var provider1 = new TestPermissionProvider("Group1", ["Permission1", "Permission2"]);
        var provider2 = new TestPermissionProvider("Group2", ["Permission3"]);
        _providersOptions.DefinitionProviders.Add<TestPermissionProvider>();
        _providersOptions.DefinitionProviders.Add<TestPermissionProvider2>();
        var sut = _CreateStoreWithProviders(provider1, provider2);

        // when
        var permissions = await sut.GetAllPermissionsAsync(AbortToken);

        // then
        permissions.Should().HaveCount(3);
        permissions.Select(p => p.Name).Should().Contain(["Permission1", "Permission2", "Permission3"]);
    }

    [Fact]
    public async Task should_cache_static_permissions()
    {
        // given
        var provider = new TestPermissionProvider("Group1", ["Permission1"]);
        _providersOptions.DefinitionProviders.Add<TestPermissionProvider>();
        var sut = _CreateStoreWithProviders(provider);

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
        _providersOptions.DefinitionProviders.Add<TestPermissionProvider>();
        var sut = _CreateStoreWithProviders(provider);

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
        _providersOptions.DefinitionProviders.Add<TestPermissionProvider>();
        var sut = _CreateStoreWithProviders(provider);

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
        _providersOptions.DefinitionProviders.Add<TestPermissionProvider>();
        _providersOptions.DefinitionProviders.Add<TestPermissionProvider2>();
        var sut = _CreateStoreWithProviders(provider1, provider2);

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
        _providersOptions.DefinitionProviders.Add<TestPermissionProviderWithChildren>();
        var sut = _CreateStoreWithChildrenProvider(provider);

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
        var sut = _CreateStoreForProvider(new UnknownDependencyPermissionProvider());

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
        var sut = _CreateStoreForProvider(new SelfCyclePermissionProvider());

        // when
        var act = () => sut.GetAllPermissionsAsync(AbortToken);

        // then
        await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage("*A -> A*");
    }

    [Fact]
    public async Task should_throw_when_dependency_graph_contains_indirect_cycle()
    {
        // given — X -> A -> B -> C -> A (cycle omits the non-cycle prefix X)
        var sut = _CreateStoreForProvider(new IndirectCyclePermissionProvider());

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
        var sut = _CreateStoreForProvider(new DiamondDagPermissionProvider());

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
        var sut = _CreateStoreForProvider(new DuplicateNamePermissionProvider());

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

    private static StaticPermissionDefinitionStore _CreateStoreForProvider<TProvider>(TProvider provider)
        where TProvider : class, IPermissionDefinitionProvider
    {
        var serviceProvider = Substitute.For<IServiceProvider>();
        serviceProvider.GetService(typeof(TProvider)).Returns(provider);

        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(serviceProvider);

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);

        var providersOptions = new PermissionManagementProvidersOptions();
        providersOptions.DefinitionProviders.Add<TProvider>();

        return new StaticPermissionDefinitionStore(scopeFactory, Options.Create(providersOptions));
    }

    private StaticPermissionDefinitionStore _CreateStoreWithProviders(params IPermissionDefinitionProvider[] providers)
    {
        var serviceProvider = Substitute.For<IServiceProvider>();
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(serviceProvider);
        _serviceScopeFactory.CreateScope().Returns(scope);

        // Map provider types to instances
        for (var i = 0; i < providers.Length; i++)
        {
            var providerType =
                i == 0 ? typeof(TestPermissionProvider)
                : i == 1 ? typeof(TestPermissionProvider2)
                : typeof(TestPermissionProviderWithChildren);

            serviceProvider.GetService(providerType).Returns(providers[i]);
        }

        var optionsAccessor = Substitute.For<IOptions<PermissionManagementProvidersOptions>>();
        optionsAccessor.Value.Returns(_providersOptions);

        return new StaticPermissionDefinitionStore(_serviceScopeFactory, optionsAccessor);
    }

    private StaticPermissionDefinitionStore _CreateStoreWithChildrenProvider(
        TestPermissionProviderWithChildren provider
    )
    {
        var serviceProvider = Substitute.For<IServiceProvider>();
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(serviceProvider);
        _serviceScopeFactory.CreateScope().Returns(scope);

        serviceProvider.GetService(typeof(TestPermissionProviderWithChildren)).Returns(provider);

        var optionsAccessor = Substitute.For<IOptions<PermissionManagementProvidersOptions>>();
        optionsAccessor.Value.Returns(_providersOptions);

        return new StaticPermissionDefinitionStore(_serviceScopeFactory, optionsAccessor);
    }

    private sealed class TestPermissionProvider(string groupName, string[] permissionNames)
        : IPermissionDefinitionProvider
    {
        public void Define(IPermissionDefinitionContext context)
        {
            var group = context.AddGroup(groupName);
            foreach (var name in permissionNames)
            {
                group.AddChild(name);
            }
        }
    }

    private sealed class TestPermissionProvider2(string groupName, string[] permissionNames)
        : IPermissionDefinitionProvider
    {
        public TestPermissionProvider2()
            : this("Group2", ["Permission3"]) { }

        public void Define(IPermissionDefinitionContext context)
        {
            var group = context.AddGroup(groupName);
            foreach (var name in permissionNames)
            {
                group.AddChild(name);
            }
        }
    }

    private sealed class TestPermissionProviderWithChildren : IPermissionDefinitionProvider
    {
        public void Define(IPermissionDefinitionContext context)
        {
            var group = context.AddGroup("GroupWithChildren");
            var parent = group.AddChild("Parent");
            parent.AddChild("Child1");
            parent.AddChild("Child2");
        }
    }

    private sealed class UnknownDependencyPermissionProvider : IPermissionDefinitionProvider
    {
        public void Define(IPermissionDefinitionContext context)
        {
            var group = context.AddGroup("Orders");
            group.AddChild("Orders.Refund").AddDependency("Payments.Missing");
        }
    }

    private sealed class SelfCyclePermissionProvider : IPermissionDefinitionProvider
    {
        public void Define(IPermissionDefinitionContext context)
        {
            var group = context.AddGroup("Cycle");
            group.AddChild("A").AddDependency("A");
        }
    }

    private sealed class IndirectCyclePermissionProvider : IPermissionDefinitionProvider
    {
        public void Define(IPermissionDefinitionContext context)
        {
            var group = context.AddGroup("Cycle");
            group.AddChild("X").AddDependency("A");
            group.AddChild("A").AddDependency("B");
            group.AddChild("B").AddDependency("C");
            group.AddChild("C").AddDependency("A");
        }
    }

    private sealed class DiamondDagPermissionProvider : IPermissionDefinitionProvider
    {
        public void Define(IPermissionDefinitionContext context)
        {
            var group = context.AddGroup("Dag");
            var a = group.AddChild("A");
            a.AddChild("B").AddDependency("A");
            group.AddChild("C").AddDependency("A");
            group.AddChild("D").AddDependencies("B", "C").WithSecurityCritical();
        }
    }

    private sealed class DuplicateNamePermissionProvider : IPermissionDefinitionProvider
    {
        public void Define(IPermissionDefinitionContext context)
        {
            var group = context.AddGroup("Orders");
            group.AddChild("Orders.View");
            group.AddChild("Orders.View");
        }
    }

    private sealed class StartupValidatorDbContext(DbContextOptions<StartupValidatorDbContext> options)
        : DbContext(options);

    #endregion
}
