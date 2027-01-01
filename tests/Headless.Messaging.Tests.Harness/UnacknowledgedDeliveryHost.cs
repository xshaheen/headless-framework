// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Primitives;
using Microsoft.Extensions.DependencyInjection;
using Tests.Simulation;

namespace Tests;

/// <summary>
/// One host of the unacknowledged-delivery scenario: the real pipeline on a provider's real transport, over an in-memory
/// store it can share with another host, and a fault plan that can freeze the host right after a store write.
/// </summary>
internal sealed class UnacknowledgedDeliveryHost : IAsyncDisposable
{
    private readonly ServiceProvider _services;
    private readonly FaultInjectingDataStorage _storage;
    private readonly UnacknowledgedDeliveryLog _log;
    private readonly string _destination;

    private UnacknowledgedDeliveryHost(ServiceProvider services, FaultScript faults, string destination)
    {
        _services = services;
        _storage = services.GetRequiredService<FaultInjectingDataStorage>();
        _log = services.GetRequiredService<UnacknowledgedDeliveryLog>();
        _destination = destination;
        Faults = faults;
    }

    /// <summary>Gets the fault plan of this host's store calls alone.</summary>
    public FaultScript Faults { get; }

    /// <summary>Gets the store under the fault plan, for another host to share.</summary>
    public IDataStorage Store => _storage.Inner;

    /// <summary>Gets how many deliveries the broker handed this host that reached its inbox, duplicates included.</summary>
    public int Admissions => _storage.CallsFinished(StorageOperation.AdmitReceivedMessage);

    /// <summary>Gets what this host's handler ran, in order.</summary>
    public IReadOnlyCollection<string> Handled => _log.Handled;

    /// <param name="destination">The queue the host publishes to and consumes from.</param>
    /// <param name="configureTransport">Wires the host's transport.</param>
    /// <param name="sharedStore">Another host's store, or <see langword="null"/> for one of its own.</param>
    public static UnacknowledgedDeliveryHost Create(
        string destination,
        Action<MessagingSetupBuilder> configureTransport,
        IDataStorage? sharedStore = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<UnacknowledgedDeliveryLog>();
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(SignalTopic.FromRuntimeName<UnacknowledgedDelivery>(destination), MessageLanes.Queue);
            messaging.AddModule<UnacknowledgedDeliveryModule>();
        });
        services.AddHeadlessMessaging(setup =>
        {
            configureTransport(setup);
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;

            // A stored message that nobody runs falls due after a second, and the retry pass looks twice a second.
            setup.Options.RetryPolicy.InitialDispatchGrace = TimeSpan.FromSeconds(1);
            setup.Options.RetryProcessor.BaseInterval = TimeSpan.FromMilliseconds(500);
            setup.Options.RetryProcessor.AdaptivePolling = false;
        });

        if (sharedStore is not null)
        {
            // Registered as an instance, so this host never disposes the rows another host still holds.
            services.AddSingleton(sharedStore);
        }

        var faults = new FaultScript();
        FaultInjectingDataStorage.Install(services, faults, new SimulationClock());

        return new UnacknowledgedDeliveryHost(services.BuildServiceProvider(), faults, destination);
    }

    public Task StartAsync(CancellationToken cancellationToken) =>
        _services.SetupResourcesAndBootstrapAsync(cancellationToken);

    /// <summary>Sends straight to the broker, so the store holds no published row for a retry pass to send again.</summary>
    public Task PublishAsync(string marker, CancellationToken cancellationToken) =>
        _services
            .GetRequiredService<IQueue>()
            .EnqueueAsync(
                SignalTopic.FromRuntimeName<UnacknowledgedDelivery>(_destination),
                new UnacknowledgedDelivery(marker),
                new QueueOptions { DeliveryMode = DeliveryMode.Direct },
                cancellationToken
            );

    /// <summary>Counts the received messages of the store that succeeded, whichever host ran them.</summary>
    public async ValueTask<int> CountSucceededAsync(CancellationToken cancellationToken)
    {
        var page = await Store
            .GetMonitoringApi()
            .GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = MessageType.Subscribe,
                    Name = _destination,
                    Lane = MessageLane.Queue,
                    PageSize = 10,
                },
                cancellationToken
            );

        return page.Items.Count(static row => row.StatusName == StatusName.Succeeded);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            // A frozen call would hold shutdown until its timeout. It fails only once the stop has begun, so the host does
            // not try the call again, and still runs no handler.
            var stop = _services.GetRequiredService<IBootstrapper>().DisposeAsync();
            Faults.ReleaseFrozenCalls();
            await stop;
        }
        finally
        {
            await _services.DisposeAsync();
        }
    }
}

internal sealed record UnacknowledgedDelivery(string Marker);

/// <summary>What one host's handler ran, in order.</summary>
internal sealed class UnacknowledgedDeliveryLog
{
    private readonly ConcurrentQueue<string> _handled = new();

    public IReadOnlyCollection<string> Handled => [.. _handled];

    public void Record(string marker) => _handled.Enqueue(marker);
}

internal sealed class UnacknowledgedDeliveryConsumer(UnacknowledgedDeliveryLog log) : IConsume<UnacknowledgedDelivery>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<UnacknowledgedDelivery> context,
        CancellationToken cancellationToken
    )
    {
        log.Record(context.Message.Marker);
        return ValueTask.FromResult(Result.Success);
    }
}

/// <summary>
/// What the source generator emits for the consumer above, written out because the harness assembly does not run the
/// generator.
/// </summary>
internal sealed class UnacknowledgedDeliveryModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog)
    {
        catalog.AddQueueConsumer<UnacknowledgedDeliveryConsumer, UnacknowledgedDelivery>(
            "conformance.unacknowledged-delivery.projection",
            static (services, context, cancellationToken) =>
                ActivatorUtilities
                    .CreateInstance<UnacknowledgedDeliveryConsumer>(services)
                    .ConsumeAsync((ConsumeContext<UnacknowledgedDelivery>)context, cancellationToken)
        );
    }
}
