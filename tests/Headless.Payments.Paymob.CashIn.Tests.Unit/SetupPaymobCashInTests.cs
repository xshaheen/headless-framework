// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Payments.Paymob.CashIn;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;

namespace Tests;

public sealed class SetupPaymobCashInTests(PaymobCashInFixture fixture) : TestBase, IClassFixture<PaymobCashInFixture>
{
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
        fixture
            .Server.Given(Request.Create().WithPath("/ecommerce/orders/429").UsingGet())
            .RespondWith(
                Response
                    .Create()
                    .WithStatusCode(HttpStatusCode.TooManyRequests)
                    .WithHeader("Retry-After", "60")
                    .WithBody("throttled")
            );

        await using var provider = _BuildProvider(options =>
        {
            options.AttemptTimeout.Timeout = TimeSpan.FromMilliseconds(200);
            options.CircuitBreaker.SamplingDuration = TimeSpan.FromMilliseconds(500);
            options.TotalRequestTimeout.Timeout = TimeSpan.FromMilliseconds(350);
        });

        // when
        await using var scope = provider.CreateAsyncScope();
        var broker = scope.ServiceProvider.GetRequiredService<IPaymobCashInBroker>();
        var result = await broker.GetOrderAsync("429", AbortToken);

        // then
        result.IsRejected.Should().BeTrue();
        result.Error!.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        result.Error.Body.Should().Be("throttled");

        var attempts = fixture
            .Server.FindLogEntries(Request.Create().WithPath("/ecommerce/orders/429").UsingGet())
            .ToList();
        attempts.Should().ContainSingle();
    }

    [Fact]
    public async Task should_not_retry_order_post_on_transient_failure()
    {
        // given - every /ecommerce/orders POST answers 503; the pipeline must keep unsafe methods non-retrying
        fixture
            .Server.Given(Request.Create().WithPath("/ecommerce/orders").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.ServiceUnavailable).WithBody("transient"));

        await using var provider = _BuildProvider();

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

        var attempts = fixture
            .Server.FindLogEntries(Request.Create().WithPath("/ecommerce/orders").UsingPost())
            .ToList();
        attempts.Should().ContainSingle("a failed CashIn POST must not be retried automatically");
    }

    [Fact]
    public async Task should_not_stall_on_long_http_date_retry_after_header_for_rate_limited_order_get()
    {
        // given - HTTP-date Retry-After 60 seconds past the response Date header
        var sentAt = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        fixture
            .Server.Given(Request.Create().WithPath("/ecommerce/orders/429-date").UsingGet())
            .RespondWith(
                Response
                    .Create()
                    .WithStatusCode(HttpStatusCode.TooManyRequests)
                    .WithHeader("Date", sentAt.ToString("R"))
                    .WithHeader("Retry-After", sentAt.AddMinutes(1).ToString("R"))
                    .WithBody("throttled-date")
            );

        await using var provider = _BuildProvider(options =>
        {
            options.AttemptTimeout.Timeout = TimeSpan.FromMilliseconds(200);
            options.CircuitBreaker.SamplingDuration = TimeSpan.FromMilliseconds(500);
            options.TotalRequestTimeout.Timeout = TimeSpan.FromMilliseconds(350);
        });

        // when
        await using var scope = provider.CreateAsyncScope();
        var broker = scope.ServiceProvider.GetRequiredService<IPaymobCashInBroker>();
        var result = await broker.GetOrderAsync("429-date", AbortToken);

        // then
        result.IsRejected.Should().BeTrue();
        result.Error!.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        result.Error.Body.Should().Be("throttled-date");

        var attempts = fixture
            .Server.FindLogEntries(Request.Create().WithPath("/ecommerce/orders/429-date").UsingGet())
            .ToList();
        attempts.Should().ContainSingle();
    }

    private ServiceProvider _BuildProvider(Action<HttpStandardResilienceOptions>? configureResilience = null)
    {
        var authenticator = Substitute.For<IPaymobCashInAuthenticator>();
        authenticator
            .GetAuthenticationTokenAsync(Arg.Any<CancellationToken>())
            .Returns(PaymobCashInResult.Succeeded("token"));

        var services = new ServiceCollection();
        services.AddPaymobCashIn(
            options =>
            {
                options.ApiBaseUrl = fixture.Server.Urls[0];
                options.ApiKey = "api-key";
                options.Hmac = "hmac-secret";
                options.SecretKey = "secret-key";
            },
            configureResilience: configureResilience
        );
        services.AddSingleton(authenticator);

        return services.BuildServiceProvider();
    }
}
