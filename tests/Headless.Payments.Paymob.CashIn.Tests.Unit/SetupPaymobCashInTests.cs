// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using Headless.Payments.Paymob.CashIn;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;

namespace Tests;

public sealed class SetupPaymobCashInTests : TestBase
{
    private const string _BaseUrl = "https://paymob.test";

    [Fact]
    public async Task should_register_single_activatable_broker_descriptor()
    {
        // given
        await using var provider = _BuildProvider();

        // when
        await using var scope = provider.CreateAsyncScope();
        var brokers = scope.ServiceProvider.GetServices<IPaymobCashInBroker>().ToList();

        // then - no redundant unactivatable Scoped descriptor beside the typed HttpClient registration
        brokers.Should().ContainSingle();
    }

    [Fact]
    public async Task should_not_stall_on_long_retry_after_header_for_rate_limited_order_get()
    {
        // given
        using var handler = new StubHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("throttled"),
            };
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(60));
            return response;
        });

        await using var provider = _BuildProvider(handler, _ConfigureBoundedRetryAfterTimeouts);

        // when
        await using var scope = provider.CreateAsyncScope();
        var broker = scope.ServiceProvider.GetRequiredService<IPaymobCashInBroker>();
        var result = await broker.GetOrderAsync("429", AbortToken);

        // then
        result.IsRejected.Should().BeTrue();
        result.Error!.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        result.Error.Body.Should().Be("throttled");

        handler.Requests.Should().ContainSingle();
        handler.Requests[0].Method.Should().Be(HttpMethod.Get);
        handler.Requests[0].RequestUri!.AbsolutePath.Should().Be("/ecommerce/orders/429");
    }

    [Fact]
    public async Task should_not_retry_order_post_on_transient_failure()
    {
        // given - every /ecommerce/orders POST answers 503; the pipeline must keep unsafe methods non-retrying
        using var handler = new StubHttpMessageHandler(HttpStatusCode.ServiceUnavailable, "transient", "text/plain");
        await using var provider = _BuildProvider(handler);

        // when
        await using var scope = provider.CreateAsyncScope();
        var broker = scope.ServiceProvider.GetRequiredService<IPaymobCashInBroker>();
        var result = await broker.CreateOrderAsync(
            CashInCreateOrderRequest.CreateOrder(amountCents: 1000, currency: "EGP"),
            AbortToken
        );

        // then
        result.IsUnknown.Should().BeTrue();
        result.Error!.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);

        handler.Requests.Should().ContainSingle("a failed CashIn POST must not be retried automatically");
        handler.Requests[0].Method.Should().Be(HttpMethod.Post);
        handler.Requests[0].RequestUri!.AbsolutePath.Should().Be("/ecommerce/orders");
    }

    [Fact]
    public async Task should_not_stall_on_long_http_date_retry_after_header_for_rate_limited_order_get()
    {
        // given - HTTP-date Retry-After 60 seconds past the response Date header
        var sentAt = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var handler = new StubHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("throttled-date"),
            };
            response.Headers.Date = sentAt;
            response.Headers.RetryAfter = new RetryConditionHeaderValue(sentAt.AddMinutes(1));
            return response;
        });

        await using var provider = _BuildProvider(handler, _ConfigureBoundedRetryAfterTimeouts);

        // when
        await using var scope = provider.CreateAsyncScope();
        var broker = scope.ServiceProvider.GetRequiredService<IPaymobCashInBroker>();
        var result = await broker.GetOrderAsync("429-date", AbortToken);

        // then
        result.IsRejected.Should().BeTrue();
        result.Error!.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        result.Error.Body.Should().Be("throttled-date");

        handler.Requests.Should().ContainSingle();
        handler.Requests[0].Method.Should().Be(HttpMethod.Get);
        handler.Requests[0].RequestUri!.AbsolutePath.Should().Be("/ecommerce/orders/429-date");
    }

    // Generous enough to absorb CI JIT/scheduling jitter on an in-memory stub, yet strictly below
    // PaymobCashInResilience.MaxRetryAfter (5s) so an unguarded Retry-After wait times out promptly as Unknown.
    private static void _ConfigureBoundedRetryAfterTimeouts(HttpStandardResilienceOptions options)
    {
        options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(3);
        options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(7);
        options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(4);
    }

    private static ServiceProvider _BuildProvider(
        StubHttpMessageHandler? handler = null,
        Action<HttpStandardResilienceOptions>? configureResilience = null
    )
    {
        var authenticator = Substitute.For<IPaymobCashInAuthenticator>();
        authenticator
            .GetAuthenticationTokenAsync(Arg.Any<CancellationToken>())
            .Returns(PaymobCashInResult.Succeeded("token"));

        var services = new ServiceCollection();
        services.AddPaymobCashIn(
            options =>
            {
                options.ApiBaseUrl = _BaseUrl;
                options.ApiKey = "api-key";
                options.Hmac = "hmac-secret";
                options.SecretKey = "secret-key";
            },
            configureResilience: configureResilience
        );

        if (handler is not null)
        {
            services.AddHttpClient(SetupPaymobCashIn.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        }

        services.AddSingleton(authenticator);

        return services.BuildServiceProvider();
    }
}
