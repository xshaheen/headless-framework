// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Mediator;
using Headless.Mediator.Behaviors;
using Headless.Mediator.Internal;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;

namespace Tests;

public sealed class MediatorSetupTests : TestBase
{
    [Fact]
    public void should_register_mediator_logging_behaviors_idempotently()
    {
        // given
        var services = new ServiceCollection();

        // when
        services.AddMediatorLoggingBehaviors();
        services.AddMediatorLoggingBehaviors();

        // then the outermost is the first one registered
        var behaviors = services.Where(descriptor => descriptor.ServiceType == typeof(IRequestBehavior)).ToList();
        behaviors
            .Select(descriptor => descriptor.ImplementationType)
            .Should()
            .Equal(
                typeof(RequestLoggingBehavior),
                typeof(ResponseLoggingBehavior),
                typeof(CriticalRequestLoggingBehavior)
            );
        behaviors.Should().OnlyContain(descriptor => descriptor.Lifetime == ServiceLifetime.Singleton);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("Production", false)]
    [InlineData("Staging", false)]
    [InlineData("Development", true)]
    public void should_log_payloads_only_in_the_development_environment(string? environment, bool expected)
    {
        // given: no environment registered counts as Production
        var services = new ServiceCollection();

        if (environment is not null)
        {
            services.AddSingleton<IHostEnvironment>(new HostingEnvironment { EnvironmentName = environment });
        }

        // when: several registrations share one setting
        services.AddMediatorLoggingBehaviors();
        services.AddRequestHandler<Rename, Result, RenameHandler>();

        // then
        services.Where(d => d.ServiceType == typeof(MediatorPayloadLogging)).Should().ContainSingle();
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<MediatorPayloadLogging>().Enabled.Should().Be(expected);
    }

    [Fact]
    public void should_throw_argument_null_exception_when_services_is_null()
    {
        // given
        IServiceCollection? services = null;

        // when
        var handlerAction = () => services!.AddRequestHandler<Rename, Result, RenameHandler>();
        var responseHandlerAction = () => services!.AddRequestHandler<Find, Result<string>, FindHandler>();
        var loggingAction = () => services!.AddMediatorLoggingBehaviors();

        // then
        handlerAction.Should().ThrowExactly<ArgumentNullException>().WithParameterName(nameof(services));
        responseHandlerAction.Should().ThrowExactly<ArgumentNullException>().WithParameterName(nameof(services));
        loggingAction.Should().ThrowExactly<ArgumentNullException>().WithParameterName(nameof(services));
    }

    [Fact]
    public void should_resolve_mediator_logging_behaviors_when_the_host_registers_no_current_user()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();

        // when
        services.AddMediatorLoggingBehaviors();

        // then
        using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        provider.GetServices<IRequestBehavior>().Should().HaveCount(3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_name_the_request_when_the_host_has_no_handler_at_all(bool onlySlowRequests)
    {
        // given a host that forgot the module of its handlers
        var services = new ServiceCollection();
        services.AddLogging();
        _ = onlySlowRequests
            ? services.AddMediatorSlowRequestsLoggingBehaviors()
            : services.AddMediatorRequestResponseLoggingBehaviors();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();

        // when
        var send = async () => await sender.Send(new Rename(), AbortToken);

        // then
        await send.Should()
            .ThrowExactlyAsync<InvalidOperationException>()
            .WithMessage($"*'{typeof(Rename)}'*AddModule<TModule>()*");
    }

    [Fact]
    public void should_register_a_handler_and_the_sender_as_scoped_once()
    {
        // given
        var services = new ServiceCollection();

        // when a module is added twice
        services.AddRequestHandler<Rename, Result, RenameHandler>();
        services.AddRequestHandler<Rename, Result, RenameHandler>();
        services.AddRequestHandler<Find, Result<string>, FindHandler>();

        // then
        services
            .Where(d => d.ServiceType == typeof(IRequestHandler<Rename, Result>))
            .Should()
            .ContainSingle()
            .Which.Lifetime.Should()
            .Be(ServiceLifetime.Scoped);
        services
            .Where(d => d.ServiceType == typeof(ISender))
            .Should()
            .ContainSingle()
            .Which.Lifetime.Should()
            .Be(ServiceLifetime.Scoped);
        services.Where(d => d.ServiceType == typeof(RequestRoute)).Should().HaveCount(2);
    }

    [Fact]
    public void should_refuse_a_second_handler_of_one_request_and_name_both()
    {
        // given the handler of one module
        var services = new ServiceCollection();
        services.AddRequestHandler<Rename, Result, RenameHandler>();
        services.AddRequestHandler<Find, Result<string>, FindHandler>();

        // when another module has one too
        var second = () => services.AddRequestHandler<Rename, Result, OtherRenameHandler>();
        var secondWithResponse = () => services.AddRequestHandler<Find, Result<string>, OtherFindHandler>();

        // then
        second
            .Should()
            .ThrowExactly<InvalidOperationException>()
            .WithMessage($"*'{typeof(Rename)}'*'{typeof(RenameHandler)}'*'{typeof(OtherRenameHandler)}'*");
        secondWithResponse
            .Should()
            .ThrowExactly<InvalidOperationException>()
            .WithMessage($"*'{typeof(FindHandler)}'*'{typeof(OtherFindHandler)}'*");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_send_to_the_handler_a_test_registers_in_place_of_the_real_one(bool before)
    {
        // given
        var services = new ServiceCollection();

        if (before)
        {
            services.AddScoped<IRequestHandler<Find, Result<string>>, OtherFindHandler>();
        }

        services.AddRequestHandler<Find, Result<string>, FindHandler>();

        if (!before)
        {
            services.AddScoped<IRequestHandler<Find, Result<string>>, OtherFindHandler>();
        }

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        // when
        var response = await scope.ServiceProvider.GetRequiredService<ISender>().Send(new Find(), AbortToken);

        // then
        response.GetValueOrThrow().Should().Be("other");
    }

    [Fact]
    public async Task should_refuse_a_handler_registered_under_a_name_the_sender_never_asks_for()
    {
        // given a test that replaces the handler with the interface its class is declared with
        var services = new ServiceCollection();
        services.AddRequestHandler<Rename, Result, RenameHandler>();
        services.AddScoped<IRequestHandler<Rename>, OtherRenameHandler>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        // when
        var resolve = () => scope.ServiceProvider.GetRequiredService<ISender>();

        // then
        resolve
            .Should()
            .ThrowExactly<InvalidOperationException>()
            .WithMessage($"*'{typeof(Rename)}'*Register it as IRequestHandler<Rename, Result>.");
    }

    private sealed record Rename : IRequest;

    private sealed record Find : IRequest<Result<string>>;

    // Private and registered by hand: the module generated for this project must not find them.
#pragma warning disable HA005 // These classes are for the tests of hand registration only.
    private sealed class RenameHandler : IRequestHandler<Rename>
    {
        public ValueTask<Result> HandleAsync(Rename request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result.Success);
    }

    private sealed class OtherRenameHandler : IRequestHandler<Rename>
    {
        public ValueTask<Result> HandleAsync(Rename request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result.Success);
    }

    private sealed class FindHandler : IRequestHandler<Find, Result<string>>
    {
        public ValueTask<Result<string>> HandleAsync(Find request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<Result<string>>("real");
    }

    private sealed class OtherFindHandler : IRequestHandler<Find, Result<string>>
    {
        public ValueTask<Result<string>> HandleAsync(Find request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<Result<string>>("other");
    }
#pragma warning restore HA005
}
