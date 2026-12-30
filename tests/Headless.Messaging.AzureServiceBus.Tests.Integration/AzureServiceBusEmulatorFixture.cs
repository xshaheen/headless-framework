// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Azure.Messaging.ServiceBus.Administration;
using Headless.Messaging;
using Headless.Messaging.AzureServiceBus;
using Headless.Messaging.Transport;

namespace Tests;

/// <summary>
/// Runs the Azure Service Bus provider against the local emulator at its defaults, which only check the topology, on the
/// fixed entities <c>Emulator/Config.json</c> declares. The real namespace stays the evidence for provisioning, the administration API,
/// and every-instance subscriptions, which the emulator cannot stand in for.
/// </summary>
/// <remarks>
/// The emulator and SQL Server start only after the user accepts their licenses by setting
/// <see cref="EulaEnvironmentVariable"/> to <c>Y</c>. Without it every emulator test skips and no container starts.
/// </remarks>
public sealed class AzureServiceBusEmulatorFixture : IAsyncLifetime
{
    /// <summary>The manifest profile the emulator leaves report under.</summary>
    public const string ProviderName = "Azure Service Bus Emulator";

    /// <summary>Set to <c>Y</c> to accept the emulator's and SQL Server's license terms and run the emulator tests.</summary>
    public const string EulaEnvironmentVariable = "HEADLESS_ACCEPT_SERVICEBUS_EMULATOR_EULA";

    /// <summary>The topic <c>Config.json</c> declares, with <see cref="FanOutSubscriptions"/> on it.</summary>
    public const string TopicName = "emulator-topic";

    /// <summary>
    /// The queue <c>Config.json</c> declares for the key-sequencing scenario alone. The scenario's host publishes to it
    /// by message name, which is how the provider names a Queue-lane queue, so no session hands it out.
    /// </summary>
    public const string KeySequencingQueueName = "emulator-queue-key-sequencing";

    /// <summary>
    /// The queue <c>Config.json</c> declares for the batch scenario's consumer that closes its batches on size, used by
    /// no other test. The scenario's host publishes to it by message name, so no session hands it out.
    /// </summary>
    public const string BatchSizeQueueName = "emulator-queue-batch-size";

    /// <summary>
    /// The queue <c>Config.json</c> declares for the batch scenario's consumer that closes its batch on its maximum
    /// wait, used by no other test.
    /// </summary>
    public const string BatchTimeQueueName = "emulator-queue-batch-time";

    private const string _EulaUrl =
        "https://github.com/Azure/azure-service-bus-emulator-installer/blob/main/EMULATOR_EULA.txt";

    // Config.json declares this many queues; each session takes one of its own, so no test reads another's leftovers.
    private const int _QueueCount = 25;

    // Config.json declares one more queue whose max delivery count is this, for the one scenario that spends it.
    private const int _DeliveryLimitQueueMaxDeliveryCount = 3;
    private const string _DeliveryLimitQueueName = "emulator-queue-delivery-limit-3";

    /// <summary>
    /// How long the one <c>Config.json</c> queue for the expiry scenario keeps a message. The conformance message carries
    /// no delivery deadline, so the queue's default time-to-live decides, and Service Bus also caps a message's own
    /// time-to-live at it. It therefore applies to the scenario's fresh message too: it must cover the consumer opening
    /// its receive link, which the processor does on its first receive, after the consumer reports ready.
    /// </summary>
    public static readonly TimeSpan TimeToLiveQueueTimeToLive = TimeSpan.FromSeconds(5);
    private const string _TimeToLiveQueueName = "emulator-queue-ttl-5s";

    // Config.json declares one session-enabled queue, the only Service Bus entity that orders the messages of one key.
    private const string _SessionQueueName = "emulator-queue-sessions";

    private AzureServiceBusEmulatorContainer? _emulator;
    private int _queuesTaken;
    private int _deliveryLimitQueueTaken;
    private int _timeToLiveQueueTaken;
    private int _sessionQueueTaken;

    /// <summary>The two subscriptions <c>Config.json</c> declares on <see cref="TopicName"/>, each matching every message.</summary>
    public static IReadOnlyList<string> FanOutSubscriptions { get; } = ["emulator-fanout-a", "emulator-fanout-b"];

    public string ConnectionString => _RequireEmulator().ConnectionString;

    /// <summary>
    /// The connection string for the emulator's management port. A host sets it as
    /// <see cref="AzureServiceBusMessagingOptions.AdministrationConnectionString"/>, because <see cref="ConnectionString"/>
    /// names only the AMQP port, and an administration client built from it sends HTTP to that port, which ends the
    /// response unanswered.
    /// </summary>
    public string AdministrationConnectionString => _RequireEmulator().AdministrationConnectionString;

    public async ValueTask InitializeAsync()
    {
        if (!_IsEulaAccepted)
        {
            return;
        }

        _emulator = await AzureServiceBusEmulatorContainer.StartAsync(stableAmqpAddress: false, CancellationToken.None);
    }

    /// <summary>Opens a session on a queue no other session of this run has used.</summary>
    public ValueTask<TransportConsumerConformanceSession> CreateQueueSessionAsync(CancellationToken cancellationToken)
    {
        return CreateQueueSessionAsync(new TransportConformanceSessionOptions(), cancellationToken);
    }

    /// <summary>
    /// Opens a session on a queue no other session of this run has used, with the session's header builder and
    /// concurrency. A delivery limit, a time-to-live, and routing affinity are properties of the queue, so each one must
    /// match a queue <c>Config.json</c> declared for it, and a session asks for at most one of them.
    /// </summary>
    public ValueTask<TransportConsumerConformanceSession> CreateQueueSessionAsync(
        TransportConformanceSessionOptions options,
        CancellationToken cancellationToken
    )
    {
        var connectionString = ConnectionString;
        var queueName = _TakeQueue(options);
        var group = $"group-{Guid.NewGuid():N}";
        // A session that asks for no concurrency keeps the shared builder's default of two, which the other emulator
        // scenarios were written against.
        ConsumerClientRequest? request =
            options.Concurrency == new TransportConformanceSessionOptions().Concurrency
                ? null
                : new(group, options.Concurrency, MessageLane.Queue);

        return AzureServiceBusFixture.CreateSessionAsync(
            connectionString,
            MessageLane.Queue,
            queueName,
            group,
            AzureServiceBusMessagingOptions.DefaultTopicPath,
            disposeEntity: null,
            cancellationToken,
            replacementToken =>
                AzureServiceBusFixture.CreateSessionAsync(
                    connectionString,
                    MessageLane.Queue,
                    queueName,
                    group,
                    AzureServiceBusMessagingOptions.DefaultTopicPath,
                    disposeEntity: null,
                    replacementToken,
                    enableSessions: options.RoutingAffinity,
                    request: request,
                    sessionOptions: options
                ),
            enableSessions: options.RoutingAffinity,
            request: request,
            sessionOptions: options
        );
    }

    /// <summary>
    /// Opens a session on a queue created for it at run time, which its test may delete. The replacement session creates
    /// the queue again when it is gone, as a deployment that restores it does.
    /// </summary>
    public async ValueTask<TransportConsumerConformanceSession> CreateDeletableQueueSessionAsync(
        CancellationToken cancellationToken
    )
    {
        var connectionString = ConnectionString;
        var administration = new ServiceBusAdministrationClient(AdministrationConnectionString);
        var queueName = $"deletable-{Guid.NewGuid():N}";
        var group = $"group-{Guid.NewGuid():N}";
        await administration.CreateQueueAsync(queueName, cancellationToken);

        return await AzureServiceBusFixture.CreateSessionAsync(
            connectionString,
            MessageLane.Queue,
            queueName,
            group,
            AzureServiceBusMessagingOptions.DefaultTopicPath,
            disposeEntity: async () =>
            {
                if (await administration.QueueExistsAsync(queueName, CancellationToken.None))
                {
                    await administration.DeleteQueueAsync(queueName, CancellationToken.None);
                }
            },
            cancellationToken,
            async replacementToken =>
            {
                if (!await administration.QueueExistsAsync(queueName, replacementToken))
                {
                    await administration.CreateQueueAsync(queueName, replacementToken);
                }

                return await AzureServiceBusFixture.CreateSessionAsync(
                    connectionString,
                    MessageLane.Queue,
                    queueName,
                    group,
                    AzureServiceBusMessagingOptions.DefaultTopicPath,
                    disposeEntity: null,
                    replacementToken
                );
            }
        );
    }

    /// <summary>Gets the Docker host port the emulator's AMQP endpoint is published on, for a proxy to forward to.</summary>
    public int AmqpHostPort => _RequireEmulator().AmqpHostPort;

    /// <summary>
    /// Opens a session on a queue no other session of this run has used, whose producer and consumer reach the emulator's
    /// AMQP endpoint at <paramref name="amqpAddress"/> (<c>host:port</c>) instead of its published port.
    /// </summary>
    public ValueTask<TransportConsumerConformanceSession> CreateQueueSessionAsync(
        string amqpAddress,
        CancellationToken cancellationToken
    )
    {
        _RequireEmulator();

        return AzureServiceBusFixture.CreateSessionAsync(
            AzureServiceBusEmulatorContainer.ConnectionStringFor(amqpAddress),
            MessageLane.Queue,
            _TakeQueue(),
            $"group-{Guid.NewGuid():N}",
            AzureServiceBusMessagingOptions.DefaultTopicPath,
            disposeEntity: null,
            cancellationToken
        );
    }

    /// <summary>
    /// Takes every message the dead-letter subqueue of the session's queue holds and returns their message ids.
    /// </summary>
    public ValueTask<IReadOnlyList<string>> TakeDeadLetteredMessageIdsAsync(
        TransportConsumerConformanceSession session,
        CancellationToken cancellationToken
    )
    {
        return AzureServiceBusFixture.TakeDeadLetteredMessageIdsAsync(
            ConnectionString,
            session.Destination,
            cancellationToken
        );
    }

    /// <summary>Opens a Bus session that reads <see cref="TopicName"/> through <paramref name="subscriptionName"/>.</summary>
    public ValueTask<TransportConsumerConformanceSession> CreateBusSessionAsync(
        string subscriptionName,
        string messageName,
        CancellationToken cancellationToken
    )
    {
        return AzureServiceBusFixture.CreateSessionAsync(
            ConnectionString,
            MessageLane.Bus,
            messageName,
            subscriptionName,
            TopicName,
            disposeEntity: null,
            cancellationToken
        );
    }

    /// <summary>
    /// Opens a session on an emulator of its own whose AMQP address stays the same across a restart, so restarting it
    /// disturbs no other test and the session finds it again at the address it already holds.
    /// </summary>
    public async ValueTask<InterruptibleTransportSession> CreateInterruptibleSessionAsync(
        CancellationToken cancellationToken
    )
    {
        RequireEulaAccepted();

        var emulator = await AzureServiceBusEmulatorContainer.StartAsync(stableAmqpAddress: true, cancellationToken);

        try
        {
            var session = await AzureServiceBusFixture.CreateSessionAsync(
                emulator.ConnectionString,
                MessageLane.Queue,
                _QueueName(1),
                $"group-{Guid.NewGuid():N}",
                AzureServiceBusMessagingOptions.DefaultTopicPath,
                disposeEntity: null,
                cancellationToken
            );

            return new InterruptibleTransportSession(session, emulator.RestartAsync, emulator.DisposeAsync);
        }
        catch
        {
            await emulator.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_emulator is not null)
        {
            await _emulator.DisposeAsync();
        }
    }

    /// <summary>Skips the calling test unless the user opted in to the emulator's and SQL Server's licenses.</summary>
    public static void RequireEulaAccepted()
    {
        if (!_IsEulaAccepted)
        {
            Assert.Skip(
                $"Azure Service Bus emulator tests need {EulaEnvironmentVariable}=Y. Setting it accepts the emulator's "
                    + $"license ({_EulaUrl}) and the SQL Server license of the database the emulator runs on; the tests "
                    + "never accept either on your behalf."
            );
        }
    }

    private static bool _IsEulaAccepted =>
        string.Equals(
            Environment.GetEnvironmentVariable(EulaEnvironmentVariable),
            "Y",
            StringComparison.OrdinalIgnoreCase
        );

    /// <summary>Gets the started emulator, for tests of its own port check.</summary>
    internal AzureServiceBusEmulatorContainer Emulator => _RequireEmulator();

    private AzureServiceBusEmulatorContainer _RequireEmulator()
    {
        RequireEulaAccepted();

        return _emulator
            ?? throw new InvalidOperationException("The Azure Service Bus emulator fixture has not been initialized.");
    }

    /// <summary>
    /// Takes a plain <c>Config.json</c> queue no other test of this run has used, for a test that drives the provider
    /// through a host instead of a session.
    /// </summary>
    public string TakeQueue()
    {
        _RequireEmulator();
        return _TakeQueue();
    }

    private string _TakeQueue()
    {
        var index = Interlocked.Increment(ref _queuesTaken);

        return index <= _QueueCount
            ? _QueueName(index)
            : throw new InvalidOperationException(
                $"Every one of the {_QueueCount} emulator queues is in use; declare more in Emulator/Config.json."
            );
    }

    private string _TakeQueue(TransportConformanceSessionOptions options)
    {
        // Only the options a Config.json queue or the consumer request carries; anything else has no emulator entity.
        if (
            options with
            {
                Concurrency = 1,
                HeaderBuilder = null,
                DeliveryLimit = null,
                DeadLettering = false,
                TimeToLive = null,
                RoutingAffinity = false,
            } != new TransportConformanceSessionOptions()
        )
        {
            throw new NotSupportedException($"The emulator leaves do not configure {options}.");
        }

        return (options.DeliveryLimit, options.TimeToLive, options.RoutingAffinity) switch
        {
            (null, null, false) => _TakeQueue(),
            (_DeliveryLimitQueueMaxDeliveryCount, null, false) => _TakeOnce(
                ref _deliveryLimitQueueTaken,
                _DeliveryLimitQueueName
            ),
            (null, { } timeToLive, false) when timeToLive == TimeToLiveQueueTimeToLive => _TakeOnce(
                ref _timeToLiveQueueTaken,
                _TimeToLiveQueueName
            ),
            (null, null, true) => _TakeOnce(ref _sessionQueueTaken, _SessionQueueName),
            _ => throw new NotSupportedException($"Emulator/Config.json declares no queue that serves {options}."),
        };
    }

    private static string _TakeOnce(ref int taken, string queueName)
    {
        return Interlocked.Exchange(ref taken, 1) == 0
            ? queueName
            : throw new InvalidOperationException(
                $"The emulator queue '{queueName}' is in use; declare another in Emulator/Config.json."
            );
    }

    private static string _QueueName(int index) =>
        $"emulator-queue-{index.ToString("00", CultureInfo.InvariantCulture)}";
}

[CollectionDefinition("AzureServiceBusEmulator", DisableParallelization = true)]
public sealed class AzureServiceBusEmulatorCollection : ICollectionFixture<AzureServiceBusEmulatorFixture>;
