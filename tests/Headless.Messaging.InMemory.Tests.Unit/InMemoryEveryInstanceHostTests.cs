// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Messaging;
using Headless.Messaging.InMemory;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tests;

/// <summary>
/// Two hosts on one shared in-memory transport stand in for two processes of one application: an every-instance
/// consumer receives every message in both, while a competing consumer of the same shape receives it in one.
/// </summary>
public sealed class InMemoryEveryInstanceHostTests : TestBase
{
    private const string _Sentinel = "sentinel";

    [Fact]
    public async Task should_deliver_every_message_once_to_each_host_of_an_every_instance_consumer()
    {
        // given
        var transport = new MemoryQueue(NullLogger<MemoryQueue>.Instance);
        await using var first = await _StartHostAsync(transport);
        await using var second = await _StartHostAsync(transport);
        var bus = first.GetRequiredService<IBus>();

        var firstProbe = first.GetRequiredService<HostProbe>();
        var secondProbe = second.GetRequiredService<HostProbe>();
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sentinelDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void CheckDelivered()
        {
            if (
                firstProbe.EveryInstance.Count == 2
                && secondProbe.EveryInstance.Count == 2
                && firstProbe.Competing.Count + secondProbe.Competing.Count == 2
            )
            {
                delivered.TrySetResult();
            }

            if (
                firstProbe.EveryInstance.Contains(_Sentinel, StringComparer.Ordinal)
                && secondProbe.EveryInstance.Contains(_Sentinel, StringComparer.Ordinal)
                && firstProbe.Competing.Concat(secondProbe.Competing).Contains(_Sentinel, StringComparer.Ordinal)
            )
            {
                sentinelDelivered.TrySetResult();
            }
        }

        firstProbe.Recorded += (_, _) => CheckDelivered();
        secondProbe.Recorded += (_, _) => CheckDelivered();

        // when
        await bus.PublishAsync(RateChanged.Topic, new RateChanged("EUR"), cancellationToken: AbortToken);
        await bus.PublishAsync(RateChanged.Topic, new RateChanged("USD"), cancellationToken: AbortToken);
        await delivered.Task.Bounded();

        // A sentinel published after the rest reaches each consumer behind any extra copy of EUR or USD that is still
        // in flight, so waiting for it gives a duplicate the time to show up.
        await bus.PublishAsync(RateChanged.Topic, new RateChanged(_Sentinel), cancellationToken: AbortToken);
        await sentinelDelivered.Task.Bounded();

        // then
        firstProbe.EveryInstance.Should().BeEquivalentTo(["EUR", "USD", _Sentinel]);
        secondProbe.EveryInstance.Should().BeEquivalentTo(["EUR", "USD", _Sentinel]);
        firstProbe
            .Competing.Concat(secondProbe.Competing)
            .Should()
            .BeEquivalentTo(["EUR", "USD", _Sentinel], "replicas of a competing identity share one copy");
    }

    private static async Task<ServiceProvider> _StartHostAsync(MemoryQueue transport)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<HostProbe>();
        services.ConfigureMessaging(messaging => messaging.AddModule<RatesModule>());
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
        });

        // Registered last, so both hosts resolve the one transport instead of their own.
        services.AddSingleton(transport);

        var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        return provider;
    }
}

public sealed record RateChanged(string Currency)
{
    public static readonly SignalTopic<RateChanged> Topic = new("RateChanged");
}

public sealed class HostProbe
{
    public ConcurrentQueue<string> EveryInstance { get; } = new();

    public ConcurrentQueue<string> Competing { get; } = new();

    /// <summary>Raised after a consumer records a message, so a test waits on deliveries instead of polling.</summary>
    public event EventHandler? Recorded;

    public void RecordEveryInstance(string currency)
    {
        EveryInstance.Enqueue(currency);
        Recorded?.Invoke(this, EventArgs.Empty);
    }

    public void RecordCompeting(string currency)
    {
        Competing.Enqueue(currency);
        Recorded?.Invoke(this, EventArgs.Empty);
    }
}

public sealed class RateCache(HostProbe probe) : IConsume<RateChanged>
{
    public ValueTask<Result> ConsumeAsync(ConsumeContext<RateChanged> context, CancellationToken cancellationToken)
    {
        probe.RecordEveryInstance(context.Message.Currency);
        return ValueTask.FromResult(Result.Success);
    }
}

public sealed class RateProjection(HostProbe probe) : IConsume<RateChanged>
{
    public ValueTask<Result> ConsumeAsync(ConsumeContext<RateChanged> context, CancellationToken cancellationToken)
    {
        probe.RecordCompeting(context.Message.Currency);
        return ValueTask.FromResult(Result.Success);
    }
}

public sealed class RatesModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog)
    {
        catalog.AddTopic(RateChanged.Topic);

        catalog.AddBusConsumer<RateCache, RateChanged>("rates.cache", everyInstance: true, _Dispatch<RateCache>());
        catalog.AddBusConsumer<RateProjection, RateChanged>(
            "rates.projection",
            everyInstance: false,
            _Dispatch<RateProjection>()
        );
    }

    private static MessageConsumerDispatch _Dispatch<TConsumer>()
        where TConsumer : class, IConsume<RateChanged> =>
        static (services, context, cancellationToken) =>
            ActivatorUtilities
                .CreateInstance<TConsumer>(services)
                .ConsumeAsync((ConsumeContext<RateChanged>)context, cancellationToken);
}
