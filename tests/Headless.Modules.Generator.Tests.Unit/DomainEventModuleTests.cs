// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Runtime.Loader;
using Headless.Domain;
using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Runs the generated modules of two projects that handle the same events, because the order between projects needs two
/// assemblies.
/// </summary>
public sealed class DomainEventModuleTests : TestBase
{
    private static readonly MethodInfo _AddModule = typeof(SetupModules).GetMethod(
        nameof(SetupModules.AddModule),
        BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly
    )!;

    [Fact]
    public async Task should_break_a_tie_across_projects_by_the_order_the_modules_were_added()
    {
        // given
        using var projects = new Projects();
        var orders = projects.Compile("Orders");
        var billing = projects.Compile("Billing");

        // when
        var ordersFirst = await _DispatchAsync(services => _Add(services, orders, billing));
        var billingFirst = await _DispatchAsync(services => _Add(services, billing, orders));

        // then - the attribute wins over the module, and the module wins over the name
        ordersFirst
            .Should()
            .Equal(
                "Orders.First",
                "Billing.First",
                "Orders.A",
                "Orders.Every",
                "Orders.Z",
                "Billing.A",
                "Billing.Every",
                "Billing.Z"
            );
        billingFirst
            .Should()
            .Equal(
                "Billing.First",
                "Orders.First",
                "Billing.A",
                "Billing.Every",
                "Billing.Z",
                "Orders.A",
                "Orders.Every",
                "Orders.Z"
            );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_keep_the_order_when_a_handler_is_registered_by_hand_too(bool handFirst)
    {
        // given
        using var projects = new Projects();
        var orders = projects.Compile("Orders");
        var billing = projects.Compile("Billing");
        var hand = ServiceDescriptor.Scoped(
            typeof(IDomainEventHandler<DomainEventLog>),
            billing.GetType("Billing.Z", throwOnError: true)!
        );

        // when
        var log = await _DispatchAsync(services =>
        {
            if (handFirst)
            {
                services.Add(hand);
            }

            _Add(services, orders, billing);

            if (!handFirst)
            {
                services.Add(hand);
            }
        });

        // then
        log.Should()
            .Equal(
                "Orders.First",
                "Billing.First",
                "Orders.A",
                "Orders.Every",
                "Orders.Z",
                "Billing.A",
                "Billing.Every",
                "Billing.Z"
            );
    }

    [Fact]
    public async Task should_run_each_handler_once_inside_a_decorator_registered_by_hand_after_the_module()
    {
        // given
        using var projects = new Projects();
        var orders = projects.Compile("Orders");

        // when
        var log = await _DispatchAsync(services =>
        {
            _Add(services, orders);
            services
                .TryDecorateWith<IDomainEventHandler<DomainEventLog>>((inner, _) => new Logged(inner))
                .Should()
                .BeTrue();
        });

        // then - a handler of every event is not registered for this one, and the attribute of First no longer counts
        log.Should().Equal("Orders.Every", "Logged", "Orders.A", "Logged", "Orders.First", "Logged", "Orders.Z");
    }

    private sealed class Logged(IDomainEventHandler<DomainEventLog> inner) : IDomainEventHandler<DomainEventLog>
    {
        public ValueTask HandleAsync(
            EventContext<DomainEventLog> context,
            CancellationToken cancellationToken = default
        )
        {
            context.Payload.Entries.Add("Logged");

            return inner.HandleAsync(context, cancellationToken);
        }
    }

    private static void _Add(IServiceCollection services, params Assembly[] projects)
    {
        foreach (var project in projects)
        {
            var module = project.GetType(project.GetName().Name + ".AppModule", throwOnError: true)!;
            _AddModule.MakeGenericMethod(module).Invoke(null, [services]);
        }
    }

    private static async Task<IReadOnlyList<string>> _DispatchAsync(Action<IServiceCollection> configure)
    {
        var services = new ServiceCollection();
        configure(services);
        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }
        );
        await using var scope = provider.CreateAsyncScope();
        var log = new DomainEventLog();

        await scope
            .ServiceProvider.GetRequiredService<IDomainEventDispatcher>()
            .DispatchAsync(EventContext.Capture<object>(log), AbortToken);

        return log.Entries;
    }

    /// <summary>Compiles projects with the generator and loads them.</summary>
    private sealed class Projects : IDisposable
    {
        private readonly AssemblyLoadContext _context = new(nameof(DomainEventModuleTests), isCollectible: true);

        public Assembly Compile(string name)
        {
            var source = $$"""
                using System.Threading;
                using System.Threading.Tasks;
                using Headless.Domain;
                using Tests;

                namespace {{name}};

                public abstract class Logs<T> : IDomainEventHandler<T> where T : class
                {
                    public ValueTask HandleAsync(EventContext<T> context, CancellationToken cancellationToken)
                    {
                        ((DomainEventLog)(object)context.Payload).Entries.Add("{{name}}." + GetType().Name.Split('`')[0]);
                        return default;
                    }
                }

                public sealed class Z : Logs<DomainEventLog>;
                public sealed class A : Logs<DomainEventLog>;
                public sealed class Every<T> : Logs<T> where T : class;
                [DomainEventHandlerOrder(-1)] public sealed class First : Logs<DomainEventLog>;
                """;
            GeneratorTestHelper.Run(
                GeneratorTestHelper.CreateCompilation(name, [(name + ".cs", source)]),
                out var compilation
            );
            using var stream = new MemoryStream();
            var emitted = compilation.Emit(stream);
            emitted.Success.Should().BeTrue(string.Join('\n', emitted.Diagnostics));
            stream.Position = 0;

            return _context.LoadFromStream(stream);
        }

        public void Dispose() => _context.Unload();
    }
}

/// <summary>The event the compiled projects handle, which records who handled it.</summary>
public sealed class DomainEventLog
{
    public List<string> Entries { get; } = [];
}
