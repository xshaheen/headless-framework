// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;
using Headless.Messaging;
using Headless.Testing.Testcontainers;
using Testcontainers.LocalStack;

namespace Tests;

[Collection("AwsConnectivity")]
public sealed class AmazonSqsTransportConnectivityTests : TransportConnectivityTestsBase
{
    private readonly FixedPortLocalStackFixture _broker = new();
    private List<string> _queueNames = [];

    protected override MessageLane ProbeLane => MessageLane.Queue;

    protected override ValueTask StartBrokerAsync(CancellationToken cancellationToken)
    {
        return _broker.StartAsync();
    }

    protected override void ConfigureTransport(MessagingSetupBuilder setup)
    {
        setup.UseAws(options =>
        {
            options.Region = "us-east-1";
            options.SqsServiceUrl = _broker.ConnectionString;
            options.SnsServiceUrl = _broker.ConnectionString;
            options.Credentials = new BasicAWSCredentials("test", "test");
        });
    }

    protected override async Task InterruptBrokerAsync(CancellationToken cancellationToken)
    {
        // LocalStack keeps its queues in memory, so the ones the host created are noted to bring them back on restore,
        // as a real SQS outage would leave them.
        using var sqs = _CreateSqsClient();
        var queues = await sqs.ListQueuesAsync(new ListQueuesRequest(), cancellationToken);
        _queueNames =
        [
            .. (queues.QueueUrls ?? []).Select(static url =>
                url[(url.LastIndexOf('/', StringComparison.Ordinal) + 1)..]
            ),
        ];
        _queueNames.Should().NotBeEmpty("the host created its queue before the outage");

        await _broker.Container.StopAsync(cancellationToken);
    }

    protected override Task RestoreBrokerAsync(CancellationToken cancellationToken)
    {
        return _broker.StartRestoringQueuesAsync(_queueNames, cancellationToken);
    }

    protected override ValueTask StopBrokerAsync()
    {
        return ((IAsyncDisposable)_broker).DisposeAsync();
    }

    private AmazonSQSClient _CreateSqsClient()
    {
        return new AmazonSQSClient(
            new BasicAWSCredentials("test", "test"),
            new AmazonSQSConfig { ServiceURL = _broker.ConnectionString, AuthenticationRegion = "us-east-1" }
        );
    }
}

/// <summary>
/// The outage suite. Its test stops and starts a LocalStack it started for itself, so nothing it does reaches the
/// LocalStack of <see cref="LocalStackTestFixture"/> and the two collections run beside each other.
/// </summary>
[CollectionDefinition("AwsConnectivity")]
public sealed class AwsConnectivityCollection;

/// <summary>
/// A LocalStack of its own behind a <see cref="BrokerPortForwarder"/>, so a stop and start brings it back at the address
/// the host uses; Docker publishes it on a new random port on every start.
/// </summary>
internal sealed class FixedPortLocalStackFixture : HeadlessLocalStackFixture
{
    private readonly BrokerPortForwarder _forwarder;

    public FixedPortLocalStackFixture()
    {
        _forwarder = new BrokerPortForwarder(() => Container, LocalStackBuilder.LocalStackPort);
    }

    public string ConnectionString => $"http://{_forwarder.Address}";

    public ValueTask StartAsync()
    {
        return InitializeAsync();
    }

    /// <summary>
    /// Starts the stopped container and creates <paramref name="queueNames"/> again before any client reaches it, as a
    /// real SQS outage would leave them. LocalStack keeps its queues in memory, and a client that received before they
    /// came back would find its queue deleted, which ends its listening.
    /// </summary>
    public async Task StartRestoringQueuesAsync(
        IReadOnlyCollection<string> queueNames,
        CancellationToken cancellationToken
    )
    {
        _forwarder.RefusesConnections = true;

        try
        {
            await PortCheck.StartAsync(Container, cancellationToken);

            using var sqs = new AmazonSQSClient(
                new BasicAWSCredentials("test", "test"),
                new AmazonSQSConfig { ServiceURL = Container.GetConnectionString(), AuthenticationRegion = "us-east-1" }
            );

            foreach (var queueName in queueNames)
            {
                await sqs.CreateQueueAsync(queueName, cancellationToken);
            }
        }
        finally
        {
            _forwarder.RefusesConnections = false;
        }
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        try
        {
            await base.DisposeAsyncCore();
        }
        finally
        {
            await _forwarder.DisposeAsync();
        }
    }
}
