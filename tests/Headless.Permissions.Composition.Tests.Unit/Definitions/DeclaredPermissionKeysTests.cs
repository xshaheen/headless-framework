// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Permissions;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using TestAssemblyModule = Headless.Permissions.Composition.Tests.Unit.AppModule;

namespace Tests.Definitions;

/// <summary>
/// The start names every permission key that a module declares and no provider defines, without a read of the database. With
/// the dynamic store on, the warm-up names them once it has loaded the stored definitions.
/// </summary>
public sealed class DeclaredPermissionKeysTests : TestBase
{
    private const string _Advice =
        "  If another project defines it, add the module of that project to this host, or its definition provider when it has no module. If another application defines it, keep its keys in a project that this host does not reference, or store the definitions in the database. Delete a key that nothing uses.";

    private readonly IDynamicPermissionDefinitionStore _store = Substitute.For<IDynamicPermissionDefinitionStore>();

    [Fact]
    public async Task should_start_when_a_loop_a_condition_and_another_project_define_the_keys()
    {
        await using var provider = _Build(services =>
            services.AddSingleton(new Exports(IsOn: true)).AddModule<OrdersModule>().AddModule<BillingModule>()
        );

        await _GetValidator(provider).ValidateAsync(AbortToken);

        _store.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_name_every_undefined_key_in_one_failure_with_the_provider_to_add_it_to()
    {
        // given - the condition is off, and nobody adds the project that defines the refund
        await using var provider = _Build(services =>
            services.AddSingleton(new Exports(IsOn: false)).AddModule<OrdersModule>()
        );
        var validator = _GetValidator(provider);

        // when
        var act = () => validator.ValidateAsync(AbortToken);

        // then
        var message = (await act.Should().ThrowExactlyAsync<InvalidOperationException>()).Which.Message;
        message
            .Split(Environment.NewLine)
            .Should()
            .Equal(
                "No definition provider defines 2 permissions that the code declares:",
                "  - Shop.Keys.Export (\"Orders.Export\"): define it in Tests.Definitions.DeclaredPermissionKeysTests.OrderDefinitions.",
                "  - Shop.Keys.Refund (\"Billing.Refund\"): define it in Tests.Definitions.DeclaredPermissionKeysTests.OrderDefinitions.",
                _Advice
            );
        _store.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_check_the_keys_of_a_generated_module_once_when_it_is_added_twice()
    {
        // given - the keys of this project, and no provider that defines one
        await using var provider = _Build(services =>
        {
            services.AddModule<TestAssemblyModule>().AddModule<TestAssemblyModule>();
            services.RemoveAll<IPermissionDefinitionProvider>();
        });
        var validator = _GetValidator(provider);

        // when
        var act = () => validator.ValidateAsync(AbortToken);

        // then
        var message = (await act.Should().ThrowExactlyAsync<InvalidOperationException>()).Which.Message;
        message
            .Split(Environment.NewLine)
            .Where(line => line.Contains("DeclaredKeys.", StringComparison.Ordinal))
            .Should()
            .Equal(
                "  - Tests.Definitions.DeclaredPermissionKeysTests.Keys.Nested.Read (\"DeclaredKeys.Nested\"): write a class that implements IPermissionDefinitionProvider and define it there.",
                "  - Tests.Definitions.DeclaredPermissionKeysTests.Keys.Write (\"DeclaredKeys.Write\"): write a class that implements IPermissionDefinitionProvider and define it there."
            );
    }

    [Fact]
    public async Task should_start_when_the_host_leaves_out_the_module_whose_keys_nothing_defines()
    {
        // given - this project declares keys that nothing defines, and the host does not add its module
        await using var provider = _Build(static _ => { });

        await _GetValidator(provider).ValidateAsync(AbortToken);
    }

    [Fact]
    public async Task should_start_and_read_nothing_when_a_stored_definition_may_define_the_key()
    {
        await using var provider = _Build(services => services.AddModule<BillingKeysModule>(), dynamicStore: true);

        await _GetValidator(provider).ValidateAsync(AbortToken);

        _store.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("Billing.Refund", false, true)]
    [InlineData("Billing.Refunds", true, true)]
    [InlineData("Billing.Refunds", false, false)]
    public async Task should_warn_after_the_load_when_neither_a_provider_nor_a_stored_definition_has_the_key(
        string stored,
        bool hasProvider,
        bool isDefined
    )
    {
        // given
        using var logs = new RecordingLoggerProvider(typeof(PermissionDefinitionsWarmup).FullName!);
        _store.GetPermissionsAsync(Arg.Any<CancellationToken>()).Returns([new PermissionDefinition(stored)]);
        await using var provider = _Build(
            services =>
            {
                services.AddLogging(logging => logging.AddProvider(logs));
                services.AddModule<BillingKeysModule>();

                if (hasProvider)
                {
                    services.AddModule<BillingModule>();
                }
            },
            dynamicStore: true
        );

        // when
        await provider.GetServices<IWarmup>().OfType<PermissionDefinitionsWarmup>().Single().WarmUpAsync(AbortToken);

        // then
        if (isDefined)
        {
            logs.Entries.Should().BeEmpty();
        }
        else
        {
            var entry = logs.Entries.Should().ContainSingle().Which;
            entry.Level.Should().Be(LogLevel.Warning);
            entry
                .Rendered.Should()
                .StartWith("No definition provider defines a permission that the code declares:")
                .And.Contain("  - Shop.Keys.Refund (\"Billing.Refund\"): ");
        }
    }

    private static IHeadlessStartupValidator _GetValidator(IServiceProvider provider) =>
        provider
            .GetServices<IHeadlessStartupValidator>()
            .Single(static validator => validator is PermissionDefinitionsStartupValidator);

    private ServiceProvider _Build(Action<IServiceCollection> configure, bool dynamicStore = false)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessPermissions(setup =>
        {
            setup.ConfigureOptions(options => options.IsDynamicPermissionStoreEnabled = dynamicStore);
            setup.UseEntityFramework<KeysTestDbContext>();
        });
        services.Replace(ServiceDescriptor.Singleton(_store));
        configure(services);

        return services.BuildServiceProvider();
    }

    private static class Keys
    {
        public static readonly Permission Write = new("DeclaredKeys.Write");
        public static readonly Permission Runtime = Permission.FromRuntimeName("DeclaredKeys.Runtime");

        public static class Nested
        {
            public static readonly Permission Read = new("DeclaredKeys.Nested");
        }
    }

    private sealed record Exports(bool IsOn);

    // Each module makes the calls that the generated module of such a project makes.
    private sealed class OrdersModule : IModule
    {
        static void IModule.Register(IServiceCollection services)
        {
            services.AddPermissionDefinitionProvider<OrderDefinitions>();
            ModuleServices.AddKeys<Permission>(
                services,
                new DeclaredKey("Orders.Read", "Shop.Keys.Read"),
                new DeclaredKey("Orders.Export", "Shop.Keys.Export"),
                new DeclaredKey("Billing.Refund", "Shop.Keys.Refund")
            );
        }
    }

    private sealed class BillingModule : IModule
    {
        static void IModule.Register(IServiceCollection services) =>
            services.AddPermissionDefinitionProvider<BillingDefinitions>();
    }

    private sealed class BillingKeysModule : IModule
    {
        static void IModule.Register(IServiceCollection services) =>
            ModuleServices.AddKeys<Permission>(services, new DeclaredKey("Billing.Refund", "Shop.Keys.Refund"));
    }

#pragma warning disable HA019 // Each test adds the provider it needs, so the module of this project must leave them out.
    private sealed class OrderDefinitions(Exports exports) : IPermissionDefinitionProvider
    {
        public void Define(IPermissionDefinitionContext context)
        {
            var group = context.AddGroup("Orders");

            foreach (var action in new[] { "Read", "Edit" })
            {
                group.AddChild(Permission.FromRuntimeName($"Orders.{action}"));
            }

            if (exports.IsOn)
            {
                group.AddChild(Permission.FromRuntimeName("Orders.Export"));
            }
        }
    }

    private sealed class BillingDefinitions : IPermissionDefinitionProvider
    {
        public void Define(IPermissionDefinitionContext context) =>
            context.AddGroup("Billing").AddChild(Permission.FromRuntimeName("Billing.Refund"));
    }
#pragma warning restore HA019

    private sealed class KeysTestDbContext(DbContextOptions<KeysTestDbContext> options) : DbContext(options);
}
