// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon.SimpleNotificationService;
using Headless.Messaging;
using Headless.Messaging.Aws;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tests.Capabilities;

namespace Tests;

/// <summary>
/// Integration tests for AWS SQS/SNS transport using real LocalStack container.
/// Inherits from <see cref="TransportTestsBase"/> to run standard transport tests.
/// </summary>
[Collection<LocalStackTestFixture>]
public sealed class AmazonSnsBusTransportTests(LocalStackTestFixture fixture) : TransportTestsBase
{
    private IAmazonSimpleNotificationService? _snsClient;

    /// <inheritdoc />
    protected override TransportCapabilities Capabilities =>
        new()
        {
            // SQS FIFO supports ordering; standard queues do not guarantee order
            SupportsOrdering = false,
            SupportsDeadLetter = true,
            SupportsPriority = false,
            SupportsDelayedDelivery = true,
            SupportsBusTransport = true,
            SupportsQueueTransport = false,
            SupportsHeaders = true,
        };

    /// <inheritdoc />
    protected override IBusTransport GetBusTransport()
    {
        var logger = NullLogger<AmazonSnsBusTransport>.Instance;
        var options = Options.Create(
            new AmazonSqsMessagingOptions
            {
                Region = Amazon.RegionEndpoint.USEast1,
                SnsServiceUrl = fixture.ConnectionString,
                SqsServiceUrl = fixture.ConnectionString,
                Credentials = new Amazon.Runtime.BasicAWSCredentials("test", "test"),
            }
        );

        return new AmazonSnsBusTransport(logger, options);
    }

    /// <inheritdoc />
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();

        // Create SNS client for topic creation
        _snsClient = new AmazonSimpleNotificationServiceClient(
            new Amazon.Runtime.BasicAWSCredentials("test", "test"),
            new AmazonSimpleNotificationServiceConfig { ServiceURL = fixture.ConnectionString }
        );

        // The publisher creates no topic, so the test creates the topics of the messages the base tests send, as a
        // deployment would.
        foreach (var messageName in new[] { "TestMessage", "TestMessageName" })
        {
            await _snsClient.CreateTopicAsync(AwsPhysicalAddress.BusTopic("", messageName), AbortToken);
        }
    }

    /// <inheritdoc />
    protected override async ValueTask DisposeAsyncCore()
    {
        _snsClient?.Dispose();
        _snsClient = null;

        await base.DisposeAsyncCore();
    }

    #region Transport Tests

    [Fact]
    public override Task should_handle_empty_message_body()
    {
        var support = TransportConformanceManifest.Providers["AWS/LocalStack"].Scenarios[
            TransportConformanceScenario.EmptyBodyDispatch
        ];

        if (support.Status != ConformanceStatus.Supported)
        {
            Assert.Skip($"AWS/LocalStack EmptyBodyDispatch: {support.Status}. {support.Rationale}");
        }

        return base.should_handle_empty_message_body();
    }

    [Fact]
    public async Task should_report_a_body_over_the_sns_limit_as_refused_for_good()
    {
        // given — SNS takes at most 256 KiB per message
        await using var transport = GetBusTransport();
        var body = new byte[(256 * 1024) + 1];
        body.AsSpan().Fill((byte)'x');

        // when
        var result = await transport.SendAsync(CreateMessage(body: body), AbortToken);

        // then
        result.Succeeded.Should().BeFalse();
        result.IsPermanent.Should().BeTrue($"no resend makes an oversized body fit: {result.Exception}");
        result.IsBrokerUnreachable.Should().BeFalse();
    }

    #endregion
}
