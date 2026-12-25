// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon.Runtime;
using Headless.Messaging;
using Headless.Messaging.Aws;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Testcontainers.LocalStack;
using Tests.Toxiproxy;

namespace Tests;

[Collection("AwsFault")]
public sealed class AmazonSqsNetworkFaultTests(LocalStackTestFixture fixture) : NetworkFaultTestsBase
{
    protected override string ProviderName => "AWS/LocalStack";

    protected override async ValueTask<NetworkFaultSession> CreateNetworkFaultSessionAsync(
        CancellationToken cancellationToken
    )
    {
        var toxiproxy = new ToxiproxyServer();

        try
        {
            await toxiproxy.StartAsync(cancellationToken);
            var proxy = await toxiproxy.CreateProxyAsync(
                "localstack",
                fixture.Container.GetMappedPublicPort(LocalStackBuilder.LocalStackPort),
                cancellationToken
            );
            var session = await LocalStackTestFixture.CreateConformanceSessionAsync(
                $"http://{proxy.Host}:{proxy.Port}",
                cancellationToken
            );

            return new NetworkFaultSession(session, proxy, toxiproxy.DisposeAsync);
        }
        catch
        {
            await toxiproxy.DisposeAsync();
            throw;
        }
    }

    protected override async ValueTask<HostRoutes> CreateHostRoutesAsync(CancellationToken cancellationToken)
    {
        var toxiproxy = new ToxiproxyServer();

        try
        {
            await toxiproxy.StartAsync(cancellationToken);
            var proxy = await toxiproxy.CreateProxyAsync(
                "localstack",
                fixture.Container.GetMappedPublicPort(LocalStackBuilder.LocalStackPort),
                cancellationToken
            );
            var visibilityTimeout = TimeSpan.FromSeconds(5);

            return new HostRoutes(
                proxy,
                $"conformance.unacknowledged.{Guid.NewGuid():N}",
                setup => _Configure(setup, $"http://{proxy.Host}:{proxy.Port}"),
                setup => _Configure(setup, fixture.ConnectionString),
                toxiproxy.DisposeAsync
            )
            {
                RedeliveryDelay = visibilityTimeout,
            };

            void _Configure(MessagingSetupBuilder setup, string serviceUrl) =>
                setup.UseAws(options =>
                {
                    options.Region = "us-east-1";
                    options.SqsServiceUrl = serviceUrl;
                    options.SnsServiceUrl = serviceUrl;
                    options.Credentials = new BasicAWSCredentials("test", "test");
                    options.VisibilityTimeout = visibilityTimeout;
                });
        }
        catch
        {
            await toxiproxy.DisposeAsync();
            throw;
        }
    }

    protected override ValueTask<TransportConsumerConformanceSession> CreateSessionAsync(
        CancellationToken cancellationToken
    )
    {
        return fixture.CreateConformanceSessionAsync(cancellationToken);
    }

    [Fact]
    public async Task should_stop_consuming_while_the_proxy_is_cut_and_resume_once_after()
    {
        await using var directProducer = new AmazonSqsQueueTransport(
            NullLogger<AmazonSqsQueueTransport>.Instance,
            Options.Create(
                new AmazonSqsMessagingOptions
                {
                    Region = "us-east-1",
                    SnsServiceUrl = fixture.ConnectionString,
                    SqsServiceUrl = fixture.ConnectionString,
                    Credentials = new BasicAWSCredentials("test", "test"),
                }
            )
        );

        await AssertTrafficStopsWhileTheLinkIsCutAsync(directProducer.SendAsync);
    }
}
