// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Text;
using Consul;
using Headless.Dashboard.Consul;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tests;

public sealed class ConsulNodeDiscoveryProviderTests : TestBase
{
    [Fact]
    public async Task should_preserve_caller_cancellation_when_getting_node()
    {
        using var cancellationSource = new CancellationTokenSource();
        await cancellationSource.CancelAsync();
        using var provider = _CreateProvider();

        Func<Task> act = async () =>
            _ = await provider.GetNodeAsync("test-node", cancellationToken: cancellationSource.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_preserve_caller_cancellation_when_getting_nodes()
    {
        using var cancellationSource = new CancellationTokenSource();
        await cancellationSource.CancelAsync();
        using var provider = _CreateProvider();

        Func<Task> act = async () => _ = await provider.GetNodesAsync(cancellationToken: cancellationSource.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_preserve_caller_cancellation_when_registering_node()
    {
        using var cancellationSource = new CancellationTokenSource();
        await cancellationSource.CancelAsync();
        using var provider = _CreateProvider();

        var act = () => provider.RegisterNodeAsync(cancellationSource.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_query_only_messaging_tagged_services_when_getting_nodes()
    {
        // given
        using var handler = new CatalogHandler();
        using var consul = _CreateConsulClient(handler, out var httpClient);
        using var http = httpClient;
        using var provider = _CreateProvider(new ConsulDiscoveryOptions { NodeName = "test-node" }, consul);

        // when
        var nodes = await provider.GetNodesAsync(cancellationToken: AbortToken);

        // then
        nodes.Should().ContainSingle();
        nodes[0].Name.Should().Be("orders");
        nodes[0].Address.Should().Be("http://10.0.0.5");
        nodes[0].Port.Should().Be(8080);
        handler.RequestedPaths.Should().BeEquivalentTo(["/v1/catalog/services", "/v1/catalog/service/orders"]);
    }

    [Fact]
    public async Task should_address_nodes_over_https_when_scheme_is_https()
    {
        // given
        using var handler = new CatalogHandler();
        using var consul = _CreateConsulClient(handler, out var httpClient);
        using var http = httpClient;
        using var provider = _CreateProvider(
            new ConsulDiscoveryOptions { NodeName = "test-node", Scheme = "https" },
            consul
        );

        // when
        var nodes = await provider.GetNodesAsync(cancellationToken: AbortToken);
        var node = await provider.GetNodeAsync("orders", cancellationToken: AbortToken);

        // then
        nodes.Should().ContainSingle().Which.Address.Should().Be("https://10.0.0.5");
        node.Should().NotBeNull();
        node!.Address.Should().Be("https://10.0.0.5");
    }

    [Fact]
    public async Task should_reuse_one_client_when_getting_nodes_repeatedly()
    {
        // given
        using var handler = new CatalogHandler();
        using var consul = _CreateConsulClient(handler, out var httpClient);
        using var http = httpClient;
        using var provider = _CreateProvider(new ConsulDiscoveryOptions { NodeName = "test-node" }, consul);

        // when
        await provider.GetNodesAsync(cancellationToken: AbortToken);
        await provider.GetNodesAsync(cancellationToken: AbortToken);

        // then: both calls went through the one injected client
        handler.RequestedPaths.Should().HaveCount(4);
    }

    [Fact]
    public async Task should_report_no_nodes_when_catalog_listing_fails()
    {
        // given
        using var handler = new CatalogHandler { Status = HttpStatusCode.InternalServerError };
        using var consul = _CreateConsulClient(handler, out var httpClient);
        using var http = httpClient;
        using var provider = _CreateProvider(new ConsulDiscoveryOptions { NodeName = "test-node" }, consul);

        // when
        var nodes = await provider.GetNodesAsync(cancellationToken: AbortToken);

        // then
        nodes.Should().BeEmpty();
    }

    [Fact]
    public async Task should_register_custom_tags_when_registering_node()
    {
        // given
        using var handler = new CatalogHandler();
        using var consul = _CreateConsulClient(handler, out var httpClient);
        using var http = httpClient;
        var options = new ConsulDiscoveryOptions
        {
            NodeName = "test-node",
            NodeId = "node-1",
            Scheme = "https",
            CurrentNodeHostName = "node.internal",
            CurrentNodePort = 7443,
            CustomTags = ["blue", "Messaging"],
        };
        using var provider = _CreateProvider(options, consul);

        // when
        await provider.RegisterNodeAsync(AbortToken);

        // then
        handler.RequestedPaths.Should().Equal("/v1/agent/service/register");
        handler.LastBody.Should().Contain("\"TCP\":\"node.internal:7443\"").And.NotContain("\"HTTP\"");
        handler.LastBody.Should().Contain("\"blue\"");
    }

    [Fact]
    public async Task should_register_tcp_check_when_scheme_is_http()
    {
        // given
        using var handler = new CatalogHandler();
        using var consul = _CreateConsulClient(handler, out var httpClient);
        using var http = httpClient;
        var options = new ConsulDiscoveryOptions
        {
            NodeName = "test-node",
            CurrentNodeHostName = "node.internal",
            CurrentNodePort = 5000,
        };
        using var provider = _CreateProvider(options, consul);

        // when
        await provider.RegisterNodeAsync(AbortToken);

        // then
        handler.LastBody.Should().Contain("\"TCP\":\"node.internal:5000\"").And.NotContain("\"HTTP\"");
    }

    [Fact]
    public async Task should_query_matching_services_concurrently_when_getting_nodes()
    {
        // given
        using var handler = new ConcurrentCatalogHandler(serviceCount: 3, releaseWhenInFlightReaches: 3);
        using var consul = _CreateConsulClient(handler, out var httpClient);
        using var http = httpClient;
        using var provider = _CreateProvider(new ConsulDiscoveryOptions { NodeName = "test-node" }, consul);

        // when
        var nodes = await provider.GetNodesAsync(cancellationToken: AbortToken);

        // then
        nodes.Should().HaveCount(3);
        nodes.Select(static n => n.Name).Should().Equal("svc-0", "svc-1", "svc-2");
        handler.MaxInFlight.Should().Be(3);
    }

    [Fact]
    public async Task should_bound_concurrent_service_queries_when_getting_nodes()
    {
        // given
        using var handler = new ConcurrentCatalogHandler(serviceCount: 16, releaseWhenInFlightReaches: 8);
        using var consul = _CreateConsulClient(handler, out var httpClient);
        using var http = httpClient;
        using var provider = _CreateProvider(new ConsulDiscoveryOptions { NodeName = "test-node" }, consul);

        // when
        var nodes = await provider.GetNodesAsync(cancellationToken: AbortToken);

        // then
        nodes.Should().HaveCount(16);
        nodes.Select(static n => n.Name).Should().Equal(Enumerable.Range(0, 16).Select(static i => $"svc-{i}"));
        handler.MaxInFlight.Should().BeInRange(2, 8);
    }

    private static ConsulNodeDiscoveryProvider _CreateProvider()
    {
        return new(
            NullLoggerFactory.Instance,
            new ConsulDiscoveryOptions
            {
                DiscoveryServerHostName = "127.0.0.1",
                DiscoveryServerPort = 1,
                NodeName = "test-node",
            }
        );
    }

    private static ConsulNodeDiscoveryProvider _CreateProvider(ConsulDiscoveryOptions options, ConsulClient consul)
    {
        return new(NullLoggerFactory.Instance, options, consul);
    }

    private static ConsulClient _CreateConsulClient(HttpMessageHandler handler, out HttpClient httpClient)
    {
        httpClient = new HttpClient(handler, disposeHandler: false);
        // ConsulClient refuses an HttpClient that does not accept JSON.
        httpClient.DefaultRequestHeaders.Accept.Add(
            new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json")
        );
        var configuration = new ConsulClientConfiguration { Address = new Uri("http://consul.test:8500") };
        return new ConsulClient(configuration, httpClient);
    }

    private sealed class ConcurrentCatalogHandler(int serviceCount, int releaseWhenInFlightReaches) : HttpMessageHandler
    {
        private readonly TaskCompletionSource _waveReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _inFlight;
        private int _maxInFlight;

        public int MaxInFlight => Volatile.Read(ref _maxInFlight);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var path = request.RequestUri!.AbsolutePath;

            if (string.Equals(path, "/v1/catalog/services", StringComparison.Ordinal))
            {
                var entries = string.Join(
                    ',',
                    Enumerable
                        .Range(0, serviceCount)
                        .Select(static i => $"\"svc-{i}\":[\"Headless\",\"Messaging\"]")
                        .Append("\"web\":[\"http\"]")
                );

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{" + entries + "}", Encoding.UTF8, "application/json"),
                };
            }

            var current = Interlocked.Increment(ref _inFlight);
            _UpdateMax(current);

            try
            {
                if (current >= releaseWhenInFlightReaches)
                {
                    _waveReady.TrySetResult();
                }

                await _waveReady.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);

                var serviceName = path["/v1/catalog/service/".Length..];
                var json = $$"""
                    [{"Node":"n1","Address":"10.0.0.5","ServiceID":"{{serviceName}}-1","ServiceName":"{{serviceName}}","ServiceAddress":"10.0.0.5","ServicePort":8080,"ServiceTags":["Headless","Messaging"]}]
                    """;

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        private void _UpdateMax(int candidate)
        {
            int observed;
            while ((observed = Volatile.Read(ref _maxInFlight)) < candidate)
            {
                if (Interlocked.CompareExchange(ref _maxInFlight, candidate, observed) == observed)
                {
                    break;
                }
            }
        }
    }

    private sealed class CatalogHandler : HttpMessageHandler
    {
        public List<string> RequestedPaths { get; } = [];

        public HttpStatusCode Status { get; init; } = HttpStatusCode.OK;

        public string LastBody { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var path = request.RequestUri!.AbsolutePath;
            RequestedPaths.Add(path);
            LastBody = request.Content is null
                ? ""
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            // "Messaging" in mixed case is how dashboard nodes register the tag; the other services carry no such tag.
            var json = path switch
            {
                "/v1/catalog/services" => """{"consul":[],"web":["http","edge"],"orders":["Headless","Messaging"]}""",
                "/v1/catalog/service/orders" => """
                    [{"Node":"n1","Address":"10.0.0.5","ServiceID":"orders-1","ServiceName":"orders","ServiceAddress":"10.0.0.5","ServicePort":8080,"ServiceTags":["Headless","Messaging"]}]
                    """,
                "/v1/agent/service/register" => "",
                _ => "[]",
            };

            return new HttpResponseMessage(Status)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        }
    }
}
