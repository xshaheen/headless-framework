// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Primitives;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tests.Helpers;

namespace Tests;

/// <summary>
/// Stops the broker under a running consuming host and checks that the host reports it unreachable, then reachable
/// again once the broker is back. Each leaf owns an isolated broker it can interrupt without disturbing other tests.
/// </summary>
public abstract class TransportConnectivityTestsBase : TestBase
{
    /// <summary>Gets how long the host may take to notice the outage.</summary>
    protected virtual TimeSpan OutageDetectionTimeout => TimeSpan.FromMinutes(2);

    /// <summary>Gets how long the host may take to notice the broker is back, a watchdog rebuild included.</summary>
    protected virtual TimeSpan RecoveryTimeout => TimeSpan.FromMinutes(2);

    /// <summary>
    /// Gets how often the host checks its consumers and rebuilds a stopped one, or <see langword="null"/> to keep the
    /// host's own 30-second cadence. The default keeps it, so the suite holds detection and recovery to their windows
    /// at the pace an application runs. A leaf shortens it only where each rebuild is the transport's one way back to
    /// the broker and a sibling transport already proves the shared check at the host's cadence.
    /// </summary>
    protected virtual TimeSpan? TransportCheckInterval => null;

    /// <summary>Gets the lane the probe consumer listens on.</summary>
    protected virtual MessageLane ProbeLane => MessageLane.Bus;

    /// <summary>Gets the broker name of the message the probe consumer subscribes to, unique per test.</summary>
    protected string ProbeMessageName { get; } = $"connectivity-{Guid.NewGuid():N}";

    /// <summary>Starts the leaf's isolated broker.</summary>
    protected abstract ValueTask StartBrokerAsync(CancellationToken cancellationToken);

    /// <summary>Points the host's transport at the isolated broker.</summary>
    protected abstract void ConfigureTransport(MessagingSetupBuilder setup);

    /// <summary>Makes the broker unreachable while keeping its state for <see cref="RestoreBrokerAsync"/>.</summary>
    protected abstract Task InterruptBrokerAsync(CancellationToken cancellationToken);

    /// <summary>Makes the broker reachable again at the address the host already uses.</summary>
    protected abstract Task RestoreBrokerAsync(CancellationToken cancellationToken);

    /// <summary>Releases the isolated broker.</summary>
    protected abstract ValueTask StopBrokerAsync();

    [Fact]
    public virtual async Task should_report_the_broker_unreachable_while_it_is_down_and_reachable_once_it_is_back()
    {
        await StartBrokerAsync(AbortToken);

        try
        {
            var services = new ServiceCollection();
            services.AddLogging(builder =>
            {
                builder.AddProvider(LoggerProvider);
                builder.SetMinimumLevel(LogLevel.Information);
            });
            services.ConfigureMessaging(messaging =>
                messaging.Message(
                    SignalTopic.FromRuntimeName<ConnectivityProbeMessage>(ProbeMessageName),
                    MessageLanes.Both
                )
            );
            services.AddHeadlessMessaging(setup =>
            {
                ConfigureTransport(setup);
                setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
                setup.UseInMemoryStorage();
                if (ProbeLane is MessageLane.Queue)
                {
                    setup.AddModule<ConnectivityProbeQueueModule>();
                }
                else
                {
                    setup.AddModule<ConnectivityProbeBusModule>();
                }
            });
            services.AddSingleton<ConnectivityProbeConsumer>();

            await using var provider = services.BuildServiceProvider();
            var bootstrapper = provider.GetRequiredService<IBootstrapper>();
            var connectivity = provider.GetRequiredService<TransportConnectivity>();
            if (TransportCheckInterval is { } checkInterval)
            {
                provider.SetTransportCheckInterval(checkInterval);
            }

            await provider.ProvisionResourcesAsync(AbortToken);
            await bootstrapper.BootstrapAsync(AbortToken);
            connectivity.IsReachable.Should().BeTrue("the host just reached the broker to subscribe");

            await InterruptBrokerAsync(AbortToken);
            await _WaitUntilAsync(() => !connectivity.IsReachable, OutageDetectionTimeout, "the broker is down");

            await RestoreBrokerAsync(AbortToken);
            await _WaitUntilAsync(() => connectivity.IsReachable, RecoveryTimeout, "the broker is back");

            await bootstrapper.DisposeAsync();
        }
        finally
        {
            await StopBrokerAsync();
        }
    }

    private static async Task _WaitUntilAsync(Func<bool> condition, TimeSpan timeout, string because)
    {
        try
        {
            await Eventually.UntilAsync(
                condition,
                timeout: timeout,
                interval: TimeSpan.FromMilliseconds(250),
                cancellationToken: AbortToken
            );
        }
        catch (TimeoutException)
        {
            condition().Should().BeTrue($"{because}, and {timeout} passed without the host reporting it");
        }
    }
}

public sealed record ConnectivityProbeMessage;

public sealed class ConnectivityProbeConsumer : IConsume<ConnectivityProbeMessage>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<ConnectivityProbeMessage> context,
        CancellationToken cancellationToken
    )
    {
        return ValueTask.FromResult(Result.Success);
    }
}

/// <summary>Registers the probe as a competing consumer on the Bus lane.</summary>
public sealed class ConnectivityProbeBusModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog)
    {
        catalog.AddBusConsumer<ConnectivityProbeConsumer, ConnectivityProbeMessage>(
            "tests.transport-connectivity.probe",
            everyInstance: false,
            TestConsumerDispatch.FromServices<ConnectivityProbeConsumer, ConnectivityProbeMessage>()
        );
    }
}

/// <summary>Registers the probe as a consumer on the Queue lane.</summary>
public sealed class ConnectivityProbeQueueModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog)
    {
        catalog.AddQueueConsumer<ConnectivityProbeConsumer, ConnectivityProbeMessage>(
            "tests.transport-connectivity.queue-probe",
            TestConsumerDispatch.FromServices<ConnectivityProbeConsumer, ConnectivityProbeMessage>()
        );
    }
}
