using Headless.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests.DependencyInjection;

public sealed class DependencyInjectionExtensionsTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void should_add_service_only_when_condition_is_true_when_add_if(bool condition)
    {
        var services = new ServiceCollection();
        var serviceDescriptor = new ServiceDescriptor(typeof(string), "Test Service");

        services.AddIf(condition, s =>
        {
            s.Add(serviceDescriptor);

            return s;
        });

        services.Contains(serviceDescriptor).Should().Be(condition);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void should_invoke_matching_branch_and_register_its_service_when_add_if_else(bool condition)
    {
        var services = new ServiceCollection();
        var ifDescriptor = new ServiceDescriptor(typeof(string), "if service");
        var elseDescriptor = new ServiceDescriptor(typeof(string), "else service");
        var ifActionCalled = false;
        var elseActionCalled = false;

        services.AddIfElse(
            condition,
            sc =>
            {
                ifActionCalled = true;
                sc.Add(ifDescriptor);

                return sc;
            },
            sc =>
            {
                elseActionCalled = true;
                sc.Add(elseDescriptor);

                return sc;
            }
        );

        ifActionCalled.Should().Be(condition);
        elseActionCalled.Should().Be(!condition);
        services.Contains(ifDescriptor).Should().Be(condition);
        services.Contains(elseDescriptor).Should().Be(!condition);
    }

    [Fact]
    public void should_wrap_registered_service_preserve_lifetime_and_resolve_extra_dependencies_when_decorate()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new DecoratorOptions("decorated"));
        services.AddSingleton<IMyService, MyService>();

        services.DecorateWith<IMyService, DecoratedService>();
        using var provider = services.BuildServiceProvider();
        var service = provider.GetRequiredService<IMyService>();

        service.Should().BeOfType<DecoratedService>().Which.Inner.Should().BeOfType<MyService>();
        service.Greet().Should().Be("decorated:original");
        service.Should().BeSameAs(provider.GetRequiredService<IMyService>());
    }

    [Fact]
    public void should_wrap_all_unkeyed_registrations_and_preserve_order_when_decorate()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new DecoratorOptions("decorated"));
        services.AddSingleton<IMyService, MyService>();
        services.AddSingleton<IMyService, ReplacementService>();

        services.DecorateWith<IMyService, DecoratedService>();
        using var provider = services.BuildServiceProvider();
        var resolved = provider.GetServices<IMyService>().ToList();

        resolved
            .Select(static service => service.Greet())
            .Should()
            .Equal("decorated:original", "decorated:replacement");
    }

    [Fact]
    public void should_support_factory_decorators_when_decorate()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IMyService, MyService>();

        services.DecorateWith<IMyService>(static (inner, _) => new FactoryDecoratedService(inner));
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IMyService>().Greet().Should().Be("factory:original");
    }

    [Fact]
    public void should_throw_when_decorate_service_is_missing()
    {
        var services = new ServiceCollection();

        var act = () => services.DecorateWith<IMyService, DecoratedService>();

        act.Should().Throw<InvalidOperationException>().WithMessage("Service 'IMyService' is not registered.");
    }

    [Fact]
    public void should_return_false_when_try_decorate_service_is_missing()
    {
        var services = new ServiceCollection();

        services.TryDecorateWith<IMyService, DecoratedService>().Should().BeFalse();
    }

    [Fact]
    public void should_decorate_only_the_matching_key_when_try_decorate_keyed()
    {
        var services = new ServiceCollection();
        services.AddKeyedSingleton<IMyService, MyService>("a");
        services.AddKeyedSingleton<IMyService>("b", static (_, _) => new MyService());
        services.AddSingleton<IMyService, MyService>();

        var result = services.TryDecorateKeyedWith<IMyService>("a", static (inner, _) =>
            new FactoryDecoratedService(inner)
        );
        using var provider = services.BuildServiceProvider();

        result.Should().BeTrue();
        provider.GetRequiredKeyedService<IMyService>("a").Greet().Should().Be("factory:original");
        provider.GetRequiredKeyedService<IMyService>("b").Greet().Should().Be("original");
        provider.GetRequiredService<IMyService>().Greet().Should().Be("original");
        provider
            .GetRequiredKeyedService<IMyService>("a")
            .Should()
            .BeSameAs(provider.GetRequiredKeyedService<IMyService>("a"));
    }

    [Fact]
    public void should_decorate_keyed_factory_and_instance_registrations_when_try_decorate_keyed()
    {
        var services = new ServiceCollection();
        services.AddKeyedSingleton<IMyService>("factory", static (_, _) => new MyService());
        services.AddKeyedSingleton<IMyService>("instance", new MyService());

        services.TryDecorateKeyedWith<IMyService>("factory", static (inner, _) => new FactoryDecoratedService(inner));
        services.TryDecorateKeyedWith<IMyService>("instance", static (inner, _) => new FactoryDecoratedService(inner));
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredKeyedService<IMyService>("factory").Greet().Should().Be("factory:original");
        provider.GetRequiredKeyedService<IMyService>("instance").Greet().Should().Be("factory:original");
    }

    [Fact]
    public void should_return_false_when_try_decorate_keyed_finds_no_registration_for_the_key()
    {
        var services = new ServiceCollection();
        services.AddKeyedSingleton<IMyService, MyService>("a");

        var result = services.TryDecorateKeyedWith<IMyService>("b", static (inner, _) =>
            new FactoryDecoratedService(inner)
        );

        result.Should().BeFalse();
    }

    [Theory]
    [InlineData(ServiceLifetime.Scoped, ServiceLifetime.Scoped)]
    [InlineData(ServiceLifetime.Scoped, null)]
    [InlineData(ServiceLifetime.Transient, ServiceLifetime.Transient)]
    [InlineData(ServiceLifetime.Transient, ServiceLifetime.Scoped)]
    [InlineData(ServiceLifetime.Transient, null)]
    [InlineData(ServiceLifetime.Singleton, ServiceLifetime.Singleton)]
    [InlineData(ServiceLifetime.Singleton, null)]
    public void should_add_or_replace_factory_registration(
        ServiceLifetime targetLifetime,
        ServiceLifetime? existingLifetime
    )
    {
        IServiceCollection services = new ServiceCollection();

        if (existingLifetime.HasValue)
        {
            var originalServiceMock = Substitute.For<IMyService>();
            originalServiceMock.Greet().Returns("original");
            services.Add(
                ServiceDescriptor.Describe(typeof(IMyService), _ => originalServiceMock, existingLifetime.Value)
            );
        }

        var newServiceMock = Substitute.For<IMyService>();
        newServiceMock.Greet().Returns("replace");

        var replaced = targetLifetime switch
        {
            ServiceLifetime.Scoped => services.AddOrReplaceScoped<IMyService>(_ => newServiceMock),
            ServiceLifetime.Transient => services.AddOrReplaceTransient<IMyService>(_ => newServiceMock),
            ServiceLifetime.Singleton => services.AddOrReplaceSingleton<IMyService>(_ => newServiceMock),
            _ => throw new ArgumentOutOfRangeException(nameof(targetLifetime), targetLifetime, null),
        };

        replaced.Should().Be(existingLifetime.HasValue);

        using var provider = services.BuildServiceProvider();
        var resolvedService = provider.GetService<IMyService>();

        resolvedService.Should().NotBeNull();
        resolvedService.Should().Be(newServiceMock);
        resolvedService.Greet().Should().Be("replace");
    }

    [Theory]
    [InlineData(ServiceLifetime.Scoped)]
    [InlineData(ServiceLifetime.Transient)]
    [InlineData(ServiceLifetime.Singleton)]
    public void should_replace_implementation_type_registration(ServiceLifetime lifetime)
    {
        IServiceCollection services = new ServiceCollection();
        services.Add(ServiceDescriptor.Describe(typeof(IMyService), typeof(MyService), lifetime));

        _ = lifetime switch
        {
            ServiceLifetime.Scoped => services.AddOrReplaceScoped<IMyService, ReplacementService>(),
            ServiceLifetime.Transient => services.AddOrReplaceTransient<IMyService, ReplacementService>(),
            ServiceLifetime.Singleton => services.AddOrReplaceSingleton<IMyService, ReplacementService>(),
            _ => throw new ArgumentOutOfRangeException(nameof(lifetime), lifetime, null),
        };

        using var provider = services.BuildServiceProvider();
        var resolved = provider.GetService<IMyService>();

        resolved.Should().NotBeNull();
        resolved.Greet().Should().Be("replacement");
    }

    [Theory]
    [InlineData("fallback-type", true, typeof(ReplacementService))]
    [InlineData("fallback-instance", true, typeof(ReplacementService))]
    [InlineData("custom-only", false, typeof(MyService))]
    [InlineData("custom-and-fallback", true, typeof(MyService))]
    [InlineData("missing", false, typeof(ReplacementService))]
    // A fallback registered via a factory delegate is indistinguishable from a consumer override, so it is preserved.
    [InlineData("fallback-factory", false, typeof(FallbackService))]
    public void should_handle_fallback_singleton_registration(
        string setup,
        bool expectedReplaced,
        Type expectedResolvedType
    )
    {
        var services = new ServiceCollection();

        switch (setup)
        {
            case "fallback-type":
                services.AddSingleton<IMyService, FallbackService>();
                break;
            case "fallback-instance":
                services.AddSingleton<IMyService>(new FallbackService());
                break;
            case "custom-only":
                services.AddSingleton<IMyService, MyService>();
                break;
            case "custom-and-fallback":
                services.AddSingleton<IMyService, MyService>();
                services.AddSingleton<IMyService, FallbackService>();
                break;
            case "missing":
                break;
            case "fallback-factory":
                services.AddSingleton<IMyService>(static _ => new FallbackService());
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(setup), setup, null);
        }

        var result = services.AddOrReplaceFallbackSingleton<IMyService, FallbackService, ReplacementService>();
        using var provider = services.BuildServiceProvider();

        result.Should().Be(expectedReplaced);
        provider.GetRequiredService<IMyService>().Should().BeOfType(expectedResolvedType);
        provider.GetServices<IMyService>().Should().ContainSingle();
    }

    [Fact]
    public void should_replace_service_with_new_factory_when_replace()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IMyService, MyService>();

        services.Replace<IMyService>(static _ => new ReplacementService());
        using var provider = services.BuildServiceProvider();
        var replacementService = provider.GetService<IMyService>();

        var descriptor = services.Single(static d => d.ServiceType == typeof(IMyService));
        descriptor.ImplementationFactory.Should().NotBeNull();
        replacementService.Should().NotBeNull();
        replacementService.Greet().Should().Be("replacement");
    }

    [Fact]
    public void should_replace_all_unkeyed_registrations_and_preserve_winning_lifetime_when_replace()
    {
        var services = new ServiceCollection();
        services.AddTransient<IMyService, MyService>();
        services.AddSingleton<IMyService, FallbackService>();
        services.AddKeyedSingleton<IMyService, MyService>("keep");

        services.Replace<IMyService>(static _ => new ReplacementService());
        using var provider = services.BuildServiceProvider();

        var unkeyed = services.Where(static d => !d.IsKeyedService && d.ServiceType == typeof(IMyService)).ToList();
        unkeyed.Should().ContainSingle().Which.Lifetime.Should().Be(ServiceLifetime.Singleton);
        provider.GetRequiredService<IMyService>().Greet().Should().Be("replacement");
        provider.GetServices<IMyService>().Select(static s => s.Greet()).Should().Equal("replacement");
        provider.GetRequiredKeyedService<IMyService>("keep").Greet().Should().Be("original");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void should_report_whether_service_is_added(bool register)
    {
        var services = new ServiceCollection();

        if (register)
        {
            services.AddSingleton<IMyService, MyService>();
        }

        services.IsAdded<IMyService>().Should().Be(register);
    }

    [Fact]
    public void should_return_false_for_is_added_when_only_keyed_registration_exists()
    {
        var services = new ServiceCollection();
        services.AddKeyedSingleton<IMyService, MyService>("primary");

        services.IsAdded<IMyService>().Should().BeFalse();
#pragma warning disable CA2263 // False positive: explicitly testing the non-generic Type overload of IsAdded.
        services.IsAdded(typeof(IMyService)).Should().BeFalse();
#pragma warning restore CA2263
    }

    [Fact]
    public void should_remove_all_unkeyed_registrations_when_remove_hosted_service()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IHostedService, MyInitializerService>();
        services.AddSingleton<IHostedService, MyInitializerService>();
        services.AddSingleton<IHostedService, AnotherInitializerService>();

        services.RemoveHostedService<MyInitializerService>();

        services
            .Where(static d => d.ServiceType == typeof(IHostedService))
            .Select(static d => d.ImplementationType)
            .Should()
            .Equal(typeof(AnotherInitializerService));
    }

    [Theory]
    [InlineData(ServiceLifetime.Scoped)]
    [InlineData(ServiceLifetime.Transient)]
    public void should_register_service_with_key(ServiceLifetime lifetime)
    {
        var services = new ServiceCollection();
        const string serviceKey = "myServiceKey";

        _ = lifetime switch
        {
            ServiceLifetime.Scoped => services.AddKeyedScoped<IMyService>(serviceKey, static _ => new MyService()),
            ServiceLifetime.Transient => services.AddKeyedTransient<IMyService>(
                serviceKey,
                static _ => new MyService()
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(lifetime), lifetime, null),
        };

        using var provider = services.BuildServiceProvider();
        var myService = provider.GetKeyedService<IMyService>(serviceKey);

        myService.Should().NotBeNull();
        myService.Greet().Should().Be("original");
    }

    #region AddInitializerHostedService

    [Fact]
    public void should_register_singleton_and_forward_initializer_and_hosted_service_when_add_initializer_hosted_service()
    {
        var services = new ServiceCollection();

        services.AddInitializerHostedService<MyInitializerService>();
        using var provider = services.BuildServiceProvider();

        var singleton = provider.GetRequiredService<MyInitializerService>();
        var initializer = provider.GetServices<IInitializer>().OfType<MyInitializerService>().Single();
        var hostedService = provider.GetServices<IHostedService>().OfType<MyInitializerService>().Single();

        singleton.Should().BeOfType<MyInitializerService>();
        initializer.Should().BeSameAs(singleton);
        hostedService.Should().BeSameAs(singleton);
    }

    [Fact]
    public void should_be_idempotent_when_add_initializer_hosted_service_called_twice()
    {
        var services = new ServiceCollection();

        services.AddInitializerHostedService<MyInitializerService>();
        services.AddInitializerHostedService<MyInitializerService>();
        using var provider = services.BuildServiceProvider();

        provider.GetServices<IInitializer>().OfType<MyInitializerService>().Should().ContainSingle();
        provider.GetServices<IHostedService>().OfType<MyInitializerService>().Should().ContainSingle();
    }

    [Fact]
    public void should_register_multiple_distinct_types_independently_when_add_initializer_hosted_service()
    {
        var services = new ServiceCollection();

        services.AddInitializerHostedService<MyInitializerService>();
        services.AddInitializerHostedService<AnotherInitializerService>();
        using var provider = services.BuildServiceProvider();

        var initializers = provider.GetServices<IInitializer>().ToList();
        initializers.Should().ContainSingle(static i => i is MyInitializerService);
        initializers.Should().ContainSingle(static i => i is AnotherInitializerService);

        var hostedServices = provider.GetServices<IHostedService>().ToList();
        hostedServices.Should().ContainSingle(static h => h is MyInitializerService);
        hostedServices.Should().ContainSingle(static h => h is AnotherInitializerService);
    }

    #endregion
}

public interface IMyService
{
    string Greet();
}

public sealed class MyService : IMyService
{
    public string Greet()
    {
        return "original";
    }
}

public sealed class ReplacementService : IMyService
{
    public string Greet()
    {
        return "replacement";
    }
}

public sealed class DecoratedService(IMyService inner, DecoratorOptions options) : IMyService
{
    public IMyService Inner { get; } = inner;

    public string Greet()
    {
        return $"{options.Prefix}:{Inner.Greet()}";
    }
}

public sealed class FactoryDecoratedService(IMyService inner) : IMyService
{
    public string Greet()
    {
        return $"factory:{inner.Greet()}";
    }
}

public sealed record DecoratorOptions(string Prefix);

public sealed class FallbackService : IMyService
{
    public string Greet()
    {
        return "fallback";
    }
}

// Helpers for AddInitializerHostedService<T> tests
public abstract class FakeInitializerService : IHostedService, IInitializer
{
    public bool IsInitialized => true;

    public Task WaitForInitializationAsync(CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }
}

public sealed class MyInitializerService : FakeInitializerService;

public sealed class AnotherInitializerService : FakeInitializerService;
