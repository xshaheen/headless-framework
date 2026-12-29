// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Text;
using Consul;
using Headless.Dashboard;
using Headless.Dashboard.Consul;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tests;

public sealed class ConsulNodeRegistrationServiceTests : TestBase
{
    [Fact]
    public async Task should_register_current_node_with_stopping_token_when_started()
    {
        // given
        var discoveryProvider = Substitute.For<INodeDiscoveryProvider>();
        await using var service = new ConsulNodeRegistrationService(discoveryProvider);

        // when
        await service.StartAsync(AbortToken);
        await service.StopAsync(AbortToken);

        // then - peers find this node only after it registers itself with Consul at startup
        await discoveryProvider.Received(1).RegisterNodeAsync(AbortToken);
    }

    [Fact]
    public async Task should_deregister_current_node_when_stopped()
    {
        // given
        using var handler = new AgentHandler();
        using var httpClient = new HttpClient(handler, disposeHandler: false);
        httpClient.DefaultRequestHeaders.Accept.Add(
            new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json")
        );
        using var consul = new ConsulClient(
            new ConsulClientConfiguration { Address = new Uri("http://consul.test:8500") },
            httpClient
        );
        using var provider = new ConsulNodeDiscoveryProvider(
            NullLoggerFactory.Instance,
            new ConsulDiscoveryOptions { NodeName = "orders-api", NodeId = "orders-1" },
            consul
        );
        await using var service = new ConsulNodeRegistrationService(provider);

        // when
        await service.StartAsync(AbortToken);
        await service.StopAsync(AbortToken);

        // then
        handler.RequestedPaths.Should().Contain("/v1/agent/service/register");
        handler.RequestedPaths.Should().Contain("/v1/agent/service/deregister/orders-1");
    }

    private sealed class AgentHandler : HttpMessageHandler
    {
        public List<string> RequestedPaths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            RequestedPaths.Add(request.RequestUri!.AbsolutePath);

            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json"),
                }
            );
        }
    }
}
