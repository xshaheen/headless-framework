// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Reflection;
using Amazon.SimpleNotificationService;
using Amazon.SimpleNotificationService.Model;
using Headless.Messaging;
using Headless.Messaging.Aws;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class AmazonSnsBusTransportTests : TestBase
{
    private const string _ArnPrefix = "arn:aws:sns:us-east-1:123456789:";

    private readonly IAmazonSimpleNotificationService _sns = Substitute.For<IAmazonSimpleNotificationService>();

    private static IOptions<AmazonSqsMessagingOptions> _CreateOptions()
    {
        return Options.Create(
            new AmazonSqsMessagingOptions
            {
                Region = Amazon.RegionEndpoint.USEast1,
                SqsServiceUrl = "http://localhost:4566",
                SnsServiceUrl = "http://localhost:4566",
            }
        );
    }

    private AmazonSnsBusTransport _CreateTransport(
        IOptions<AmazonSqsMessagingOptions>? options = null,
        bool seedTopicCache = true,
        bool stubPublishSuccess = true,
        params string[] cachedTopicNames
    )
    {
        if (stubPublishSuccess)
        {
            _sns.PublishAsync((PublishRequest)null!, AbortToken)
                .ReturnsForAnyArgs(new PublishResponse { MessageId = "msg-123" });
        }

        var transport = new AmazonSnsBusTransport(
            Substitute.For<ILogger<AmazonSnsBusTransport>>(),
            options ?? _CreateOptions()
        );
        _SetField(transport, "_snsClient", _sns);

        if (seedTopicCache)
        {
            var topicMap = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
            foreach (var topic in cachedTopicNames)
            {
                topicMap[topic] = $"{_ArnPrefix}{topic}";
            }

            // Also sets _topicArnMaps to prevent _FetchExistingTopicArns from overwriting the mock.
            _SetField(transport, "_topicArnMaps", topicMap);
        }

        return transport;
    }

    private static TransportMessage _CreateMessage(
        string name,
        string? body = "test",
        params (string Key, string? Value)[] extraHeaders
    )
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal) { [Headers.MessageName] = name };
        foreach (var (key, value) in extraHeaders)
        {
            headers[key] = value;
        }

        return new TransportMessage(headers, body is null ? ReadOnlyMemory<byte>.Empty : Encoding.UTF8.GetBytes(body));
    }

    private static Dictionary<string, string?> _PublishedHeaders(IAmazonSimpleNotificationService snsClient)
    {
        var request = (PublishRequest)
            snsClient
                .ReceivedCalls()
                .Single(call =>
                    string.Equals(
                        call.GetMethodInfo().Name,
                        nameof(IAmazonSimpleNotificationService.PublishAsync),
                        StringComparison.Ordinal
                    )
                )
                .GetArguments()[0]!;

        request.MessageAttributes.Should().ContainSingle().Which.Key.Should().Be(SqsHeaderCodec.AttributeName);
        var bag = request.MessageAttributes[SqsHeaderCodec.AttributeName];
        bag.DataType.Should().Be("String");

        return JsonSerializer.Deserialize<Dictionary<string, string?>>(bag.StringValue)!;
    }

    private static void _SetField(AmazonSnsBusTransport transport, string name, object value)
    {
        typeof(AmazonSnsBusTransport)
            .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)!
            .SetValue(transport, value);
    }

    [Fact]
    public async Task should_return_failed_result_without_sending_when_sending_after_dispose()
    {
        var transport = _CreateTransport(stubPublishSuccess: false, cachedTopicNames: ["bus-orders"]);
        await transport.DisposeAsync();

        var result = await transport.SendAsync(
            _CreateMessage("orders", "payload", (Headers.MessageId, "message-1")),
            AbortToken
        );

        result.Succeeded.Should().BeFalse();
        result.Exception.Should().BeOfType<ObjectDisposedException>();
        await _sns.DidNotReceiveWithAnyArgs().PublishAsync((PublishRequest)null!, AbortToken);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("order-42")]
    public async Task should_map_typed_affinity_to_native_sns_fifo_group(string? raw)
    {
        await using var transport = _CreateTransport(cachedTopicNames: ["bus-orders.fifo"]);
        (string Key, string? Value)[] extraHeaders = raw is not null
            ?
            [
                (Headers.MessageId, "message-1"),
                (Headers.RoutingAffinityKey, "order-42"),
                (AwsMessagingHeaders.MessageGroupId, raw),
            ]
            : [(Headers.MessageId, "message-1"), (Headers.RoutingAffinityKey, "order-42")];

        var result = await transport.SendAsync(_CreateMessage("orders.fifo", "payload", extraHeaders), AbortToken);

        result.Succeeded.Should().BeTrue();
        await _sns.Received(1)
            .PublishAsync(
                Arg.Is<PublishRequest>(r => string.Equals(r.MessageGroupId, "order-42", StringComparison.Ordinal)),
                AbortToken
            );
    }

    [Theory]
    [InlineData("us-east-1", "http://localhost:4566", "localhost:4566")]
    [InlineData("us-east-1", null, "sns.us-east-1.amazonaws.com")]
    [InlineData("cn-north-1", null, "sns.cn-north-1.amazonaws.com.cn")]
    public async Task should_resolve_broker_address_from_service_url_or_region(
        string regionSystemName,
        string? serviceUrl,
        string expectedEndpoint
    )
    {
        var options = Options.Create(
            new AmazonSqsMessagingOptions
            {
                Region = Amazon.RegionEndpoint.GetBySystemName(regionSystemName),
                SqsServiceUrl = serviceUrl,
                SnsServiceUrl = serviceUrl,
            }
        );
        await using var transport = new AmazonSnsBusTransport(
            Substitute.For<ILogger<AmazonSnsBusTransport>>(),
            options
        );

        transport.BrokerAddress.Name.Should().Be("aws.sns");
        transport.BrokerAddress.Endpoint.Should().Be(expectedEndpoint);
    }

    [Fact]
    public async Task should_send_message_to_topic()
    {
        await using var transport = _CreateTransport(cachedTopicNames: ["bus-TestEvent"]);
        var message = _CreateMessage("TestEvent", """{"data": "test"}""", (Headers.MessageId, "test-id-123"));

        var result = await transport.SendAsync(message, AbortToken);

        result.Succeeded.Should().BeTrue();
        await _sns.Received(1)
            .PublishAsync(
                Arg.Is<PublishRequest>(r =>
                    string.Equals(r.TopicArn, $"{_ArnPrefix}bus-TestEvent", StringComparison.Ordinal)
                    && string.Equals(r.Message, """{"data": "test"}""", StringComparison.Ordinal)
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_publish_the_headers_as_one_bag_attribute()
    {
        await using var transport = _CreateTransport(cachedTopicNames: ["bus-TestEvent"]);
        var message = _CreateMessage(
            "TestEvent",
            extraHeaders: [(Headers.MessageId, "test-id-123"), ("custom-header", "custom-value")]
        );

        var result = await transport.SendAsync(message, AbortToken);

        result.Succeeded.Should().BeTrue();
        // One bag attribute, not one per header: raw delivery hands SNS attributes to SQS, which takes at most ten.
        var headers = _PublishedHeaders(_sns);
        headers[Headers.MessageName].Should().Be("TestEvent");
        headers[Headers.MessageId].Should().Be("test-id-123");
        headers["custom-header"].Should().Be("custom-value");
    }

    [Fact]
    public async Task should_look_up_a_topic_provisioned_after_the_listing_instead_of_creating_it()
    {
        // An empty topic map forces the lookup.
        await using var transport = _CreateTransport();
        _sns.FindTopicAsync("bus-NewTopic").Returns(new Topic { TopicArn = $"{_ArnPrefix}bus-NewTopic" });

        var result = await transport.SendAsync(_CreateMessage("NewTopic"), AbortToken);

        result.Succeeded.Should().BeTrue();
        await _sns.Received(1).FindTopicAsync("bus-NewTopic");
        await _sns.DidNotReceiveWithAnyArgs().CreateTopicAsync(default(string)!, AbortToken);
        await _sns.DidNotReceiveWithAnyArgs().CreateTopicAsync(default(CreateTopicRequest)!, AbortToken);
    }

    [Fact]
    public async Task should_issue_one_lookup_per_topic_when_first_sends_are_concurrent()
    {
        await using var transport = _CreateTransport();

        // The lookups stay pending until every send has started, so the sends overlap on each unlisted topic.
        var ordersFound = new TaskCompletionSource<Topic?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var invoicesFound = new TaskCompletionSource<Topic?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _sns.FindTopicAsync("bus-orders").Returns(ordersFound.Task);
        _sns.FindTopicAsync("bus-invoices").Returns(invoicesFound.Task);

        var sends = Enumerable
            .Range(0, 20)
            .Select(i => transport.SendAsync(_CreateMessage(i % 2 == 0 ? "orders" : "invoices"), AbortToken))
            .ToArray();

        ordersFound.SetResult(new Topic { TopicArn = $"{_ArnPrefix}bus-orders" });
        invoicesFound.SetResult(new Topic { TopicArn = $"{_ArnPrefix}bus-invoices" });
        var results = await Task.WhenAll(sends);

        results.Should().AllSatisfy(r => r.Succeeded.Should().BeTrue("the send failed with {0}", r.Exception));
        await _sns.Received(1).FindTopicAsync("bus-orders");
        await _sns.Received(1).FindTopicAsync("bus-invoices");
        await _sns.Received(10)
            .PublishAsync(
                Arg.Is<PublishRequest>(r =>
                    string.Equals(r.TopicArn, $"{_ArnPrefix}bus-orders", StringComparison.Ordinal)
                ),
                Arg.Any<CancellationToken>()
            );
        await _sns.Received(10)
            .PublishAsync(
                Arg.Is<PublishRequest>(r =>
                    string.Equals(r.TopicArn, $"{_ArnPrefix}bus-invoices", StringComparison.Ordinal)
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_retry_the_topic_lookup_on_the_next_send_after_a_failed_lookup()
    {
        await using var transport = _CreateTransport();
        _sns.FindTopicAsync("bus-orders")
            .Returns(
                _ => Task.FromException<Topic?>(new AmazonSimpleNotificationServiceException("Throttled")),
                _ => Task.FromResult<Topic?>(new Topic { TopicArn = $"{_ArnPrefix}bus-orders" })
            );
        var message = _CreateMessage("orders");

        var first = await transport.SendAsync(message, AbortToken);
        var second = await transport.SendAsync(message, AbortToken);

        first.Succeeded.Should().BeFalse();
        first.Exception!.Message.Should().Contain("Throttled");
        second.Succeeded.Should().BeTrue("the send failed with {0}", second.Exception);
        await _sns.Received(2).FindTopicAsync("bus-orders");
        await _sns.ReceivedWithAnyArgs(1).PublishAsync((PublishRequest)null!, AbortToken);
    }

    [Theory]
    [InlineData(Headers.RoutingAffinityKey, "tenant-a", "tenant-a")]
    [InlineData(Headers.ConsumerIdentity, "billing.invoice-projection", "default")]
    [InlineData(AwsMessagingHeaders.MessageGroupId, "tenant-b", "tenant-b")]
    public async Task should_resolve_fifo_message_group_and_deduplication_id(
        string extraHeaderName,
        string extraHeaderValue,
        string expectedGroupId
    )
    {
        var topicName = AwsPhysicalAddress.BusTopic("", "order.created.fifo");
        await using var transport = _CreateTransport(cachedTopicNames: [topicName]);
        var message = _CreateMessage(
            "order.created.fifo",
            extraHeaders: [(Headers.MessageId, "message-1"), (extraHeaderName, extraHeaderValue)]
        );

        var result = await transport.SendAsync(message, AbortToken);

        // Consumer identity is not an ordering key, so without an affinity or explicit group header it falls back to "default".
        result.Succeeded.Should().BeTrue();
        await _sns.Received(1)
            .PublishAsync(
                Arg.Is<PublishRequest>(r =>
                    string.Equals(r.MessageGroupId, expectedGroupId, StringComparison.Ordinal)
                    && string.Equals(r.MessageDeduplicationId, "message-1", StringComparison.Ordinal)
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_handle_send_failure()
    {
        await using var transport = _CreateTransport(stubPublishSuccess: false, cachedTopicNames: ["bus-TestEvent"]);
        _sns.PublishAsync((PublishRequest)null!, AbortToken)
            .ReturnsForAnyArgs(_ =>
                Task.FromException<PublishResponse>(new AmazonSimpleNotificationServiceException("Network error"))
            );

        var result = await transport.SendAsync(_CreateMessage("TestEvent"), AbortToken);

        result.Succeeded.Should().BeFalse();
        result.Exception.Should().NotBeNull();
        result.Exception!.Message.Should().Contain("Network error");
    }

    [Fact]
    public async Task should_return_failed_when_the_lookup_finds_no_topic()
    {
        // An empty topic map forces the lookup.
        await using var transport = _CreateTransport(stubPublishSuccess: false);
        _sns.FindTopicAsync(default!).ReturnsForAnyArgs((Topic?)null);

        var result = await transport.SendAsync(_CreateMessage("NonExistent"), AbortToken);

        result.Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task should_normalize_topic_name_for_aws()
    {
        var expectedTopicName = AwsPhysicalAddress.BusTopic("", "my.topic:name");
        await using var transport = _CreateTransport();
        _sns.FindTopicAsync(expectedTopicName).Returns(new Topic { TopicArn = $"{_ArnPrefix}{expectedTopicName}" });

        // Topic name with dots and colons should be normalized.
        var result = await transport.SendAsync(_CreateMessage("my.topic:name"), AbortToken);

        result.Succeeded.Should().BeTrue();
        // Normalized characters retain a stable discriminator so distinct logical names remain distinct.
        await _sns.Received(1).FindTopicAsync(expectedTopicName);
    }

    [Fact]
    public async Task should_handle_empty_message_body()
    {
        await using var transport = _CreateTransport(cachedTopicNames: ["bus-TestEvent"]);

        var result = await transport.SendAsync(_CreateMessage("TestEvent", body: null), AbortToken);

        result.Succeeded.Should().BeTrue();
        await _sns.Received(1)
            .PublishAsync(
                Arg.Is<PublishRequest>(r => string.Equals(r.Message, string.Empty, StringComparison.Ordinal)),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_cache_topic_arns_after_first_fetch()
    {
        await using var transport = _CreateTransport(cachedTopicNames: ["bus-TestEvent"]);
        var message = _CreateMessage("TestEvent");

        await transport.SendAsync(message, AbortToken);
        await transport.SendAsync(message, AbortToken);
        await transport.SendAsync(message, AbortToken);

        // _topicArnMaps is pre-populated, so ListTopicsAsync should never be called.
        await _sns.DidNotReceiveWithAnyArgs().ListTopicsAsync(default(ListTopicsRequest)!, AbortToken);
        await _sns.ReceivedWithAnyArgs(3).PublishAsync((PublishRequest)null!, AbortToken);
    }

    [Fact]
    public async Task should_keep_null_header_values_in_the_bag()
    {
        await using var transport = _CreateTransport(cachedTopicNames: ["bus-TestEvent"]);
        var message = _CreateMessage(
            "TestEvent",
            extraHeaders:
            [
                ("null-header", null), // Kept: the bag is lossless.
                ("valid-header", "value"),
            ]
        );

        var result = await transport.SendAsync(message, AbortToken);

        result.Succeeded.Should().BeTrue();
        var headers = _PublishedHeaders(_sns);
        headers.Should().ContainKey("null-header").WhoseValue.Should().BeNull();
        headers["valid-header"].Should().Be("value");
    }

    [Fact]
    public async Task should_dispose_resources()
    {
        var transport = _CreateTransport(stubPublishSuccess: false);

        await transport.DisposeAsync();

        _sns.Received(1).Dispose();
    }

    [Fact]
    public async Task should_fail_the_send_naming_resources_provision_when_the_topic_does_not_exist()
    {
        await using var transport = _CreateTransport(seedTopicCache: false, stubPublishSuccess: false);
        // The SDK leaves Topics null when the listing has no topics.
        _sns.ListTopicsAsync(default(ListTopicsRequest)!, AbortToken)
            .ReturnsForAnyArgs(new ListTopicsResponse { Topics = null });

        var result = await transport.SendAsync(_CreateMessage("orders"), AbortToken);

        // The publisher never creates the topic; the deploy step does.
        result.Succeeded.Should().BeFalse();
        result.Exception!.Message.Should().Contain("bus-orders").And.Contain("resources provision");
        await _sns.DidNotReceiveWithAnyArgs().CreateTopicAsync(default(string)!, AbortToken);
        await _sns.DidNotReceiveWithAnyArgs().CreateTopicAsync(default(CreateTopicRequest)!, AbortToken);
        await _sns.DidNotReceiveWithAnyArgs().PublishAsync((PublishRequest)null!, AbortToken);
    }

    [Fact]
    public async Task should_list_topics_again_on_the_next_send_after_a_failed_listing()
    {
        await using var transport = _CreateTransport(seedTopicCache: false);
        _sns.ListTopicsAsync(default(ListTopicsRequest)!, AbortToken)
            .ReturnsForAnyArgs(
                _ => Task.FromException<ListTopicsResponse>(new AmazonSimpleNotificationServiceException("Throttled")),
                _ =>
                    Task.FromResult(
                        new ListTopicsResponse { Topics = [new Topic { TopicArn = $"{_ArnPrefix}bus-orders" }] }
                    )
            );
        var message = _CreateMessage("orders");

        var first = await transport.SendAsync(message, AbortToken);
        var second = await transport.SendAsync(message, AbortToken);

        // The second send uses the listed topic instead of a partial cache from the failed listing.
        first.Succeeded.Should().BeFalse();
        second.Succeeded.Should().BeTrue("the send failed with {0}", second.Exception);
        await _sns.ReceivedWithAnyArgs(2).ListTopicsAsync(default(ListTopicsRequest)!, AbortToken);
        await _sns.DidNotReceiveWithAnyArgs().CreateTopicAsync(default(string)!, AbortToken);
        await _sns.Received(1)
            .PublishAsync(
                Arg.Is<PublishRequest>(r =>
                    string.Equals(r.TopicArn, $"{_ArnPrefix}bus-orders", StringComparison.Ordinal)
                ),
                Arg.Any<CancellationToken>()
            );
    }
}
