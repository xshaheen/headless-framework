// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Amazon.Runtime;
using Amazon.SimpleNotificationService.Model;
using Amazon.SQS;
using Amazon.SQS.Model;
using Headless.Messaging;
using Headless.Messaging.Aws;
using Headless.Messaging.Persistence;
using Headless.Primitives;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Tests.Helpers;
using Message = Amazon.SQS.Model.Message;

namespace Tests;

/// <summary>
/// A message a non-.NET producer sends with the plain AWS SDK, with no Headless header bag, reaches a consumer whose
/// contract accepts raw payloads.
/// </summary>
[Collection<LocalStackTestFixture>]
public sealed class AmazonSqsRawPayloadTests(LocalStackTestFixture fixture) : TestBase
{
    private static readonly TimeSpan _Wait = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan _Poll = TimeSpan.FromMilliseconds(100);

    [Fact]
    public async Task should_consume_a_headerless_queue_message_once_across_a_redelivery_and_poison_a_malformed_body()
    {
        // given
        var name = $"raw-{Guid.NewGuid():N}";
        using var sqs = AwsClientFactory.CreateSqsClient(_Options());
        var queueUrl = (
            await sqs.CreateQueueAsync(
                AwsPhysicalAddress.QueueDestination("", name).ToSqsCreateQueueRequest(),
                AbortToken
            )
        ).QueueUrl;
        var receives = new ConcurrentQueue<string>();
        await using var provider = await _StartHostAsync(
            messaging =>
            {
                messaging
                    .Message(SignalTopic.FromRuntimeName<RawProbe>(name), MessageLanes.Queue)
                    .OnQueue(queue => queue.RawPayload());
                messaging.AddModule<QueueProbeModule>();
            },
            message =>
            {
                receives.Enqueue(message.MessageId);

                // The core deletes a message once its inbox holds it, so force redelivery on the first receive and
                // wait until the consumer has received it a second time.
                if (receives.Count == 1)
                {
                    _ForceRedeliveryAsync(sqs, queueUrl, message.ReceiptHandle).GetAwaiter().GetResult();
                }
            }
        );
        var consumer = provider.GetRequiredService<RawProbeConsumer>();

        // when: a foreign producer sends a JSON body with no message attributes
        var sent = await _SendRawAsync(sqs, queueUrl, """{"value":"from-python"}""");
        await consumer.WaitForDeliveriesAsync(1, AbortToken);

        // then: the handler sees the message under the id SQS assigned at send
        var delivery = consumer.Deliveries.First();
        delivery.Value.Should().Be("from-python");
        delivery.MessageId.Should().Be($"sqs:{sent.MessageId}");

        // then: the redelivery reached the core under the same SQS id, and the inbox did not run the handler again
        await _WaitUntilAsync(() =>
            receives.Where(id => string.Equals(id, sent.MessageId, StringComparison.Ordinal)).Take(3).Count() == 2
        );
        await _WaitUntilAsync(async () => await _PendingAsync(sqs, queueUrl) == 0);

        // The redelivery was received before this send, so a handler run it caused would land ahead of the sentinel.
        await _SendRawAsync(sqs, queueUrl, """{"value":"sentinel-after-redelivery"}""");
        await consumer.WaitForDeliveriesAsync(2, AbortToken);
        consumer.Deliveries.Select(d => d.Value).Should().Equal("from-python", "sentinel-after-redelivery");

        // when: a foreign producer sends a body that is not JSON
        await _SendRawAsync(sqs, queueUrl, "not-json");

        // then: it is stored as poisoned, deleted, and never handled
        var storage = provider.GetRequiredService<IDataStorage>();
        await _WaitUntilAsync(async () => await _CountFailedAsync(storage, name) == 1);
        await _WaitUntilAsync(async () => await _PendingAsync(sqs, queueUrl) == 0);
        await _SendRawAsync(sqs, queueUrl, """{"value":"sentinel-after-poison"}""");
        await consumer.WaitForDeliveriesAsync(3, AbortToken);
        consumer
            .Deliveries.Select(d => d.Value)
            .Should()
            .Equal("from-python", "sentinel-after-redelivery", "sentinel-after-poison");
        (await _CountFailedAsync(storage, name)).Should().Be(1);
    }

    [Fact]
    public async Task should_consume_a_headerless_sns_message_when_the_identity_queue_carries_only_the_raw_contract()
    {
        // given
        var name = $"raw-bus-{Guid.NewGuid():N}";
        await using var provider = await _StartHostAsync(
            messaging =>
            {
                messaging
                    .Message(SignalTopic.FromRuntimeName<RawProbe>(name), MessageLanes.Bus)
                    .OnBus(bus => bus.RawPayload());
                messaging.AddModule<BusProbeModule>();
            },
            onReceive: null
        );
        var consumer = provider.GetRequiredService<RawProbeConsumer>();
        using var sns = AwsClientFactory.CreateSnsClient(_Options());
        var topicArn = (
            await sns.CreateTopicAsync(AwsPhysicalAddress.BusTopic("", name).ToSnsCreateTopicRequest(), AbortToken)
        ).TopicArn;

        // when: a foreign producer publishes to the topic with no message attributes
        await sns.PublishAsync(
            new PublishRequest { TopicArn = topicArn, Message = """{"value":"from-node"}""" },
            AbortToken
        );
        await consumer.WaitForDeliveriesAsync(1, AbortToken);

        // then
        var delivery = consumer.Deliveries.Single();
        delivery.Value.Should().Be("from-node");
        delivery.MessageId.Should().StartWith("sqs:");
    }

    private async Task<ServiceProvider> _StartHostAsync(
        Action<MessagingContributionBuilder> configureMessaging,
        Action<Message>? onReceive
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<RawProbeConsumer>();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseAws(options =>
            {
                _Configure(options);
                options.CustomHeadersBuilder = (message, _) =>
                {
                    onReceive?.Invoke(message);
                    return [];
                };
            });
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
            setup.Options.JsonSerializerOptions.PropertyNameCaseInsensitive = true;
        });
        services.ConfigureMessaging(configureMessaging);

        var provider = services.BuildServiceProvider();
        await provider.SetupResourcesAndBootstrapAsync(AbortToken);
        return provider;
    }

    private AmazonSqsMessagingOptions _Options()
    {
        var options = new AmazonSqsMessagingOptions { Region = "us-east-1" };
        _Configure(options);
        return options;
    }

    private void _Configure(AmazonSqsMessagingOptions options)
    {
        options.Region = "us-east-1";
        options.SnsServiceUrl = fixture.ConnectionString;
        options.SqsServiceUrl = fixture.ConnectionString;
        options.Credentials = new BasicAWSCredentials("test", "test");
        options.ReceiveWaitTime = TimeSpan.FromSeconds(1);
    }

    private static Task<SendMessageResponse> _SendRawAsync(IAmazonSQS sqs, string queueUrl, string body) =>
        sqs.SendMessageAsync(new SendMessageRequest { QueueUrl = queueUrl, MessageBody = body }, AbortToken);

    private static async Task _ForceRedeliveryAsync(IAmazonSQS sqs, string queueUrl, string receiptHandle)
    {
        await sqs.ChangeMessageVisibilityAsync(queueUrl, receiptHandle, 0, AbortToken);
        await _WaitUntilAsync(async () => await _AttributeSumAsync(sqs, queueUrl, "ApproximateNumberOfMessages") == 0);
    }

    private static Task _WaitUntilAsync(Func<bool> condition) =>
        Eventually.UntilAsync(condition, _Wait, _Poll, cancellationToken: AbortToken);

    private static Task _WaitUntilAsync(Func<Task<bool>> condition) =>
        Eventually.UntilAsync(_ => condition(), _Wait, _Poll, cancellationToken: AbortToken);

    private static Task<int> _PendingAsync(IAmazonSQS sqs, string queueUrl) =>
        _AttributeSumAsync(sqs, queueUrl, "ApproximateNumberOfMessages", "ApproximateNumberOfMessagesNotVisible");

    private static async Task<int> _AttributeSumAsync(IAmazonSQS sqs, string queueUrl, params string[] attributes)
    {
        var response = await sqs.GetQueueAttributesAsync(queueUrl, [.. attributes], AbortToken);
        return attributes.Sum(a => int.Parse(response.Attributes[a], CultureInfo.InvariantCulture));
    }

    private static async Task<long> _CountFailedAsync(IDataStorage storage, string name)
    {
        var page = await storage
            .GetMonitoringApi()
            .GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = MessageType.Subscribe,
                    Name = name,
                    StatusName = StatusName.Failed,
                    CurrentPage = 0,
                    PageSize = 10,
                },
                AbortToken
            );

        return page.TotalItems;
    }

    public sealed record RawProbe(string Value);

    public sealed record ProbeDelivery(string Value, string MessageId);

    public sealed class RawProbeConsumer : IConsume<RawProbe>
    {
        private readonly ConcurrentQueue<ProbeDelivery> _deliveries = new();
        private readonly ChangeSignal _changed = new();

        public IReadOnlyCollection<ProbeDelivery> Deliveries => _deliveries;

        public async Task WaitForDeliveriesAsync(int count, CancellationToken cancellationToken)
        {
            var reached = await _changed.WaitUntilAsync(() => _deliveries.Count >= count, _Wait, cancellationToken);
            reached.Should().BeTrue("the handler should have run {0} time(s)", count);
        }

        public ValueTask<Result> ConsumeAsync(ConsumeContext<RawProbe> context, CancellationToken cancellationToken)
        {
            _deliveries.Enqueue(new ProbeDelivery(context.Message.Value, context.MessageId));
            _changed.Notify();
            return ValueTask.FromResult(Result.Success);
        }
    }

    public sealed class QueueProbeModule : IMessagingModule
    {
        public static void Register(MessagingCatalogBuilder catalog) =>
            catalog.AddQueueConsumer<RawProbeConsumer, RawProbe>(
                "tests.aws.raw-queue-probe",
                TestConsumerDispatch.FromServices<RawProbeConsumer, RawProbe>()
            );
    }

    public sealed class BusProbeModule : IMessagingModule
    {
        public static void Register(MessagingCatalogBuilder catalog) =>
            catalog.AddBusConsumer<RawProbeConsumer, RawProbe>(
                "tests.aws.raw-bus-probe",
                everyInstance: false,
                TestConsumerDispatch.FromServices<RawProbeConsumer, RawProbe>()
            );
    }
}
