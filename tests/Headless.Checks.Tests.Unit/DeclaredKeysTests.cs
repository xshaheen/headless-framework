// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class DeclaredKeysTests
{
    [Fact]
    public void should_only_record_the_keys_so_that_a_host_without_the_family_checks_nothing()
    {
        IServiceCollection services = new ServiceCollection();

        ModuleServices.AddKeys<Key>(services, new DeclaredKey("a", "Shop.Keys.A"));

        services.Should().ContainSingle().Which.ServiceType.Should().Be<DeclaredKeys<Key>>();
    }

    [Fact]
    public void should_read_no_definition_when_no_module_declares_a_key()
    {
        var problem = _Describe([], definedNames: _Unread());

        problem.Should().BeNull();
    }

    [Fact]
    public void should_find_nothing_when_every_key_of_every_module_is_defined()
    {
        var problem = _Describe([new DeclaredKey("a", "Shop.A"), new DeclaredKey("b", "Shop.B")], ["b", "a", "c"]);

        problem.Should().BeNull();
    }

    [Fact]
    public void should_compare_names_by_case()
    {
        _Describe([new DeclaredKey("orders.edit", "Shop.Edit")], ["Orders.Edit"]).Should().NotBeNull();
    }

    [Fact]
    public void should_suggest_the_provider_that_shares_the_most_of_the_path_of_the_key()
    {
        var problem = _Describe(
            [new DeclaredKey("a", "Tests.DeclaredKeysTests.Orders.Keys.A")],
            [],
            typeof(Orders.Definitions),
            typeof(Billing.Definitions)
        );

        problem
            .Should()
            .Contain(
                "  - Tests.DeclaredKeysTests.Orders.Keys.A (\"a\"): define it in Tests.DeclaredKeysTests.Orders.Definitions."
            )
            .And.NotContain("Billing");
    }

    [Fact]
    public void should_suggest_each_provider_that_is_as_near_as_another_and_three_at_most()
    {
        var problem = _Describe(
            [new DeclaredKey("a", "Shop.Keys.A")],
            [],
            typeof(Users.Definitions),
            typeof(Orders.Definitions),
            typeof(Orders.Definitions),
            typeof(Billing.Definitions),
            typeof(Shipping.Definitions)
        );

        problem
            .Should()
            .Contain(
                "define it in Tests.DeclaredKeysTests.Billing.Definitions or Tests.DeclaredKeysTests.Orders.Definitions or Tests.DeclaredKeysTests.Shipping.Definitions."
            )
            .And.NotContain("Users");
    }

    private static string? _Describe(DeclaredKey[] keys, IEnumerable<string> definedNames, params Type[] providers)
    {
        IServiceCollection services = new ServiceCollection();

        foreach (var key in keys)
        {
            ModuleServices.AddKeys<Key>(services, key);
        }

        foreach (var type in providers)
        {
            services.AddScoped(typeof(IDefinitions), type);
        }

        using var provider = services.BuildServiceProvider(validateScopes: true);

        return provider
            .GetServices<DeclaredKeys<Key>>()
            .DescribeUndefined<Key, IDefinitions>(
                definedNames,
                "key",
                provider.GetRequiredService<IServiceScopeFactory>()
            );
    }

    private static IEnumerable<string> _Unread()
    {
        yield return "read";

        throw new InvalidOperationException("The names were read.");
    }

    private sealed class Key;

    private interface IDefinitions;

    private static class Orders
    {
        public sealed class Definitions : IDefinitions;
    }

    private static class Billing
    {
        public sealed class Definitions : IDefinitions;
    }

    private static class Shipping
    {
        public sealed class Definitions : IDefinitions;
    }

    private static class Users
    {
        public sealed class Definitions : IDefinitions;
    }
}
