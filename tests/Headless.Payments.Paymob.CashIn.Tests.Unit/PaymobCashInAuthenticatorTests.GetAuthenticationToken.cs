// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Payments.Paymob.CashIn;
using Humanizer;
using Microsoft.Extensions.Time.Testing;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;

namespace Tests;

public sealed partial class PaymobCashInAuthenticatorTests
{
    [Fact]
    public async Task should_request_new_token_when_cache_token_expired()
    {
        // given
        var timeProvider = new FakeTimeProvider(_ClockStart);
        _SetupRandomResponse();

        // when
        using var authenticator = new PaymobCashInAuthenticator(
            fixture.HttpClientFactory,
            timeProvider,
            fixture.OptionsAccessor
        );
        var result1 = await authenticator.GetAuthenticationTokenAsync(AbortToken);
        timeProvider.Advance(61.Minutes());
        var result2 = await authenticator.GetAuthenticationTokenAsync(AbortToken);

        // then
        result1.Value.Should().NotBe(result2.Value);
    }

    [Fact]
    public async Task should_cache_token_fo_an_hour_when_success()
    {
        // given
        var timeProvider = new FakeTimeProvider(_ClockStart);
        _SetupRandomResponse();

        // when
        using var authenticator = new PaymobCashInAuthenticator(
            fixture.HttpClientFactory,
            timeProvider,
            fixture.OptionsAccessor
        );
        var result1 = await authenticator.GetAuthenticationTokenAsync(AbortToken);
        timeProvider.Advance(50.Minutes());
        var result2 = await authenticator.GetAuthenticationTokenAsync(AbortToken);

        // then
        result1.Value.Should().Be(result2.Value);
    }

    [Fact]
    public async Task should_expire_cached_token_on_monotonic_time_even_if_wall_clock_steps_backward()
    {
        // given
        var timeProvider = new SkewingTimeProvider(_ClockStart);
        _SetupRandomResponse();

        // when - monotonic clock advances past the 55-minute buffer while wall clock steps backward (NTP adjustment)
        using var authenticator = new PaymobCashInAuthenticator(
            fixture.HttpClientFactory,
            timeProvider,
            fixture.OptionsAccessor
        );
        var result1 = await authenticator.GetAuthenticationTokenAsync(AbortToken);
        timeProvider.AdvanceMonotonicAndStepWallClockBackward(56.Minutes(), 10.Minutes());
        var result2 = await authenticator.GetAuthenticationTokenAsync(AbortToken);

        // then
        result2.Value.Should().NotBe(result1.Value);
    }

    private sealed class SkewingTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _utcNow = start;
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public override long GetTimestamp() => _timestamp;

        public void AdvanceMonotonicAndStepWallClockBackward(TimeSpan monotonicDelta, TimeSpan wallStepBack)
        {
            _timestamp += monotonicDelta.Ticks;
            _utcNow -= wallStepBack;
        }
    }

    private void _SetupRandomResponse()
    {
        var apiKey = CashInTestData.Text(Faker);
        var config = fixture.CashInOptions with { ApiKey = apiKey };
        fixture.OptionsAccessor.CurrentValue.Returns(config);
        var request = new CashInAuthenticationTokenRequest { ApiKey = apiKey };
        var requestJson = JsonSerializer.Serialize(request);

        fixture
            .Server.Given(Request.Create().WithPath("/auth/tokens").UsingPost().WithBody(requestJson))
            .RespondWith(Response.Create().WithBody(_ => _GetTokenResponseJson()));
    }

    private string _GetTokenResponseJson()
    {
        // var fixture = new Fixture();
        var response = CashInTestData.AuthenticationTokenResponse(Faker);
        return JsonSerializer.Serialize(response);
    }
}
