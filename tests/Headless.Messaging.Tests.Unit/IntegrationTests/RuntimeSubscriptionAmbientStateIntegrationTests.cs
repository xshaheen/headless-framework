// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.MultiTenancy;
using Headless.Primitives;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Tests.IntegrationTests;

/// <summary>
/// A runtime subscription outlives the caller that creates it, so its consumer loop must not keep that caller's ambient
/// state and lend it to the messages that arrive later. The subscriptions are every-instance ones because those run on
/// the consumer loop itself; a competing delivery hops to the dispatcher's own loop.
/// </summary>
public sealed class RuntimeSubscriptionAmbientStateIntegrationTests : TestBase
{
    private const string _MessageName = "tests.runtime-ambient-probe";

    private static readonly AsyncLocal<string?> _Ambient = new();

    [Fact]
    public async Task should_run_a_tenantless_message_with_no_tenant_while_the_subscribers_tenant_scope_is_open()
    {
        // given
        await using var provider = await _CreateStartedProviderAsync(propagateTenant: true);
        var currentTenant = provider.GetRequiredService<ICurrentTenant>();
        using var subscriberScope = currentTenant.Change("tenant-a");
        var observed = await _SubscribeAsync(provider, static services =>
            services.GetRequiredService<ICurrentTenant>().Id
        );

        // when: a sender without a tenant publishes while the subscriber still runs under its own
        using (currentTenant.Change(null))
        {
            await _PublishAsync(provider);
        }

        // then
        (await observed.Task.Bounded()).Should().BeNull();
    }

    [Fact]
    public async Task should_not_lend_the_subscribers_ambient_state_to_later_messages()
    {
        // given: ambient state no scope ends, as a culture, an activity, or a custom AsyncLocal is
        await using var provider = await _CreateStartedProviderAsync(propagateTenant: false);
        _Ambient.Value = "subscriber";
        var observed = await _SubscribeAsync(provider, static _ => _Ambient.Value);
        _Ambient.Value = null;

        // when
        await _PublishAsync(provider);

        // then
        (await observed.Task.Bounded()).Should().BeNull();
    }

    private async Task<TaskCompletionSource<string?>> _SubscribeAsync(
        ServiceProvider provider,
        Func<IServiceProvider, string?> read
    )
    {
        var observed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await provider
            .GetRequiredService<IRuntimeSubscriber>()
            .SubscribeAsync<AmbientProbeMessage>(
                AmbientProbeMessage.Topic,
                (_, services, _) =>
                {
                    observed.TrySetResult(read(services));
                    return ValueTask.FromResult(Result.Success);
                },
                new RuntimeSubscriptionOptions
                {
                    Identity = _MessageName,
                    HandlerId = "runtime.ambient.probe",
                    EveryInstance = true,
                },
                AbortToken
            );

        return observed;
    }

    private Task _PublishAsync(ServiceProvider provider)
    {
        return provider
            .GetRequiredService<IBus>()
            .PublishAsync(
                AmbientProbeMessage.Topic,
                new AmbientProbeMessage("m1"),
                new PublishOptions { DeliveryMode = DeliveryMode.Durable },
                AbortToken
            );
    }

    private async Task<ServiceProvider> _CreateStartedProviderAsync(bool propagateTenant)
    {
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.Services.AddLogging(logging =>
        {
            logging.AddProvider(LoggerProvider);
            logging.SetMinimumLevel(LogLevel.Debug);
        });

        if (propagateTenant)
        {
            builder.AddHeadlessTenancy(tenancy => tenancy.Messaging(messaging => messaging.PropagateTenant()));
        }

        builder.Services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });

        var provider = builder.Services.BuildServiceProvider();
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        return provider;
    }

    private sealed record AmbientProbeMessage(string Id)
    {
        public static readonly SignalTopic<AmbientProbeMessage> Topic = new("tests.runtime-ambient-probe");
    }
}
