// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Payments.Paymob.CashOut;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;

namespace Tests;

/// <summary>
/// Pins the resilience contract of the registered CashOut client: a transient failure on the
/// disbursement POST (the money-moving call) must not be retried automatically, because Paymob's
/// <c>/disburse</c> endpoint has no idempotency key and a retry can pay out twice.
/// </summary>
public sealed class PaymobCashOutResilienceTests(PaymobCashOutFixture fixture)
    : TestBase,
        IClassFixture<PaymobCashOutFixture>
{
    [Fact]
    public async Task should_not_retry_disburse_post_on_transient_failure()
    {
        // given - every /disburse POST answers 503; a retrying pipeline would hit it more than once.
        var request = CashOutDisburseRequest.Vodafone(amount: 100m, phoneNumber: "01012345678");

        fixture
            .Server.Given(
                Request.Create().WithPath("/disburse").UsingPost().WithHeader("Authorization", "Bearer token")
            )
            .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.ServiceUnavailable).WithBody("transient"));

        await using var provider = _BuildProvider();

        // when
        await using var scope = provider.CreateAsyncScope();
        var broker = scope.ServiceProvider.GetRequiredService<IPaymobCashOutBroker>();
        var result = await broker.DisburseAsync(request, AbortToken);

        // then - the first 503 surfaces as an unknown outcome and exactly one POST reached the wire.
        result.IsUnknown.Should().BeTrue();
        result.Error!.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);

        var attempts = fixture.Server.FindLogEntries(Request.Create().WithPath("/disburse").UsingPost()).ToList();

        attempts.Should().ContainSingle("a timed-out or failed payout POST must not be retried automatically");
    }

    [Fact]
    public async Task should_retry_safe_budget_get_on_transient_failure()
    {
        // given - budget inquiry is a read; retrying it is safe and expected.
        fixture
            .Server.Given(Request.Create().WithPath("/budget/inquire/").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.ServiceUnavailable).WithBody("transient"));

        await using var provider = _BuildProvider();

        // when
        await using var scope = provider.CreateAsyncScope();
        var broker = scope.ServiceProvider.GetRequiredService<IPaymobCashOutBroker>();
        var result = await broker.GetBudgetAsync(AbortToken);

        // then - still failing after retries, but the wire saw more than one attempt.
        result.IsUnknown.Should().BeTrue();

        var attempts = fixture.Server.FindLogEntries(Request.Create().WithPath("/budget/inquire/").UsingGet()).ToList();

        attempts.Should().HaveCountGreaterThan(1, "reads are safe to retry");
    }

    [Fact]
    public async Task should_not_stall_on_long_retry_after_header_for_rate_limited_budget_get()
    {
        // given - Paymob rate-limits budget inquiries to 5/min and may answer 429 with Retry-After: 60.
        // A short TotalRequestTimeout ensures that waiting on Retry-After: 60 surfaces immediately as Unknown
        // on unpatched pipelines instead of blocking the test for 30 seconds.
        const string prefix = "/retry-after-delta";
        fixture
            .Server.Given(Request.Create().WithPath($"{prefix}/budget/inquire/").UsingGet())
            .RespondWith(
                Response
                    .Create()
                    .WithStatusCode(HttpStatusCode.TooManyRequests)
                    .WithHeader("Retry-After", "60")
                    .WithBody("throttled")
            );

        await using var provider = _BuildProvider(
            options =>
            {
                options.AttemptTimeout.Timeout = TimeSpan.FromMilliseconds(200);
                options.CircuitBreaker.SamplingDuration = TimeSpan.FromMilliseconds(500);
                options.TotalRequestTimeout.Timeout = TimeSpan.FromMilliseconds(350);
            },
            prefix
        );

        // when
        await using var scope = provider.CreateAsyncScope();
        var broker = scope.ServiceProvider.GetRequiredService<IPaymobCashOutBroker>();
        var result = await broker.GetBudgetAsync(AbortToken);

        // then - long Retry-After is returned promptly as Rejected (429) in a single attempt
        result.IsRejected.Should().BeTrue();
        result.Error!.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        result.Error.Body.Should().Be("throttled");

        var attempts = fixture
            .Server.FindLogEntries(Request.Create().WithPath($"{prefix}/budget/inquire/").UsingGet())
            .ToList();
        attempts.Should().ContainSingle();
    }

    [Fact]
    public async Task should_not_stall_on_long_http_date_retry_after_header_for_rate_limited_budget_get()
    {
        // given - HTTP-date Retry-After 60 seconds past the response Date header
        const string prefix = "/retry-after-date";
        var sentAt = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        fixture
            .Server.Given(Request.Create().WithPath($"{prefix}/budget/inquire/").UsingGet())
            .RespondWith(
                Response
                    .Create()
                    .WithStatusCode(HttpStatusCode.TooManyRequests)
                    .WithHeader("Date", sentAt.ToString("R"))
                    .WithHeader("Retry-After", sentAt.AddMinutes(1).ToString("R"))
                    .WithBody("throttled-date")
            );

        await using var provider = _BuildProvider(
            options =>
            {
                options.AttemptTimeout.Timeout = TimeSpan.FromMilliseconds(200);
                options.CircuitBreaker.SamplingDuration = TimeSpan.FromMilliseconds(500);
                options.TotalRequestTimeout.Timeout = TimeSpan.FromMilliseconds(350);
            },
            prefix
        );

        // when
        await using var scope = provider.CreateAsyncScope();
        var broker = scope.ServiceProvider.GetRequiredService<IPaymobCashOutBroker>();
        var result = await broker.GetBudgetAsync(AbortToken);

        // then
        result.IsRejected.Should().BeTrue();
        result.Error!.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        result.Error.Body.Should().Be("throttled-date");

        var attempts = fixture
            .Server.FindLogEntries(Request.Create().WithPath($"{prefix}/budget/inquire/").UsingGet())
            .ToList();
        attempts.Should().ContainSingle();
    }

    private ServiceProvider _BuildProvider(
        Action<Microsoft.Extensions.Http.Resilience.HttpStandardResilienceOptions>? configureResilience = null,
        string pathPrefix = ""
    )
    {
        var authenticator = Substitute.For<IPaymobCashOutAuthenticator>();
        authenticator.GetAccessTokenAsync(Arg.Any<CancellationToken>()).Returns(PaymobCashOutResult.Succeeded("token"));

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["ApiBaseUrl"] = $"{fixture.Server.Urls[0]}{pathPrefix}",
                    ["UserName"] = "username",
                    ["Password"] = "password",
                    ["ClientId"] = "client_id",
                    ["ClientSecret"] = "client_secret",
                }
            )
            .Build();

        var services = new ServiceCollection();

        services.AddPaymobCashOut(configuration, configureResilience: configureResilience);
        services.AddSingleton(authenticator);

        return services.BuildServiceProvider();
    }
}
