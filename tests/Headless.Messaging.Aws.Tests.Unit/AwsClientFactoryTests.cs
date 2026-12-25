// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Amazon.Runtime;
using Amazon.SimpleNotificationService;
using Amazon.SQS;
using Headless.Messaging.Aws;
using Headless.Testing.Tests;

namespace Tests;

public sealed class AwsClientFactoryTests : TestBase
{
    [Fact]
    public void should_create_sns_client_with_region()
    {
        // given
        var options = new AmazonSqsMessagingOptions { Region = "us-west-2" };

        // when
        using var client = AwsClientFactory.CreateSnsClient(options);

        // then
        client.Should().NotBeNull();
        client.Should().BeOfType<AmazonSimpleNotificationServiceClient>();
    }

    [Fact]
    public void should_create_sqs_client_with_region()
    {
        // given
        var options = new AmazonSqsMessagingOptions { Region = "eu-west-1" };

        // when
        using var client = AwsClientFactory.CreateSqsClient(options);

        // then
        client.Should().NotBeNull();
        client.Should().BeOfType<AmazonSQSClient>();
    }

    [Fact]
    public void should_ignore_whitespace_service_url()
    {
        // given - whitespace service URL should be treated as null (use region)
        var options = new AmazonSqsMessagingOptions
        {
            Region = "us-east-1",
            SqsServiceUrl = "   ",
            SnsServiceUrl = "   ",
        };

        // when
        using var sqsClient = AwsClientFactory.CreateSqsClient(options);
        using var snsClient = AwsClientFactory.CreateSnsClient(options);

        // then
        sqsClient.Should().NotBeNull();
        snsClient.Should().NotBeNull();
    }

    [Theory]
    [MemberData(nameof(ServiceUrlSigningRegions))]
    public async Task should_sign_sns_requests_for_the_host_region_or_else_the_configured_one(
        string serviceUrl,
        string expectedRegion
    )
    {
        // given
        var options = _CreateServiceUrlOptions(serviceUrl);
        using var handler = new CapturingHandler();
        using var client = AwsClientFactory.CreateSnsClient(options);
        _SendThrough(client.Config, handler);

        // when
        var act = () => client.ListTopicsAsync(AbortToken);

        // then
        await act.Should().ThrowAsync<AmazonSimpleNotificationServiceException>();
        handler.Authorization.Should().Contain($"/{expectedRegion}/sns/aws4_request");
    }

    [Theory]
    [MemberData(nameof(ServiceUrlSigningRegions))]
    public async Task should_sign_sqs_requests_for_the_host_region_or_else_the_configured_one(
        string serviceUrl,
        string expectedRegion
    )
    {
        // given
        var options = _CreateServiceUrlOptions(serviceUrl);
        using var handler = new CapturingHandler();
        using var client = AwsClientFactory.CreateSqsClient(options);
        _SendThrough(client.Config, handler);

        // when
        var act = () => client.ListQueuesAsync("", AbortToken);

        // then
        await act.Should().ThrowAsync<AmazonSQSException>();
        handler.Authorization.Should().Contain($"/{expectedRegion}/sqs/aws4_request");
    }

    public static TheoryData<string, string> ServiceUrlSigningRegions { get; } =
        new()
        {
            // The host names no region.
            { "http://localhost:4566", _ConfiguredRegion },
            { "https://broker.example.com", _ConfiguredRegion },
            { "https://broker.example.com/eu-west-1", _ConfiguredRegion },
            // The SDK alone reads us-proxy-1 or us-east-1 out of these hosts even though neither names a region.
            { "https://bus-proxy-1.example.com", _ConfiguredRegion },
            { "https://bus-east-1.example.com", _ConfiguredRegion },
            { "https://campus-west-2.internal", _ConfiguredRegion },
            // The host names a region other than the configured one.
            { "https://vpce-1.sqs.eu-west-1.vpce.amazonaws.com", "eu-west-1" },
            { "https://VPCE-1-EU-WEST-1A.sqs.EU-WEST-1.vpce.amazonaws.com", "eu-west-1" },
            { "https://sns-eu-west-1.example.com", "eu-west-1" },
            { "http://sqs.us-east-1.localhost.localstack.cloud:4566", "us-east-1" },
        };

    private const string _ConfiguredRegion = "ap-southeast-2";

    private static AmazonSqsMessagingOptions _CreateServiceUrlOptions(string serviceUrl)
    {
        return new AmazonSqsMessagingOptions
        {
            Region = _ConfiguredRegion,
            Credentials = new BasicAWSCredentials("test", "test"),
            SnsServiceUrl = serviceUrl,
            SqsServiceUrl = serviceUrl,
        };
    }

    private static void _SendThrough(IClientConfig config, HttpMessageHandler handler)
    {
        var clientConfig = (ClientConfig)config;
        clientConfig.HttpClientFactory = new StubHttpClientFactory(handler);
        clientConfig.MaxErrorRetry = 0;
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : HttpClientFactory
    {
        public override HttpClient CreateHttpClient(IClientConfig clientConfig)
        {
            return new HttpClient(handler, disposeHandler: false);
        }
    }

    /// <summary>Records the signature and refuses the request, so no test depends on a service's response format.</summary>
    private sealed class CapturingHandler : HttpMessageHandler
    {
        public string? Authorization { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Authorization = request.Headers.NonValidated["Authorization"].ToString();

            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("") }
            );
        }
    }
}
