// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Text;
using Consul;
using Headless.Dashboard.Consul;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class ConsulNodeRegistrationMaintenanceTests : TestBase
{
    [Fact]
    public async Task should_retry_registration_after_startup_failure_and_reregister_when_missing_from_consul()
    {
        // given: initial register fails (Consul down), second succeeds, then Consul drops the service
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero));
        using var handler = new ReRegisterAgentHandler();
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
        await using var service = new ConsulNodeRegistrationService(provider, logger: null, time);

        // when: initial StartAsync survives the startup outage
        await service.StartAsync(AbortToken);
        handler.RegisterAttempts.Should().Be(1);

        // advance past the first backoff delay so the retry succeeds and arms the maintenance timer
        time.Advance(TimeSpan.FromSeconds(2));
        await service.MaintenanceArmed.WaitAsync(AbortToken);
        handler.RegisterAttempts.Should().Be(2);

        // advance past the maintenance interval: Consul returns empty agent services, triggering re-registration
        time.Advance(ConsulNodeRegistrationService.MaintenanceInterval);
        await handler.ThirdRegisterSucceeded.WaitAsync(AbortToken);
        handler.RegisterAttempts.Should().Be(3);

        // stopping with an already-cancelled host token still runs bounded deregistration and is idempotent
        using var cancelledHostStop = new CancellationTokenSource();
        await cancelledHostStop.CancelAsync();
        await service.StopAsync(cancelledHostStop.Token);
        await service.StopAsync(AbortToken);

        // then
        handler.DeregisterCalls.Should().Be(1);
    }

    [Fact]
    public void should_build_https_and_ipv6_discovery_server_addresses()
    {
        ConsulNodeDiscoveryProvider
            .BuildDiscoveryServerAddress(
                new ConsulDiscoveryOptions
                {
                    DiscoveryServerHostName = "https://consul.internal",
                    DiscoveryServerPort = 8501,
                }
            )
            .Should()
            .Be(new Uri("https://consul.internal:8501/"));

        ConsulNodeDiscoveryProvider
            .BuildDiscoveryServerAddress(
                new ConsulDiscoveryOptions
                {
                    DiscoveryServerHostName = "https://[::1]:8502",
                    DiscoveryServerPort = 8500,
                }
            )
            .Should()
            .Be(new Uri("https://[::1]:8502/"));

        ConsulNodeDiscoveryProvider
            .BuildDiscoveryServerAddress(
                new ConsulDiscoveryOptions { DiscoveryServerHostName = "::1", DiscoveryServerPort = 8500 }
            )
            .Should()
            .Be(new Uri("http://[::1]:8500/"));
    }

    private sealed class ReRegisterAgentHandler : HttpMessageHandler
    {
        private int _registerAttempts;
        private int _deregisterCalls;
        private readonly TaskCompletionSource _thirdRegister = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int RegisterAttempts => Volatile.Read(ref _registerAttempts);
        public int DeregisterCalls => Volatile.Read(ref _deregisterCalls);
        public Task ThirdRegisterSucceeded => _thirdRegister.Task;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var path = request.RequestUri!.AbsolutePath;

            if (string.Equals(path, "/v1/agent/service/register", StringComparison.Ordinal))
            {
                var attempt = Interlocked.Increment(ref _registerAttempts);
                if (attempt == 1)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                }

                if (attempt == 3)
                {
                    _thirdRegister.TrySetResult();
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }

            if (string.Equals(path, "/v1/agent/services", StringComparison.Ordinal))
            {
                // Empty service map simulates Consul restart or 30s deregistration.
                return Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{}", Encoding.UTF8, "application/json"),
                    }
                );
            }

            if (string.Equals(path, "/v1/agent/service/deregister/orders-1", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _deregisterCalls);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    [Fact]
    public async Task should_allow_stop_and_dispose_async_after_sync_dispose_without_throwing()
    {
        // given
        using var handler = new ReRegisterAgentHandler();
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
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero));
        var service = new ConsulNodeRegistrationService(provider, logger: null, time);

        await service.StartAsync(AbortToken);

        // when: sync Dispose runs before StopAsync and DisposeAsync
        service.Dispose();
        var stopAct = () => service.StopAsync(AbortToken);
        var disposeAsyncAct = async () => await service.DisposeAsync();

        // then
        await stopAct.Should().NotThrowAsync();
        await disposeAsyncAct.Should().NotThrowAsync();
    }
}
