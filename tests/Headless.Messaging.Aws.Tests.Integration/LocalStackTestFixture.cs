// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon.Runtime;
using Amazon.SQS.Model;
using Headless.Checks;
using Headless.Messaging;
using Headless.Messaging.Aws;
using Headless.Testing.Testcontainers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tests.Helpers;

namespace Tests;

/// <summary>
/// A LocalStack for the SQS and SNS suites, and the collection that holds them. Every instance of this fixture starts a
/// LocalStack of its own, so the suites stay in this one collection, where they share one account's queues and topics
/// and run one at a time: a second collection would start a second LocalStack. The collection runs beside
/// <see cref="AwsFaultCollection"/> and <see cref="AwsConnectivityCollection"/>, whose tests never reach this
/// LocalStack.
/// </summary>
[UsedImplicitly]
[CollectionDefinition]
public sealed class LocalStackTestFixture : HeadlessLocalStackFixture, ICollectionFixture<LocalStackTestFixture>
{
    private static readonly IServiceProvider _NoServices = new ServiceCollection().BuildServiceProvider();

    /// <summary>Gets the LocalStack connection string (service URL).</summary>
    public string ConnectionString => Container.GetConnectionString();

    public ValueTask<TransportConsumerConformanceSession> CreateConformanceSessionAsync(
        CancellationToken cancellationToken,
        string? destination = null,
        string? group = null,
        bool ownsQueue = true,
        TransportConformanceSessionOptions? options = null
    )
    {
        return _CreateConformanceSessionAsync(
            MessageLane.Queue,
            destination,
            group,
            ownsQueue,
            createReplacement: ownsQueue,
            cancellationToken,
            options
        );
    }

    public ValueTask<TransportConsumerConformanceSession> CreateBusSessionAsync(
        string destination,
        string group,
        CancellationToken cancellationToken,
        bool ownsQueue = true
    )
    {
        return _CreateConformanceSessionAsync(
            MessageLane.Bus,
            destination,
            group,
            ownsQueue,
            createReplacement: false,
            cancellationToken
        );
    }

    /// <summary>
    /// Opens a queue session on the LocalStack at <paramref name="serviceUrl"/>, for a test that runs its own LocalStack
    /// rather than the collection's.
    /// </summary>
    public static ValueTask<TransportConsumerConformanceSession> CreateConformanceSessionAsync(
        string serviceUrl,
        CancellationToken cancellationToken
    )
    {
        return _CreateConformanceSessionAsync(
            serviceUrl,
            MessageLane.Queue,
            destination: null,
            group: null,
            ownsQueue: true,
            createReplacement: false,
            cancellationToken
        );
    }

    private ValueTask<TransportConsumerConformanceSession> _CreateConformanceSessionAsync(
        MessageLane lane,
        string? destination,
        string? group,
        bool ownsQueue,
        bool createReplacement,
        CancellationToken cancellationToken,
        TransportConformanceSessionOptions? options = null
    )
    {
        return _CreateConformanceSessionAsync(
            ConnectionString,
            lane,
            destination,
            group,
            ownsQueue,
            createReplacement,
            cancellationToken,
            options
        );
    }

    private static async ValueTask<TransportConsumerConformanceSession> _CreateConformanceSessionAsync(
        string serviceUrl,
        MessageLane lane,
        string? destination,
        string? group,
        bool ownsQueue,
        bool createReplacement,
        CancellationToken cancellationToken,
        TransportConformanceSessionOptions? sessionOptions = null
    )
    {
        sessionOptions ??= new TransportConformanceSessionOptions();

        // Only a FIFO queue orders by key, and SQS makes one of a name that ends in ".fifo".
        var suffix = sessionOptions.RoutingAffinity ? ".fifo" : string.Empty;
        destination ??= $"conf-{Guid.NewGuid():N}{suffix}";
        group ??= $"group-{Guid.NewGuid():N}{suffix}";
        var options = Options.Create(
            new AmazonSqsMessagingOptions
            {
                Region = "us-east-1",
                SnsServiceUrl = serviceUrl,
                SqsServiceUrl = serviceUrl,
                Credentials = new BasicAWSCredentials("test", "test"),
                // Every receive sets the visibility, so it overrides the queue attribute below; both keep redelivery
                // conformance fast.
                VisibilityTimeout = TimeSpan.FromSeconds(2),
            }
        );

        if (sessionOptions.HeaderBuilder is { } headerBuilder)
        {
            options.Value.CustomHeadersBuilder = (message, _) =>
            {
                headerBuilder(SqsHeaderCodec.Decode(message.MessageAttributes).GetValueOrDefault(Headers.MessageId));
                return [];
            };
        }

        ITransport producer = lane switch
        {
            MessageLane.Bus => new AmazonSnsBusTransport(NullLogger<AmazonSnsBusTransport>.Instance, options),
            MessageLane.Queue => new AmazonSqsQueueTransport(NullLogger<AmazonSqsQueueTransport>.Instance, options),
            _ => throw new ArgumentOutOfRangeException(nameof(lane), lane, null),
        };
        var clientLog = new List<(LogLevel Level, EventId EventId, string Message)>();
        var loggerFactory = LoggerFactory.Create(logging =>
            logging.AddProvider(new CapturingLoggerProvider(clientLog))
        );
        var consumer = new AmazonSqsConsumerClient(
            group,
            sessionOptions.Concurrency,
            options,
            loggerFactory.CreateLogger<AmazonSqsConsumerClient>(),
            lane switch
            {
                MessageLane.Bus => MessageLane.Bus,
                MessageLane.Queue => MessageLane.Queue,
                _ => throw new ArgumentOutOfRangeException(nameof(lane), lane, null),
            },
            // The custom headers builder receives the service provider, and the client refuses to call it without one.
            serviceProvider: _NoServices,
            // These sessions stand in for a deployed host and its topology at once, so the client creates it.
            provisionsTopology: true
        );
        var cleanupClient = AwsClientFactory.CreateSqsClient(options.Value);

        try
        {
            var brokerDestinations = await consumer.FetchMessageNamesAsync([destination], cancellationToken);
            await consumer.SubscribeAsync(brokerDestinations, cancellationToken);
            var queueUrl =
                lane == MessageLane.Queue
                    ? brokerDestinations.Single()
                    : (
                        await cleanupClient.GetQueueUrlAsync(
                            AwsPhysicalAddress.BusSubscriptionQueue("", group),
                            cancellationToken
                        )
                    ).QueueUrl;
            string? deadLetterQueueUrl = null;
            if (ownsQueue)
            {
                var attributes = new Dictionary<string, string>(StringComparer.Ordinal) { ["VisibilityTimeout"] = "2" };

                // SQS gives up on a message only through a redrive policy: past maxReceiveCount receives it moves the
                // message to the dead-letter queue.
                if (sessionOptions.DeliveryLimit is { } deliveryLimit)
                {
                    Ensure.False(sessionOptions.RoutingAffinity, "A FIFO queue's dead-letter queue must be FIFO too.");
                    deadLetterQueueUrl = (
                        await cleanupClient.CreateQueueAsync(_DeadLetterQueueName(destination), cancellationToken)
                    ).QueueUrl;
                    var deadLetterQueueArn = (
                        await cleanupClient.GetQueueAttributesAsync(deadLetterQueueUrl, ["QueueArn"], cancellationToken)
                    ).QueueARN;
                    attributes["RedrivePolicy"] = JsonSerializer.Serialize(
                        new { deadLetterTargetArn = deadLetterQueueArn, maxReceiveCount = deliveryLimit }
                    );
                }

                await cleanupClient.SetQueueAttributesAsync(queueUrl, attributes, cancellationToken);
            }

            return new TransportConsumerConformanceSession(
                destination,
                producer,
                consumer,
                TimeSpan.FromSeconds(5),
                async () =>
                {
                    try
                    {
                        if (ownsQueue)
                        {
                            await cleanupClient.DeleteQueueAsync(queueUrl, CancellationToken.None);
                        }

                        if (deadLetterQueueUrl is not null)
                        {
                            await cleanupClient.DeleteQueueAsync(deadLetterQueueUrl, CancellationToken.None);
                        }
                    }
                    finally
                    {
                        cleanupClient.Dispose();
                        loggerFactory.Dispose();
                    }
                },
                createReplacementSession: createReplacement
                    ? replacementToken =>
                        _CreateConformanceSessionAsync(
                            serviceUrl,
                            lane,
                            destination,
                            group,
                            ownsQueue: false,
                            createReplacement: false,
                            replacementToken,
                            sessionOptions
                        )
                    : null,
                clientLog: clientLog
            );
        }
        catch
        {
            await consumer.DisposeAsync();
            await producer.DisposeAsync();
            cleanupClient.Dispose();
            loggerFactory.Dispose();
            throw;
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
        using var client = AwsClientFactory.CreateSqsClient(
            new AmazonSqsMessagingOptions
            {
                Region = "us-east-1",
                SnsServiceUrl = ConnectionString,
                SqsServiceUrl = ConnectionString,
                Credentials = new BasicAWSCredentials("test", "test"),
            }
        );
        var queueUrl = (
            await client.GetQueueUrlAsync(_DeadLetterQueueName(session.Destination), cancellationToken)
        ).QueueUrl;
        var taken = new List<string>();

        while (true)
        {
            var response = await client.ReceiveMessageAsync(
                new ReceiveMessageRequest(queueUrl)
                {
                    MaxNumberOfMessages = 10,
                    MessageAttributeNames = ["All"],
                    WaitTimeSeconds = 0,
                },
                cancellationToken
            );
            if (response.Messages is not { Count: > 0 } messages)
            {
                return taken;
            }

            foreach (var message in messages)
            {
                taken.Add(
                    SqsHeaderCodec.Decode(message.MessageAttributes).GetValueOrDefault(Headers.MessageId)
                        ?? string.Empty
                );
                await client.DeleteMessageAsync(queueUrl, message.ReceiptHandle, cancellationToken);
            }
        }
    }

    private static string _DeadLetterQueueName(string destination) => destination + "-dlq";
}

/// <summary>
/// The fault suites, on a LocalStack of their own. Each of their tests waits out a cut link or a restarted LocalStack
/// and the recovery after it, which no suite of the main collection has to queue behind once the two collections hold
/// separate ones.
/// </summary>
[CollectionDefinition("AwsFault")]
public sealed class AwsFaultCollection : ICollectionFixture<LocalStackTestFixture>;
