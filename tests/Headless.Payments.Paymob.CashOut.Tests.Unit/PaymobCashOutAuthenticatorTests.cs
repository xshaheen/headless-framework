// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Payments.Paymob.CashOut;
using Headless.Testing.Tests;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;

namespace Tests;

public sealed class PaymobCashOutAuthenticatorTests(PaymobCashOutFixture fixture)
    : TestBase,
        IClassFixture<PaymobCashOutFixture>
{
    private static readonly DateTimeOffset _ClockStart = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    protected override Faker Faker { get; set; } = CashOutTestData.CreateFaker();

    [Fact]
    public async Task should_post_password_grant_with_basic_auth_when_no_cached_token()
    {
        // given
        var (options, monitor) = _CreateOptions();
        var accessToken = CashOutTestData.Text(Faker);

        fixture
            .Server.Given(
                Request
                    .Create()
                    .WithPath("/o/token/")
                    .UsingPost()
                    .WithHeader("Authorization", _ExpectedBasicHeader(options))
                    .WithBody(_PasswordGrantBody(options))
            )
            .RespondWith(Response.Create().WithBody(_AuthJson(accessToken)));

        // when
        using var authenticator = _CreateAuthenticator(monitor);
        var result = await authenticator.GetAccessTokenAsync(AbortToken);

        // then
        result.Value.Should().Be(accessToken);
    }

    [Fact]
    public async Task should_return_cached_token_without_new_request_when_token_still_valid()
    {
        // given
        var (options, monitor) = _CreateOptions();
        var timeProvider = new FakeTimeProvider(_ClockStart);
        var accessToken = CashOutTestData.Text(Faker);
        var callCount = 0;

        fixture
            .Server.Given(Request.Create().WithPath("/o/token/").UsingPost().WithBody(_PasswordGrantBody(options)))
            .RespondWith(
                Response
                    .Create()
                    .WithBody(_ =>
                    {
                        Interlocked.Increment(ref callCount);
                        return _AuthJson(accessToken);
                    })
            );

        // when - second call still inside the refresh buffer (default 10 minutes)
        using var authenticator = _CreateAuthenticator(monitor, timeProvider);
        var first = await authenticator.GetAccessTokenAsync(AbortToken);
        timeProvider.Advance(TimeSpan.FromMinutes(9));
        var second = await authenticator.GetAccessTokenAsync(AbortToken);

        // then
        callCount.Should().Be(1);
        first.Value.Should().Be(accessToken);
        second.Value.Should().Be(accessToken);
    }

    [Fact]
    public async Task should_request_new_token_when_cached_token_expired()
    {
        // given
        var (options, monitor) = _CreateOptions();
        var timeProvider = new FakeTimeProvider(_ClockStart);
        var callCount = 0;

        fixture
            .Server.Given(Request.Create().WithPath("/o/token/").UsingPost().WithBody(_PasswordGrantBody(options)))
            .RespondWith(Response.Create().WithBody(_ => _AuthJson($"token-{Interlocked.Increment(ref callCount)}")));

        // when - second call after the refresh buffer elapsed
        using var authenticator = _CreateAuthenticator(monitor, timeProvider);
        var first = await authenticator.GetAccessTokenAsync(AbortToken);
        timeProvider.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        var second = await authenticator.GetAccessTokenAsync(AbortToken);

        // then
        callCount.Should().Be(2);
        first.Value.Should().Be("token-1");
        second.Value.Should().Be("token-2");
    }

    [Fact]
    public async Task should_make_single_token_request_when_concurrent_callers_race_on_empty_cache()
    {
        // given
        var (options, monitor) = _CreateOptions();
        var accessToken = CashOutTestData.Text(Faker);
        var callCount = 0;
        using var respond = new ManualResetEventSlim();

        fixture
            .Server.Given(Request.Create().WithPath("/o/token/").UsingPost().WithBody(_PasswordGrantBody(options)))
            .RespondWith(
                Response
                    .Create()
                    .WithBody(request =>
                    {
                        Interlocked.Increment(ref callCount);
                        // The server holds its answer until every caller has started, so the callers overlap.
                        _ = respond.Wait(TimeSpan.FromSeconds(30));
                        return _AuthJson(accessToken);
                    })
            );

        // when
        using var authenticator = _CreateAuthenticator(monitor);
        var tasks = Enumerable
            .Range(0, 10)
            .Select(_ => authenticator.GetAccessTokenAsync(AbortToken).AsTask())
            .ToArray();
        respond.Set();
        var results = await Task.WhenAll(tasks);

        // then - double-checked lock allows exactly one refresh call
        callCount.Should().Be(1);
        results.Select(r => r.Value).Should().AllBe(accessToken);
    }

    [Fact]
    public async Task should_discard_cached_token_when_options_change()
    {
        // given
        var (options, _) = _CreateOptions();
        var monitor = new ChangeableOptionsMonitor(options);
        var callCount = 0;

        fixture
            .Server.Given(Request.Create().WithPath("/o/token/").UsingPost().WithBody(_PasswordGrantBody(options)))
            .RespondWith(Response.Create().WithBody(_ => _AuthJson($"token-{Interlocked.Increment(ref callCount)}")));

        // when - options change (e.g. credential rotation) invalidates the cached token
        using var authenticator = _CreateAuthenticator(monitor);
        var first = await authenticator.GetAccessTokenAsync(AbortToken);
        monitor.Change(options);
        var second = await authenticator.GetAccessTokenAsync(AbortToken);

        // then
        callCount.Should().Be(2);
        first.Value.Should().Be("token-1");
        second.Value.Should().Be("token-2");
    }

    [Fact]
    public async Task should_return_rejected_with_status_and_body_when_token_request_fails()
    {
        // given
        var (options, monitor) = _CreateOptions();
        var body = CashOutTestData.Text(Faker);

        fixture
            .Server.Given(Request.Create().WithPath("/o/token/").UsingPost().WithBody(_PasswordGrantBody(options)))
            .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.Unauthorized).WithBody(body));

        // when
        using var authenticator = _CreateAuthenticator(monitor);
        var result = await authenticator.GetAccessTokenAsync(AbortToken);
        var retry = await authenticator.GetAccessTokenAsync(AbortToken);

        // then - the failure is reported, not cached, so the next call asks Paymob again
        result.IsRejected.Should().BeTrue();
        result.Error!.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        result.Error.Body.Should().Be(body);
        result.Error.Message.Should().Be("Paymob Cash Out - Paymob rejected the request with status code (401).");
        retry.IsRejected.Should().BeTrue();
        fixture
            .Server.FindLogEntries(
                Request.Create().WithPath("/o/token/").UsingPost().WithBody(_PasswordGrantBody(options))
            )
            .Should()
            .HaveCount(2);
    }

    [Fact]
    public async Task should_cache_new_access_token_when_refresh_token_exchanged()
    {
        // given
        var (options, monitor) = _CreateOptions();
        var refreshToken = CashOutTestData.Text(Faker);
        var accessToken = CashOutTestData.Text(Faker);
        var newRefreshToken = CashOutTestData.Text(Faker);
        var passwordGrantCalls = 0;

        fixture
            .Server.Given(
                Request
                    .Create()
                    .WithPath("/o/token")
                    .UsingPost()
                    .WithHeader("Authorization", _ExpectedBasicHeader(options))
                    .WithBody($"grant_type=refresh_token&refresh_token={refreshToken}")
            )
            .RespondWith(Response.Create().WithBody(_AuthJson(accessToken, newRefreshToken)));

        fixture
            .Server.Given(Request.Create().WithPath("/o/token/").UsingPost().WithBody(_PasswordGrantBody(options)))
            .RespondWith(
                Response
                    .Create()
                    .WithBody(_ =>
                    {
                        Interlocked.Increment(ref passwordGrantCalls);
                        return _AuthJson("unexpected");
                    })
            );

        // when
        using var authenticator = _CreateAuthenticator(monitor);
        var response = await authenticator.RefreshTokenAsync(refreshToken, AbortToken);
        var cached = await authenticator.GetAccessTokenAsync(AbortToken);

        // then - the refreshed token is cached, so no password-grant request is made
        response.Value!.AccessToken.Should().Be(accessToken);
        response.Value!.RefreshToken.Should().Be(newRefreshToken);
        cached.Value.Should().Be(accessToken);
        passwordGrantCalls.Should().Be(0);
    }

    [Fact]
    public async Task should_return_rejected_when_refresh_token_request_fails()
    {
        // given
        var (_, monitor) = _CreateOptions();
        var refreshToken = CashOutTestData.Text(Faker);
        var body = CashOutTestData.Text(Faker);

        fixture
            .Server.Given(
                Request
                    .Create()
                    .WithPath("/o/token")
                    .UsingPost()
                    .WithBody($"grant_type=refresh_token&refresh_token={refreshToken}")
            )
            .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.BadRequest).WithBody(body));

        // when
        using var authenticator = _CreateAuthenticator(monitor);
        var result = await authenticator.RefreshTokenAsync(refreshToken, AbortToken);

        // then
        result.IsRejected.Should().BeTrue();
        result.Error!.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        result.Error.Body.Should().Be(body);
    }

    [Fact]
    public async Task should_report_unknown_when_cancelled_after_token_request_sent()
    {
        // given
        var (options, monitor) = _CreateOptions();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);

        // The server cancels once it holds the request: a timer can fire before the request leaves on a busy machine.
        fixture
            .Server.Given(Request.Create().WithPath("/o/token/").UsingPost().WithBody(_PasswordGrantBody(options)))
            .RespondWith(
                Response
                    .Create()
                    .WithBody(_ =>
                    {
                        cts.Cancel();

                        return _AuthJson("late");
                    })
            );

        // when
        using var authenticator = _CreateAuthenticator(monitor);
        var result = await authenticator.GetAccessTokenAsync(cts.Token);

        // then - the request already left, so its outcome is unknown rather than a thrown cancellation
        result.IsUnknown.Should().BeTrue();
        result.Error!.Exception.Should().BeAssignableTo<OperationCanceledException>();
    }

    [Fact]
    public async Task should_throw_object_disposed_exception_when_used_after_dispose()
    {
        // given
        var (_, monitor) = _CreateOptions();
        var authenticator = _CreateAuthenticator(monitor);

        // when
        authenticator.Dispose();

        // then - empty cache forces the semaphore path, which is disposed
        var act = () => authenticator.GetAccessTokenAsync(AbortToken).AsTask();
        await act.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task should_throw_object_disposed_even_when_token_was_cached_and_allow_idempotent_dispose()
    {
        // given - populate cache before disposing
        var (options, monitor) = _CreateOptions();
        var accessToken = CashOutTestData.Text(Faker);

        fixture
            .Server.Given(Request.Create().WithPath("/o/token/").UsingPost().WithBody(_PasswordGrantBody(options)))
            .RespondWith(Response.Create().WithBody(_AuthJson(accessToken)));

        var authenticator = _CreateAuthenticator(monitor);
        (await authenticator.GetAccessTokenAsync(AbortToken)).IsSucceeded.Should().BeTrue();

        // when
        authenticator.Dispose();
        authenticator.Dispose();

        // then - fast path must not return the cached token after disposal
        var getAct = () => authenticator.GetAccessTokenAsync(AbortToken).AsTask();
        var refreshAct = () => authenticator.RefreshTokenAsync("refresh-token", AbortToken);
        await getAct.Should().ThrowAsync<ObjectDisposedException>();
        await refreshAct.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task should_expire_cached_token_on_monotonic_time_even_if_wall_clock_steps_backward()
    {
        // given
        var (options, monitor) = _CreateOptions();
        var timeProvider = new SkewingTimeProvider(_ClockStart);
        var callCount = 0;

        fixture
            .Server.Given(Request.Create().WithPath("/o/token/").UsingPost().WithBody(_PasswordGrantBody(options)))
            .RespondWith(Response.Create().WithBody(_ => _AuthJson($"token-{Interlocked.Increment(ref callCount)}")));

        // when - monotonic time passes the 10-minute buffer while wall clock jumps backward
        using var authenticator = _CreateAuthenticator(monitor, timeProvider);
        var first = await authenticator.GetAccessTokenAsync(AbortToken);
        timeProvider.AdvanceMonotonicAndStepWallClockBackward(TimeSpan.FromMinutes(11), TimeSpan.FromMinutes(30));
        var second = await authenticator.GetAccessTokenAsync(AbortToken);

        // then
        callCount.Should().Be(2);
        first.Value.Should().Be("token-1");
        second.Value.Should().Be("token-2");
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

    [Theory]
    [InlineData(300, 301)]
    [InlineData(0, 0)]
    public async Task should_honor_server_expires_in_when_shorter_than_token_refresh_buffer(
        int expiresInSeconds,
        int advanceSeconds
    )
    {
        // given
        var (options, monitor) = _CreateOptions();
        var timeProvider = new FakeTimeProvider(_ClockStart);
        var callCount = 0;

        fixture
            .Server.Given(Request.Create().WithPath("/o/token/").UsingPost().WithBody(_PasswordGrantBody(options)))
            .RespondWith(
                Response
                    .Create()
                    .WithBody(_ =>
                        _AuthJson($"token-{Interlocked.Increment(ref callCount)}", expiresIn: expiresInSeconds)
                    )
            );

        // when
        using var authenticator = _CreateAuthenticator(monitor, timeProvider);
        var first = await authenticator.GetAccessTokenAsync(AbortToken);
        if (advanceSeconds > 0)
        {
            timeProvider.Advance(TimeSpan.FromSeconds(advanceSeconds));
        }

        var second = await authenticator.GetAccessTokenAsync(AbortToken);

        // then
        callCount.Should().Be(2);
        first.Value.Should().Be("token-1");
        second.Value.Should().Be("token-2");
    }

    [Theory]
    [InlineData("""{"access_token":"","refresh_token":"r","scope":"s","token_type":"Bearer","expires_in":3600}""")]
    [InlineData("""{"access_token":"   ","refresh_token":"r","scope":"s","token_type":"Bearer","expires_in":3600}""")]
    [InlineData("""{"access_token":null,"refresh_token":"r","scope":"s","token_type":"Bearer","expires_in":3600}""")]
    public async Task should_return_unknown_and_cache_nothing_when_access_token_is_blank_or_null(string responseBody)
    {
        // given
        var (options, monitor) = _CreateOptions();
        var callCount = 0;

        fixture
            .Server.Given(Request.Create().WithPath("/o/token/").UsingPost().WithBody(_PasswordGrantBody(options)))
            .RespondWith(
                Response
                    .Create()
                    .WithBody(_ =>
                    {
                        Interlocked.Increment(ref callCount);
                        return responseBody;
                    })
            );

        // when
        using var authenticator = _CreateAuthenticator(monitor);
        var first = await authenticator.GetAccessTokenAsync(AbortToken);
        var second = await authenticator.GetAccessTokenAsync(AbortToken);

        // then
        first.IsUnknown.Should().BeTrue();
        second.IsUnknown.Should().BeTrue();
        callCount.Should().Be(2);
    }

    [Fact]
    public async Task should_not_cache_stale_token_when_options_change_during_in_flight_fetch()
    {
        // given
        var (optionsV1, _) = _CreateOptions();
        var (optionsV2, _) = _CreateOptions();
        var monitor = new ChangeableOptionsMonitor(optionsV1);
        using var requestReceived = new ManualResetEventSlim();
        using var releaseV1 = new ManualResetEventSlim();

        fixture
            .Server.Given(Request.Create().WithPath("/o/token/").UsingPost().WithBody(_PasswordGrantBody(optionsV1)))
            .RespondWith(
                Response
                    .Create()
                    .WithBody(request =>
                    {
                        requestReceived.Set();
                        _ = releaseV1.Wait(TimeSpan.FromSeconds(30));
                        return _AuthJson("stale-v1");
                    })
            );

        fixture
            .Server.Given(Request.Create().WithPath("/o/token/").UsingPost().WithBody(_PasswordGrantBody(optionsV2)))
            .RespondWith(Response.Create().WithBody(_AuthJson("fresh-v2")));

        // when
        using var authenticator = _CreateAuthenticator(monitor);
        var firstTask = authenticator.GetAccessTokenAsync(AbortToken).AsTask();
        requestReceived.Wait(TimeSpan.FromSeconds(30), AbortToken).Should().BeTrue();
        monitor.Change(optionsV2);
        releaseV1.Set();
        _ = await firstTask;

        var afterRotation = await authenticator.GetAccessTokenAsync(AbortToken);

        // then
        afterRotation.IsSucceeded.Should().BeTrue();
        afterRotation.Value.Should().Be("fresh-v2");
    }

    private (PaymobCashOutOptions options, IOptionsMonitor<PaymobCashOutOptions> monitor) _CreateOptions()
    {
        var options = new PaymobCashOutOptions
        {
            ApiBaseUrl = fixture.Server.Urls[0],
            UserName = CashOutTestData.Text(Faker),
            Password = CashOutTestData.Text(Faker),
            ClientId = CashOutTestData.Text(Faker),
            ClientSecret = CashOutTestData.Text(Faker),
        };

        var monitor = Substitute.For<IOptionsMonitor<PaymobCashOutOptions>>();
        monitor.CurrentValue.Returns(options);

        return (options, monitor);
    }

    private PaymobCashOutAuthenticator _CreateAuthenticator(
        IOptionsMonitor<PaymobCashOutOptions> monitor,
        TimeProvider? timeProvider = null
    )
    {
        return new PaymobCashOutAuthenticator(
            fixture.HttpClientFactory,
            timeProvider ?? new FakeTimeProvider(_ClockStart),
            monitor
        );
    }

    private static string _PasswordGrantBody(PaymobCashOutOptions options)
    {
        return $"grant_type=password&username={options.UserName}&password={options.Password}";
    }

    private static string _ExpectedBasicHeader(PaymobCashOutOptions options)
    {
        return "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ClientId}:{options.ClientSecret}"));
    }

    private static string _AuthJson(string accessToken, string refreshToken = "refresh-token", int expiresIn = 3600)
    {
        var response = new CashOutAuthenticationResponse
        {
            AccessToken = accessToken,
            RefreshToken = refreshToken,
            Scope = "read write",
            TokenType = "Bearer",
            ExpiresIn = expiresIn,
        };

        return JsonSerializer.Serialize(response);
    }

    private sealed class ChangeableOptionsMonitor(PaymobCashOutOptions initial) : IOptionsMonitor<PaymobCashOutOptions>
    {
        private readonly List<Action<PaymobCashOutOptions, string?>> _listeners = [];

        public PaymobCashOutOptions CurrentValue { get; private set; } = initial;

        public PaymobCashOutOptions Get(string? name)
        {
            return CurrentValue;
        }

        public IDisposable? OnChange(Action<PaymobCashOutOptions, string?> listener)
        {
            _listeners.Add(listener);

            return null;
        }

        public void Change(PaymobCashOutOptions value)
        {
            CurrentValue = value;

            foreach (var listener in _listeners)
            {
                listener(value, null);
            }
        }
    }
}
