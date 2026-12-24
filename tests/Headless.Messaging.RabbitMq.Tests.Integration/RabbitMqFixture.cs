// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using DotNet.Testcontainers.Containers;
using Headless.Messaging;
using Headless.Messaging.RabbitMq;
using Headless.Messaging.Transport;
using Headless.Testing.Testcontainers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Testcontainers.RabbitMq;

namespace Tests;

/// <summary>
/// A virtual host of its own on the RabbitMQ broker the test run shares, and the collection of the consumer, publish,
/// and payload suites. Every collection gets its own instance of this fixture, and so its own virtual host: exchanges,
/// queues, and the operator commands here are all scoped to it, which lets the collections below run beside each
/// other. The tests of one collection share its virtual host, so they run one at a time. No suite stops, restarts, or
/// cuts the shared broker: a test that needs to do so starts a broker or a proxy of its own.
/// </summary>
[UsedImplicitly]
[CollectionDefinition]
public sealed class RabbitMqFixture : HeadlessRabbitMqFixture, ICollectionFixture<RabbitMqFixture>
{
    // A rabbitmqctl process occasionally stalls at startup and never reaches the node, and a container exec waits for
    // the process with no bound of its own, so an unbounded call holds the module until the runner's hang timeout.
    private static readonly TimeSpan _RabbitMqCtlTimeout = TimeSpan.FromSeconds(30);

    // A stalled read-only list_* call is asked again, since asking again cannot change broker state. A command that
    // changes state gets one attempt, so a stall fails it.
    private const int _ReadOnlyAttempts = 3;

    private IConnection? _connection;

    /// <summary>
    /// Runs <c>rabbitmqctl</c> in the broker container, failing with <see cref="TimeoutException"/> when the call
    /// stalls instead of waiting for it forever.
    /// </summary>
    public async Task<ExecResult> RabbitMqCtlAsync(IList<string> arguments, CancellationToken cancellationToken)
    {
        var attempts =
            arguments.Count > 0 && arguments[0].StartsWith("list_", StringComparison.Ordinal) ? _ReadOnlyAttempts : 1;
        var perAttempt = _RabbitMqCtlTimeout / attempts;

        for (var attempt = 1; ; attempt++)
        {
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bounded.CancelAfter(perAttempt);

            try
            {
                return await Container.ExecAsync(["rabbitmqctl", .. arguments], bounded.Token);
            }
            catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
            {
                if (attempt < attempts)
                {
                    continue;
                }

                throw new TimeoutException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"rabbitmqctl {string.Join(' ', arguments)} did not finish within {_RabbitMqCtlTimeout} ({attempts} attempt(s))."
                    ),
                    e
                );
            }
        }
    }

    /// <summary>
    /// Deletes <paramref name="queueName"/> the way an operator does, from the broker node rather than an AMQP
    /// connection, which an exclusive queue would refuse.
    /// </summary>
    public async Task DeleteQueueAsOperatorAsync(string queueName, CancellationToken cancellationToken)
    {
        var result = await RabbitMqCtlAsync(["delete_queue", "-p", VirtualHost, queueName], cancellationToken);

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"rabbitmqctl delete_queue {queueName} failed ({result.ExitCode}): {result.Stderr}"
            );
        }
    }

    /// <summary>
    /// Lists the fixture's virtual host's queues as the broker node reports them, the way an operator inspects them, so
    /// a test sees queues that belong to other connections, exclusive ones included.
    /// </summary>
    public async Task<IReadOnlyList<RabbitMqBrokerQueue>> ListQueuesAsOperatorAsync(CancellationToken cancellationToken)
    {
        var result = await RabbitMqCtlAsync(
            ["list_queues", "-p", VirtualHost, "-q", "--no-table-headers", "name", "durable", "exclusive"],
            cancellationToken
        );

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"rabbitmqctl list_queues failed ({result.ExitCode}): {result.Stderr}");
        }

        // Only three-column lines are queue rows. A full-project run once got a shorter line on stdout while the broker
        // was busy with other suites; its text was not captured, and no queue check needs it.
        return result
            .Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static line => line.Split('\t'))
            .Where(static columns => columns.Length == 3)
            .Select(static columns => new RabbitMqBrokerQueue(
                columns[0],
                Durable: bool.Parse(columns[1]),
                Exclusive: bool.Parse(columns[2])
            ))
            .ToArray();
    }

    /// <summary>
    /// Returns whether the broker holds <paramref name="queueName"/>, by a passive declare on a channel of its own. An
    /// exclusive queue of another connection answers with <c>RESOURCE_LOCKED</c> rather than its details, which still
    /// proves it exists.
    /// </summary>
    public async ValueTask<bool> QueueExistsAsync(string queueName, CancellationToken cancellationToken)
    {
        var connection = await GetConnectionAsync();
        await using var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);

        try
        {
            await channel.QueueDeclarePassiveAsync(queueName, cancellationToken);
            return true;
        }
        catch (OperationInterruptedException e) when (e.ShutdownReason?.ReplyCode == Constants.NotFound)
        {
            return false;
        }
        catch (OperationInterruptedException e) when (e.ShutdownReason?.ReplyCode == Constants.ResourceLocked)
        {
            return true;
        }
    }

    /// <summary>Gets or creates a shared connection to RabbitMQ.</summary>
    public async Task<IConnection> GetConnectionAsync()
    {
        if (_connection is { IsOpen: true })
        {
            return _connection;
        }

        var factory = new ConnectionFactory
        {
            HostName = HostName,
            Port = Port,
            VirtualHost = VirtualHost,
            UserName = UserName,
            Password = Password,
        };

        _connection = await factory.CreateConnectionAsync();
        return _connection;
    }

    public ValueTask<TransportConsumerConformanceSession> CreateConformanceSessionAsync(
        CancellationToken cancellationToken,
        string? destination = null,
        string? group = null,
        bool createReplacement = true,
        string? exchangeName = null,
        TransportConformanceSessionOptions? options = null
    )
    {
        return _CreateConformanceSessionAsync(
            MessageLane.Queue,
            destination,
            group,
            exchangeName,
            createReplacement,
            failEnvelopeBuild: false,
            cancellationToken,
            options: options
        );
    }

    public ValueTask<TransportConsumerConformanceSession> CreateBusSessionAsync(
        string exchangeName,
        string destination,
        string group,
        CancellationToken cancellationToken
    )
    {
        return _CreateConformanceSessionAsync(
            MessageLane.Bus,
            destination,
            group,
            exchangeName,
            createReplacement: false,
            failEnvelopeBuild: false,
            cancellationToken
        );
    }

    public ValueTask<TransportConsumerConformanceSession> CreateLaneSessionAsync(
        MessageLane lane,
        string exchangeName,
        string destination,
        string group,
        CancellationToken cancellationToken
    )
    {
        return _CreateConformanceSessionAsync(
            lane,
            destination,
            group,
            exchangeName,
            createReplacement: true,
            failEnvelopeBuild: false,
            cancellationToken
        );
    }

    /// <summary>Opens a session whose consumer the production factory builds from <paramref name="endpoint"/>.</summary>
    public ValueTask<TransportConsumerConformanceSession> CreateEndpointSessionAsync(
        TransportConformanceEndpoint endpoint,
        string exchangeName,
        CancellationToken cancellationToken
    )
    {
        return _CreateConformanceSessionAsync(
            endpoint.Lane,
            endpoint.LogicalName,
            endpoint.SubscriptionName,
            exchangeName,
            createReplacement: false,
            failEnvelopeBuild: false,
            cancellationToken,
            endpoint.ToRequest()
        );
    }

    public ValueTask<TransportConsumerConformanceSession> CreateMalformedSessionAsync(
        string exchangeName,
        string destination,
        string group,
        CancellationToken cancellationToken
    )
    {
        return _CreateConformanceSessionAsync(
            MessageLane.Queue,
            destination,
            group,
            exchangeName,
            createReplacement: true,
            failEnvelopeBuild: true,
            cancellationToken
        );
    }

    /// <summary>
    /// Opens a queue session on the RabbitMQ at <paramref name="hostName"/>:<paramref name="port"/>, for a test that runs
    /// its own broker or reaches the collection's through a proxy. A broker of the test's own keeps its default
    /// <paramref name="virtualHost"/>.
    /// </summary>
    public static ValueTask<TransportConsumerConformanceSession> CreateConformanceSessionAsync(
        string hostName,
        int port,
        CancellationToken cancellationToken,
        string virtualHost = "/"
    )
    {
        return _CreateConformanceSessionAsync(
            hostName,
            port,
            virtualHost,
            MessageLane.Queue,
            destination: null,
            group: null,
            exchangeName: null,
            createReplacement: false,
            failEnvelopeBuild: false,
            cancellationToken
        );
    }

    private ValueTask<TransportConsumerConformanceSession> _CreateConformanceSessionAsync(
        MessageLane lane,
        string? destination,
        string? group,
        string? exchangeName,
        bool createReplacement,
        bool failEnvelopeBuild,
        CancellationToken cancellationToken,
        ConsumerClientRequest? request = null,
        TransportConformanceSessionOptions? options = null
    )
    {
        return _CreateConformanceSessionAsync(
            HostName,
            Port,
            VirtualHost,
            lane,
            destination,
            group,
            exchangeName,
            createReplacement,
            failEnvelopeBuild,
            cancellationToken,
            request,
            options
        );
    }

    private static async ValueTask<TransportConsumerConformanceSession> _CreateConformanceSessionAsync(
        string hostName,
        int port,
        string virtualHost,
        MessageLane lane,
        string? destination,
        string? group,
        string? exchangeName,
        bool createReplacement,
        bool failEnvelopeBuild,
        CancellationToken cancellationToken,
        ConsumerClientRequest? request = null,
        TransportConformanceSessionOptions? options = null
    )
    {
        options ??= new TransportConformanceSessionOptions();
        destination ??= $"conf-{Guid.NewGuid():N}";
        group ??= $"group-{Guid.NewGuid():N}";
        var services = new ServiceCollection().BuildServiceProvider();
        var messagingOptions = Options.Create(new MessagingOptions { Version = "v1" });
        var rabbitOptions = Options.Create(
            new RabbitMqMessagingOptions
            {
                HostName = hostName,
                Port = port,
                VirtualHost = virtualHost,
                UserName = RabbitMqBuilder.DefaultUsername,
                Password = RabbitMqBuilder.DefaultPassword,
                ExchangeName = exchangeName ?? $"conf-{Guid.NewGuid():N}",
            }
        );
        if (failEnvelopeBuild)
        {
            rabbitOptions.Value.CustomHeadersBuilder = static (_, _) =>
                [new KeyValuePair<string, string>(Headless.Messaging.Headers.MessageId, string.Empty)];
        }

        _Apply(options, rabbitOptions.Value);

        var pool = new ConnectionChannelPool(
            NullLogger<ConnectionChannelPool>.Instance,
            messagingOptions,
            rabbitOptions
        );
        var producer = new RabbitMqTransport(NullLogger<RabbitMqTransport>.Instance, pool, lane);
        IConsumerClient? consumer = null;

        try
        {
            // A session stands in for a deployed host: the shared exchanges exist before any publish checks them.
            await new RabbitMqTopologyProvisioner(pool, rabbitOptions).ProvisionAsync(
                MessagingTopology.Empty,
                cancellationToken
            );

            consumer = request is null
                ? new RabbitMqConsumerClient(
                    group,
                    options.Concurrency,
                    pool,
                    rabbitOptions,
                    services,
                    provisionsTopology: true,
                    lane: _ToMessageLane(lane)
                )
                : await new RabbitMqConsumerClientFactory(rabbitOptions, pool, services).CreateAsync(
                    // These sessions stand in for a deployed host and its topology at once, so the client creates it.
                    request with
                    {
                        ProvisionsTopology = true,
                    },
                    cancellationToken
                );
            await consumer.SubscribeAsync([destination], cancellationToken);

            return new TransportConsumerConformanceSession(
                destination,
                producer,
                consumer,
                TimeSpan.FromMilliseconds(1_500),
                async () =>
                {
                    await pool.DisposeAsync();
                    await services.DisposeAsync();
                },
                createReplacementSession: createReplacement
                    ? replacementToken =>
                        _CreateConformanceSessionAsync(
                            hostName,
                            port,
                            virtualHost,
                            lane,
                            destination,
                            group,
                            rabbitOptions.Value.ExchangeName,
                            createReplacement: false,
                            failEnvelopeBuild,
                            replacementToken,
                            options: options
                        )
                    : null
            );
        }
        catch
        {
            if (consumer is not null)
            {
                await consumer.DisposeAsync();
            }

            await pool.DisposeAsync();
            await services.DisposeAsync();
            throw;
        }
    }

    /// <summary>Maps what a conformance scenario asks of a session onto the RabbitMQ options that provide it.</summary>
    private static void _Apply(TransportConformanceSessionOptions options, RabbitMqMessagingOptions rabbitOptions)
    {
        if (options.HeaderBuilder is { } headerBuilder)
        {
            rabbitOptions.CustomHeadersBuilder = (delivery, _) =>
            {
                headerBuilder(delivery.BasicProperties.MessageId);
                return [];
            };
        }

        var queueArguments = rabbitOptions.QueueArguments;
        queueArguments.EnableDeadLettering = options.DeadLettering;

        if (options.DeliveryLimit is { } deliveryLimit)
        {
            // Only a quorum queue counts deliveries. Its limit counts the deliveries that came back, so the one that
            // finally gives up is not part of it.
            queueArguments.QueueType = "quorum";
            queueArguments.DeliveryLimit = deliveryLimit - 1;
        }

        if (options.TimeToLive is { } timeToLive)
        {
            queueArguments.MessageTTL = (int)timeToLive.TotalMilliseconds;
        }
    }

    /// <summary>
    /// Takes every message the dead-letter queue of <paramref name="session"/> holds, as an operator draining it would,
    /// and returns their message ids.
    /// </summary>
    public async ValueTask<IReadOnlyList<string>> TakeDeadLetteredMessageIdsAsync(
        TransportConsumerConformanceSession session,
        CancellationToken cancellationToken
    )
    {
        var queueName = ((RabbitMqConsumerClient)session.Consumer).QueueNames.Should().ContainSingle().Subject;
        var connection = await GetConnectionAsync();
        await using var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
        var taken = new List<string>();

        while (
            await channel.BasicGetAsync(
                RabbitMqPhysicalAddress.DeadLetterQueue(queueName),
                autoAck: true,
                cancellationToken
            )
                is { } deadLettered
        )
        {
            taken.Add(deadLettered.BasicProperties.MessageId ?? string.Empty);
        }

        return taken;
    }

    private static MessageLane _ToMessageLane(MessageLane lane) =>
        lane switch
        {
            MessageLane.Bus => MessageLane.Bus,
            MessageLane.Queue => MessageLane.Queue,
            _ => throw new ArgumentOutOfRangeException(nameof(lane), lane, null),
        };

    protected override async ValueTask DisposeAsyncCore()
    {
        if (_connection is not null)
        {
            await _connection.DisposeAsync();
            _connection = null;
        }

        await base.DisposeAsyncCore();
    }
}

/// <summary>A queue as <c>rabbitmqctl list_queues</c> reports it.</summary>
public sealed record RabbitMqBrokerQueue(string Name, bool Durable, bool Exclusive);

/// <summary>The network-fault suite, on a virtual host of its own.</summary>
[CollectionDefinition]
public sealed class RabbitMqConformanceCollection : ICollectionFixture<RabbitMqFixture>;

/// <summary>
/// The consumer cancel-recovery suite, on a virtual host of its own: each of its scenarios waits out a transport-check
/// interval, which no other suite needs to wait behind.
/// </summary>
[CollectionDefinition]
public sealed class RabbitMqCancelRecoveryCollection : ICollectionFixture<RabbitMqFixture>;

/// <summary>The topology, broker-fault, and request/reply suites, on a virtual host of their own.</summary>
[CollectionDefinition]
public sealed class RabbitMqTopologyCollection : ICollectionFixture<RabbitMqFixture>;
