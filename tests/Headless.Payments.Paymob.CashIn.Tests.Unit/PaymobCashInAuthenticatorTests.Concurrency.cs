// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Payments.Paymob.CashIn;
using Microsoft.Extensions.Time.Testing;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;

namespace Tests;

public sealed partial class PaymobCashInAuthenticatorTests
{
    [Fact]
    public async Task should_make_single_api_call_when_concurrent_requests_with_expired_token()
    {
        // given
        var timeProvider = new FakeTimeProvider(_ClockStart);
        var callCount = 0;
        using var respond = new ManualResetEventSlim();
        var apiKey = CashInTestData.Text(Faker);
        var token = CashInTestData.Text(Faker);
        var config = fixture.CashInOptions with { ApiKey = apiKey };
        fixture.OptionsAccessor.CurrentValue.Returns(config);
        var request = new CashInAuthenticationTokenRequest { ApiKey = apiKey };
        var requestJson = JsonSerializer.Serialize(request);

        fixture
            .Server.Given(Request.Create().WithPath("/auth/tokens").UsingPost().WithBody(requestJson))
            .RespondWith(
                Response
                    .Create()
                    .WithBody(request =>
                    {
                        Interlocked.Increment(ref callCount);
                        // The server holds its answer until every caller has started, so the callers overlap.
                        _ = respond.Wait(TimeSpan.FromSeconds(30));
                        var response = new CashInAuthenticationTokenResponse { Token = token };
                        return JsonSerializer.Serialize(response);
                    })
            );

        // when
        using var authenticator = new PaymobCashInAuthenticator(
            fixture.HttpClientFactory,
            timeProvider,
            fixture.OptionsAccessor
        );
        var tasks = Enumerable.Range(0, 10).Select(_ => authenticator.GetAuthenticationTokenAsync().AsTask()).ToArray();
        respond.Set();
        var results = await Task.WhenAll(tasks);

        // then
        callCount.Should().Be(1);
        results.Select(r => r.Value).Should().AllBe(token);
    }

    [Fact]
    public async Task should_return_cached_token_when_valid_during_concurrent_requests()
    {
        // given
        var timeProvider = new FakeTimeProvider(_ClockStart);
        var callCount = 0;
        var apiKey = CashInTestData.Text(Faker);
        var token = CashInTestData.Text(Faker);
        var config = fixture.CashInOptions with { ApiKey = apiKey };
        fixture.OptionsAccessor.CurrentValue.Returns(config);
        var request = new CashInAuthenticationTokenRequest { ApiKey = apiKey };
        var requestJson = JsonSerializer.Serialize(request);

        fixture
            .Server.Given(Request.Create().WithPath("/auth/tokens").UsingPost().WithBody(requestJson))
            .RespondWith(
                Response
                    .Create()
                    .WithBody(_ =>
                    {
                        Interlocked.Increment(ref callCount);
                        var response = new CashInAuthenticationTokenResponse { Token = token };
                        return JsonSerializer.Serialize(response);
                    })
            );

        // when - first call to populate cache
        using var authenticator = new PaymobCashInAuthenticator(
            fixture.HttpClientFactory,
            timeProvider,
            fixture.OptionsAccessor
        );

        await authenticator.GetAuthenticationTokenAsync(AbortToken);

        // reset counter and make concurrent requests
        callCount = 0;
        var tasks = Enumerable.Range(0, 10).Select(_ => authenticator.GetAuthenticationTokenAsync().AsTask());
        var results = await Task.WhenAll(tasks);

        // then - no additional API calls should be made
        callCount.Should().Be(0);
        results.Select(r => r.Value).Should().AllBe(token);
    }

    [Fact]
    public async Task should_report_unknown_when_cancelled_after_token_request_sent()
    {
        // given
        var timeProvider = new FakeTimeProvider(_ClockStart);
        var apiKey = CashInTestData.Text(Faker);
        var config = fixture.CashInOptions with { ApiKey = apiKey };
        fixture.OptionsAccessor.CurrentValue.Returns(config);
        var request = new CashInAuthenticationTokenRequest { ApiKey = apiKey };
        var requestJson = JsonSerializer.Serialize(request);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);

        // The server cancels once it holds the request: a timer can fire before the request leaves on a busy machine.
        fixture
            .Server.Given(Request.Create().WithPath("/auth/tokens").UsingPost().WithBody(requestJson))
            .RespondWith(
                Response
                    .Create()
                    .WithBody(_ =>
                    {
                        cts.Cancel();
                        var response = CashInTestData.AuthenticationTokenResponse(Faker);
                        return JsonSerializer.Serialize(response);
                    })
            );

        // when
        using var authenticator = new PaymobCashInAuthenticator(
            fixture.HttpClientFactory,
            timeProvider,
            fixture.OptionsAccessor
        );

        var token = cts.Token;

        // then
        // the request already left, so its outcome is unknown rather than a thrown cancellation
        var result = await authenticator.GetAuthenticationTokenAsync(token);
        result.IsUnknown.Should().BeTrue();
        result.Error!.Exception.Should().BeAssignableTo<OperationCanceledException>();
    }

    [Fact]
    public async Task should_dispose_semaphore_when_disposed()
    {
        // given
        var timeProvider = new FakeTimeProvider(_ClockStart);
        var authenticator = new PaymobCashInAuthenticator(
            fixture.HttpClientFactory,
            timeProvider,
            fixture.OptionsAccessor
        );

        // when
        authenticator.Dispose();

        // then - subsequent calls should throw ObjectDisposedException
        var act = () => authenticator.GetAuthenticationTokenAsync().AsTask();
        await act.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task should_throw_object_disposed_even_when_token_was_cached_and_allow_idempotent_dispose()
    {
        // given - populate cache before disposing
        var timeProvider = new FakeTimeProvider(_ClockStart);
        var apiKey = CashInTestData.Text(Faker);
        var token = CashInTestData.Text(Faker);
        var config = fixture.CashInOptions with { ApiKey = apiKey };
        fixture.OptionsAccessor.CurrentValue.Returns(config);
        var requestJson = JsonSerializer.Serialize(new CashInAuthenticationTokenRequest { ApiKey = apiKey });

        fixture
            .Server.Given(Request.Create().WithPath("/auth/tokens").UsingPost().WithBody(requestJson))
            .RespondWith(
                Response
                    .Create()
                    .WithBody(JsonSerializer.Serialize(new CashInAuthenticationTokenResponse { Token = token }))
            );

        var authenticator = new PaymobCashInAuthenticator(
            fixture.HttpClientFactory,
            timeProvider,
            fixture.OptionsAccessor
        );
        (await authenticator.GetAuthenticationTokenAsync(AbortToken)).IsSucceeded.Should().BeTrue();

        // when
        authenticator.Dispose();
        authenticator.Dispose();

        // then - fast path must not return the cached token after disposal
        var getAct = () => authenticator.GetAuthenticationTokenAsync(AbortToken).AsTask();
        var requestAct = () => authenticator.RequestAuthenticationTokenAsync(AbortToken);
        await getAct.Should().ThrowAsync<ObjectDisposedException>();
        await requestAct.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task should_not_cache_stale_token_when_options_change_during_in_flight_fetch()
    {
        // given
        var timeProvider = new FakeTimeProvider(_ClockStart);
        var keyV1 = CashInTestData.Text(Faker);
        var keyV2 = CashInTestData.Text(Faker);
        var optionsV1 = fixture.CashInOptions with { ApiKey = keyV1 };
        var optionsV2 = fixture.CashInOptions with { ApiKey = keyV2 };
        var monitor = new ChangeableCashInOptionsMonitor(optionsV1);
        using var requestReceived = new ManualResetEventSlim();
        using var releaseV1 = new ManualResetEventSlim();

        fixture
            .Server.Given(
                Request
                    .Create()
                    .WithPath("/auth/tokens")
                    .UsingPost()
                    .WithBody(JsonSerializer.Serialize(new CashInAuthenticationTokenRequest { ApiKey = keyV1 }))
            )
            .RespondWith(
                Response
                    .Create()
                    .WithBody(request =>
                    {
                        requestReceived.Set();
                        _ = releaseV1.Wait(TimeSpan.FromSeconds(30));
                        return JsonSerializer.Serialize(new CashInAuthenticationTokenResponse { Token = "stale-v1" });
                    })
            );

        fixture
            .Server.Given(
                Request
                    .Create()
                    .WithPath("/auth/tokens")
                    .UsingPost()
                    .WithBody(JsonSerializer.Serialize(new CashInAuthenticationTokenRequest { ApiKey = keyV2 }))
            )
            .RespondWith(
                Response
                    .Create()
                    .WithBody(JsonSerializer.Serialize(new CashInAuthenticationTokenResponse { Token = "fresh-v2" }))
            );

        // when - rotate credentials while v1 token fetch is still in flight
        using var authenticator = new PaymobCashInAuthenticator(fixture.HttpClientFactory, timeProvider, monitor);
        var firstTask = authenticator.GetAuthenticationTokenAsync(AbortToken).AsTask();
        requestReceived.Wait(TimeSpan.FromSeconds(30), AbortToken).Should().BeTrue();
        monitor.Change(optionsV2);
        releaseV1.Set();
        _ = await firstTask;

        var afterRotation = await authenticator.GetAuthenticationTokenAsync(AbortToken);

        // then - cache must not serve stale-v1 after rotation
        afterRotation.IsSucceeded.Should().BeTrue();
        afterRotation.Value.Should().Be("fresh-v2");
    }

    private sealed class ChangeableCashInOptionsMonitor(PaymobCashInOptions initial)
        : Microsoft.Extensions.Options.IOptionsMonitor<PaymobCashInOptions>
    {
        private readonly List<Action<PaymobCashInOptions, string?>> _listeners = [];

        public PaymobCashInOptions CurrentValue { get; private set; } = initial;

        public PaymobCashInOptions Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<PaymobCashInOptions, string?> listener)
        {
            _listeners.Add(listener);
            return null;
        }

        public void Change(PaymobCashInOptions value)
        {
            CurrentValue = value;

            foreach (var listener in _listeners)
            {
                listener(value, null);
            }
        }
    }
}
