// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using Headless.Payments.Paymob.CashOut;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Polly;

namespace Tests;

/// <summary>
/// Pins the resilience contract of the registered CashOut client: a transient failure on the
/// disbursement POST (the money-moving call) must not be retried automatically, because Paymob's
/// <c>/disburse</c> endpoint has no idempotency key and a retry can pay out twice.
/// </summary>
public sealed class PaymobCashOutResilienceTests : TestBase
{
    private const string _BaseUrl = "https://paymob.test";

    [Fact]
    public async Task should_not_retry_disburse_post_on_transient_failure()
    {
        // given - every /disburse POST answers 503; a retrying pipeline would hit it more than once.
        var request = CashOutDisburseRequest.Vodafone(amount: 100m, phoneNumber: "01012345678");
        using var handler = new StubHttpMessageHandler(HttpStatusCode.ServiceUnavailable, "transient", "text/plain");
        await using var provider = _BuildProvider(handler);

        // when
        await using var scope = provider.CreateAsyncScope();
        var broker = scope.ServiceProvider.GetRequiredService<IPaymobCashOutBroker>();
        var result = await broker.DisburseAsync(request, AbortToken);

        // then - the first 503 surfaces as an unknown outcome and exactly one POST reached the wire.
        result.IsUnknown.Should().BeTrue();
        result.Error!.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);

        handler.Requests.Should().ContainSingle("a timed-out or failed payout POST must not be retried automatically");
        handler.Requests[0].Method.Should().Be(HttpMethod.Post);
        handler.Requests[0].RequestUri!.AbsolutePath.Should().Be("/disburse");
        handler.Requests[0].GetHeader("Authorization").Should().Be("Bearer token");
    }

    [Fact]
    public async Task should_retry_safe_budget_get_on_transient_failure()
    {
        // given - budget inquiry is a read; retrying it is safe and expected.
        using var handler = new StubHttpMessageHandler(HttpStatusCode.ServiceUnavailable, "transient", "text/plain");
        await using var provider = _BuildProvider(handler, _MakeRetryFast);

        // when
        await using var scope = provider.CreateAsyncScope();
        var broker = scope.ServiceProvider.GetRequiredService<IPaymobCashOutBroker>();
        var result = await broker.GetBudgetAsync(AbortToken);

        // then - still failing after retries, but the wire saw more than one attempt.
        result.IsUnknown.Should().BeTrue();
        handler.Requests.Should().HaveCountGreaterThan(1, "reads are safe to retry");
        handler
            .Requests.Should()
            .OnlyContain(r => r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath == "/budget/inquire/");
    }

    [Fact]
    public async Task should_not_stall_on_long_retry_after_header_for_rate_limited_budget_get()
    {
        // given - Paymob rate-limits budget inquiries to 5/min and may answer 429 with Retry-After: 60.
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
        var broker = scope.ServiceProvider.GetRequiredService<IPaymobCashOutBroker>();
        var result = await broker.GetBudgetAsync(AbortToken);

        // then - long Retry-After is returned promptly as Rejected (429) in a single attempt
        result.IsRejected.Should().BeTrue();
        result.Error!.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        result.Error.Body.Should().Be("throttled");

        handler.Requests.Should().ContainSingle();
        handler.Requests[0].Method.Should().Be(HttpMethod.Get);
        handler.Requests[0].RequestUri!.AbsolutePath.Should().Be("/budget/inquire/");
    }

    [Fact]
    public async Task should_not_stall_on_long_http_date_retry_after_header_for_rate_limited_budget_get()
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
        var broker = scope.ServiceProvider.GetRequiredService<IPaymobCashOutBroker>();
        var result = await broker.GetBudgetAsync(AbortToken);

        // then
        result.IsRejected.Should().BeTrue();
        result.Error!.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        result.Error.Body.Should().Be("throttled-date");

        handler.Requests.Should().ContainSingle();
        handler.Requests[0].Method.Should().Be(HttpMethod.Get);
        handler.Requests[0].RequestUri!.AbsolutePath.Should().Be("/budget/inquire/");
    }

    // The retry test checks attempt count rather than backoff pacing, so collapse the inter-attempt delay.
    private static void _MakeRetryFast(HttpStandardResilienceOptions options)
    {
        options.Retry.BackoffType = DelayBackoffType.Constant;
        options.Retry.UseJitter = false;
        options.Retry.Delay = TimeSpan.FromMilliseconds(5);
    }

    // Generous enough to absorb CI JIT/scheduling jitter on an in-memory stub, yet strictly below
    // PaymobCashOutResilience.MaxRetryAfter (5s) so an unguarded Retry-After wait times out promptly as Unknown.
    private static void _ConfigureBoundedRetryAfterTimeouts(HttpStandardResilienceOptions options)
    {
        options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(3);
        options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(7);
        options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(4);
    }

    private static ServiceProvider _BuildProvider(
        StubHttpMessageHandler handler,
        Action<HttpStandardResilienceOptions>? configureResilience = null
    )
    {
        var authenticator = Substitute.For<IPaymobCashOutAuthenticator>();
        authenticator.GetAccessTokenAsync(Arg.Any<CancellationToken>()).Returns(PaymobCashOutResult.Succeeded("token"));

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["ApiBaseUrl"] = _BaseUrl,
                    ["UserName"] = "username",
                    ["Password"] = "password",
                    ["ClientId"] = "client_id",
                    ["ClientSecret"] = "client_secret",
                }
            )
            .Build();

        var services = new ServiceCollection();

        services.AddPaymobCashOut(configuration, configureResilience: configureResilience);
        services.AddHttpClient(SetupPaymobCashOut.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        services.AddSingleton(authenticator);

        return services.BuildServiceProvider();
    }
}
