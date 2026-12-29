// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers.Text;
using System.Net;
using System.Net.Sockets;
using Headless.Hosting;
using Headless.Sms;
using Headless.Sms.Cequens;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;

namespace Tests;

public sealed class CequensSmsSenderTests : TestBase, IClassFixture<SmsWireMockFixture>
{
    private readonly SmsWireMockFixture _fixture;

    public CequensSmsSenderTests(SmsWireMockFixture fixture)
    {
        _fixture = fixture;
        _fixture.Reset();
    }

    private CequensSmsSender _CreateSender(FakeTimeProvider time, string? staticToken = null)
    {
        var options = new OptionsMonitorWrapper<CequensSmsOptions>(
            new CequensSmsOptions
            {
                SingleSmsEndpoint = $"{_fixture.BaseUrl}/sms",
                TokenEndpoint = $"{_fixture.BaseUrl}/auth",
                ApiKey = "api-key",
                UserName = "user",
                SenderName = "SENDER",
                Token = staticToken,
            }
        );

        return new CequensSmsSender(
            _fixture.HttpClientFactory,
            SetupCequens.HttpClientName,
            time,
            options,
            optionsName: null,
            NullLogger<CequensSmsSender>.Instance
        );
    }

    private void _StubTokenOk(string token)
    {
        _fixture
            .Server.Given(Request.Create().WithPath("/auth").UsingPost())
            .RespondWith(
                Response
                    .Create()
                    .WithStatusCode(HttpStatusCode.OK)
                    .WithBody($"{{\"data\":{{\"access_token\":\"{token}\"}}}}")
            );
    }

    private void _StubTokenError()
    {
        _fixture
            .Server.Given(Request.Create().WithPath("/auth").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.InternalServerError).WithBody("down"));
    }

    private void _StubSendOk()
    {
        _fixture
            .Server.Given(Request.Create().WithPath("/sms").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.OK).WithBody("{}"));
    }

    private int _TokenCalls()
    {
        return _fixture.Server.FindLogEntries(Request.Create().WithPath("/auth").UsingPost()).Count;
    }

    private int _SendCalls()
    {
        return _fixture.Server.FindLogEntries(Request.Create().WithPath("/sms").UsingPost()).Count;
    }

    [Fact]
    public async Task should_send_successfully_and_cache_the_token_across_sends()
    {
        var time = new FakeTimeProvider();
        _StubTokenOk("tok-1");
        _StubSendOk();
        using var sender = _CreateSender(time);

        var first = await sender.SendAsync(SmsRequests.Single(), AbortToken);
        var second = await sender.SendAsync(SmsRequests.Single(), AbortToken);

        first.Success.Should().BeTrue();
        second.Success.Should().BeTrue();
        _TokenCalls().Should().Be(1); // fetched once, reused for the second send
        _SendCalls().Should().Be(2);
    }

    [Fact]
    public async Task should_invalidate_the_token_and_retry_on_unauthorized()
    {
        var time = new FakeTimeProvider();
        _StubTokenOk("tok");

        const string scenario = "auth-retry";
        _fixture
            .Server.Given(Request.Create().WithPath("/sms").UsingPost())
            .InScenario(scenario)
            .WillSetStateTo("retried")
            .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.Unauthorized).WithBody("unauthorized"));
        _fixture
            .Server.Given(Request.Create().WithPath("/sms").UsingPost())
            .InScenario(scenario)
            .WhenStateIs("retried")
            .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.OK).WithBody("{}"));

        using var sender = _CreateSender(time);

        var result = await sender.SendAsync(SmsRequests.Single(), AbortToken);

        result.Success.Should().BeTrue();
        _TokenCalls().Should().Be(2); // initial fetch + re-auth after the 401
        _SendCalls().Should().Be(2); // 401, then the retry succeeds
    }

    [Fact]
    public async Task should_use_static_token_without_calling_token_endpoint_when_sign_in_fails()
    {
        var time = new FakeTimeProvider();
        _StubTokenError();
        _StubSendOk();
        using var sender = _CreateSender(time, staticToken: "static-fallback");

        var result = await sender.SendAsync(SmsRequests.Single(), AbortToken);

        result.Success.Should().BeTrue();
        _TokenCalls().Should().Be(0);
    }

    [Fact]
    public async Task should_use_static_token_without_calling_token_endpoint_even_when_sign_in_succeeds()
    {
        var time = new FakeTimeProvider();
        _StubTokenOk("dynamic-token");
        _StubSendOk();
        using var sender = _CreateSender(time, staticToken: "static-token");

        var result = await sender.SendAsync(SmsRequests.Single(), AbortToken);

        result.Success.Should().BeTrue();
        _TokenCalls().Should().Be(0);
        var sendEntry = _fixture
            .Server.FindLogEntries(Request.Create().WithPath("/sms").UsingPost())
            .Should()
            .ContainSingle()
            .Subject;
        sendEntry.RequestMessage!.Headers!["Authorization"].Should().ContainSingle("Bearer static-token");
    }

    [Fact]
    public async Task should_not_retry_on_unauthorized_when_using_static_token()
    {
        var time = new FakeTimeProvider();
        _StubTokenOk("dynamic-token");
        _fixture
            .Server.Given(Request.Create().WithPath("/sms").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.Unauthorized).WithBody("unauthorized"));
        using var sender = _CreateSender(time, staticToken: "static-token");

        var result = await sender.SendAsync(SmsRequests.Single(), AbortToken);

        result.Success.Should().BeFalse();
        result.FailureKind.Should().Be(SmsFailureKind.AuthFailure);
        _TokenCalls().Should().Be(0);
        _SendCalls().Should().Be(1);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, SmsFailureKind.AuthFailure)]
    [InlineData(HttpStatusCode.Forbidden, SmsFailureKind.AuthFailure)]
    [InlineData(HttpStatusCode.TooManyRequests, SmsFailureKind.RateLimited)]
    [InlineData(HttpStatusCode.InternalServerError, SmsFailureKind.Unknown)]
    [InlineData(HttpStatusCode.ServiceUnavailable, SmsFailureKind.Unknown)]
    public async Task should_classify_token_endpoint_http_errors(HttpStatusCode statusCode, SmsFailureKind expectedKind)
    {
        var time = new FakeTimeProvider();
        _fixture
            .Server.Given(Request.Create().WithPath("/auth").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(statusCode).WithBody("error"));
        using var sender = _CreateSender(time);

        var result = await sender.SendAsync(SmsRequests.Single(), AbortToken);

        result.Success.Should().BeFalse();
        result.FailureKind.Should().Be(expectedKind);
    }

    [Fact]
    public async Task should_classify_token_endpoint_transport_fault_as_transient()
    {
        var time = new FakeTimeProvider();
        var options = new OptionsMonitorWrapper<CequensSmsOptions>(
            new CequensSmsOptions
            {
                SingleSmsEndpoint = "https://sms.example.test/sms",
                TokenEndpoint = "https://sms.example.test/auth",
                ApiKey = "api-key",
                UserName = "user",
                SenderName = "SENDER",
            }
        );
        using var sender = new CequensSmsSender(
            new ThrowingHttpClientFactory(
                new HttpRequestException(
                    HttpRequestError.ConnectionError,
                    "Connection refused",
                    new SocketException((int)SocketError.ConnectionRefused)
                )
            ),
            SetupCequens.HttpClientName,
            time,
            options,
            optionsName: null,
            NullLogger<CequensSmsSender>.Instance
        );

        var result = await sender.SendAsync(SmsRequests.Single(), AbortToken);

        result.Success.Should().BeFalse();
        result.FailureKind.Should().Be(SmsFailureKind.Transient);
    }

    [Fact]
    public async Task should_not_cache_empty_access_token()
    {
        var time = new FakeTimeProvider();
        const string scenario = "empty-token";
        _fixture
            .Server.Given(Request.Create().WithPath("/auth").UsingPost())
            .InScenario(scenario)
            .WillSetStateTo("valid")
            .RespondWith(
                Response.Create().WithStatusCode(HttpStatusCode.OK).WithBody("""{"data":{"access_token":""}}""")
            );
        _fixture
            .Server.Given(Request.Create().WithPath("/auth").UsingPost())
            .InScenario(scenario)
            .WhenStateIs("valid")
            .RespondWith(
                Response
                    .Create()
                    .WithStatusCode(HttpStatusCode.OK)
                    .WithBody("""{"data":{"access_token":"tok-valid"}}""")
            );
        _StubSendOk();
        using var sender = _CreateSender(time);

        var first = await sender.SendAsync(SmsRequests.Single(), AbortToken);
        var second = await sender.SendAsync(SmsRequests.Single(), AbortToken);

        first.Success.Should().BeFalse();
        first.FailureKind.Should().Be(SmsFailureKind.AuthFailure);
        second.Success.Should().BeTrue();
        _TokenCalls().Should().Be(2);
    }

    [Theory]
    [InlineData(-60, false)]
    [InlineData(20, false)]
    [InlineData(20, true)]
    public async Task should_not_cache_expired_or_short_lived_jwt_for_ten_minutes(
        long expOffsetSeconds,
        bool expAsString
    )
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var exp = time.GetUtcNow().ToUnixTimeSeconds() + expOffsetSeconds;
        var payload = expAsString ? $$"""{"exp":"{{exp}}"}""" : $$"""{"exp":{{exp}}}""";
        _StubTokenOk(_BuildJwt(payload));
        _StubSendOk();
        using var sender = _CreateSender(time);

        var first = await sender.SendAsync(SmsRequests.Single(), AbortToken);
        var second = await sender.SendAsync(SmsRequests.Single(), AbortToken);

        first.Success.Should().BeTrue();
        second.Success.Should().BeTrue();
        _TokenCalls().Should().Be(2);
    }

    [Theory]
    [InlineData("""{"exp":1893456000000}""")]
    [InlineData("""{"exp":-99999999999999}""")]
    [InlineData("""{"exp":-62135596800}""")]
    [InlineData("""{"exp":"1893456000"}""")]
    [InlineData("""{"exp":"not-a-number"}""")]
    [InlineData("""{"exp":null}""")]
    [InlineData("""[1,2,3]""")]
    public async Task should_handle_malformed_or_out_of_range_jwt_exp_claims_without_failing_send(string payloadJson)
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        _StubTokenOk(_BuildJwt(payloadJson));
        _StubSendOk();
        using var sender = _CreateSender(time);

        var result = await sender.SendAsync(SmsRequests.Single(), AbortToken);

        result.Success.Should().BeTrue();
    }

    [Fact]
    public async Task should_not_evict_freshly_refreshed_token_on_stale_concurrent_unauthorized()
    {
        var time = new FakeTimeProvider();
        var authCalls = 0;
        var callerASucceeded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bothSentFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstSendCount = 0;

        using var handler = new StubHttpMessageHandler(
            async (request, ct) =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/auth", StringComparison.Ordinal))
                {
                    var n = Interlocked.Increment(ref authCalls);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($$$"""{"data":{"access_token":"tok-{{{n}}}"}}"""),
                    };
                }

                var bearer = request.Headers.Authorization?.Parameter;
                if (string.Equals(bearer, "tok-1", StringComparison.Ordinal))
                {
                    var slot = Interlocked.Increment(ref firstSendCount);
                    if (slot == 2)
                    {
                        bothSentFirst.TrySetResult();
                    }

                    await bothSentFirst.Task.WaitAsync(ct);

                    if (slot == 2)
                    {
                        // Hold Caller B's 401 until Caller A has already refreshed to tok-2 and succeeded.
                        await callerASucceeded.Task.WaitAsync(ct);
                    }

                    return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                    {
                        Content = new StringContent("stale"),
                    };
                }

                if (string.Equals(bearer, "tok-2", StringComparison.Ordinal))
                {
                    callerASucceeded.TrySetResult();
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
                }

                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            }
        );

        var options = new OptionsMonitorWrapper<CequensSmsOptions>(
            new CequensSmsOptions
            {
                SingleSmsEndpoint = "https://sms.example.test/sms",
                TokenEndpoint = "https://sms.example.test/auth",
                ApiKey = "api-key",
                UserName = "user",
                SenderName = "SENDER",
            }
        );
        using var sender = new CequensSmsSender(
            new HandlerHttpClientFactory(handler),
            SetupCequens.HttpClientName,
            time,
            options,
            optionsName: null,
            NullLogger<CequensSmsSender>.Instance
        );

        var results = await Task.WhenAll(
            sender.SendAsync(SmsRequests.Single(), AbortToken).AsTask(),
            sender.SendAsync(SmsRequests.Single(), AbortToken).AsTask()
        );

        results.Should().AllSatisfy(r => r.Success.Should().BeTrue());
        authCalls.Should().Be(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_return_unknown_failure_on_http_timeout_when_caller_did_not_cancel(bool timeoutOnAuth)
    {
        const string phoneNumber = "1001234567";
        var time = new FakeTimeProvider();
        using var loggerProvider = new RecordingLoggerProvider();
        using var handler = new StubHttpMessageHandler(
            (request, _) =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/auth", StringComparison.Ordinal))
                {
                    if (timeoutOnAuth)
                    {
                        throw new TaskCanceledException($"Timed out auth for 20{phoneNumber}.", new TimeoutException());
                    }

                    return Task.FromResult(
                        new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent("""{"data":{"access_token":"tok"}}"""),
                        }
                    );
                }

                throw new TaskCanceledException($"Timed out send for 20{phoneNumber}.", new TimeoutException());
            }
        );

        var options = new OptionsMonitorWrapper<CequensSmsOptions>(
            new CequensSmsOptions
            {
                SingleSmsEndpoint = "https://sms.example.test/sms",
                TokenEndpoint = "https://sms.example.test/auth",
                ApiKey = "api-key",
                UserName = "user",
                SenderName = "SENDER",
            }
        );
        using var sender = new CequensSmsSender(
            new HandlerHttpClientFactory(handler),
            SetupCequens.HttpClientName,
            time,
            options,
            optionsName: null,
            loggerProvider.CreateLogger<CequensSmsSender>()
        );

        var result = await sender.SendAsync(SmsRequests.Single(code: 20, number: phoneNumber), AbortToken);

        result.Success.Should().BeFalse();
        result.FailureKind.Should().Be(SmsFailureKind.Unknown);
        var entry = loggerProvider.Entries.Should().ContainSingle().Subject;
        entry.Exception.Should().BeNull();
        entry.Message.Should().Contain(nameof(TaskCanceledException)).And.NotContain(phoneNumber);
    }

    [Fact]
    public async Task should_classify_a_persistent_unauthorized_as_an_auth_failure()
    {
        var time = new FakeTimeProvider();
        _StubTokenOk("tok");
        _fixture
            .Server.Given(Request.Create().WithPath("/sms").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.Unauthorized).WithBody("unauthorized"));

        using var sender = _CreateSender(time);

        var result = await sender.SendAsync(SmsRequests.Single(), AbortToken);

        result.Success.Should().BeFalse();
        result.FailureError.Should().Be("unauthorized");
        result.FailureKind.Should().Be(SmsFailureKind.AuthFailure);
        _SendCalls().Should().Be(2); // the 401, then the re-authenticated retry that also got a 401
    }

    [Fact]
    public async Task should_surface_the_error_body_without_guessing_a_kind_on_a_server_error()
    {
        var time = new FakeTimeProvider();
        _StubTokenOk("tok");
        _fixture
            .Server.Given(Request.Create().WithPath("/sms").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.InternalServerError).WithBody("down"));

        using var sender = _CreateSender(time);

        var result = await sender.SendAsync(SmsRequests.Single(), AbortToken);

        result.Success.Should().BeFalse();
        result.FailureError.Should().Be("down");

        // Cequens documents no error contract, so a 5xx is not assumed to be retryable.
        result.FailureKind.Should().Be(SmsFailureKind.Unknown);
    }

    [Fact]
    public async Task should_propagate_cancellation_when_disposed_during_in_flight_token_request()
    {
        var time = new FakeTimeProvider();
        var tokenRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitForever = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new StubHttpMessageHandler(
            async (_, ct) =>
            {
                tokenRequestStarted.TrySetResult();
                await waitForever.Task.WaitAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
        );
        var options = new OptionsMonitorWrapper<CequensSmsOptions>(
            new CequensSmsOptions
            {
                SingleSmsEndpoint = "https://sms.example.test/sms",
                TokenEndpoint = "https://sms.example.test/auth",
                ApiKey = "api-key",
                UserName = "user",
                SenderName = "SENDER",
            }
        );
        var sender = new CequensSmsSender(
            new HandlerHttpClientFactory(handler),
            SetupCequens.HttpClientName,
            time,
            options,
            optionsName: null,
            NullLogger<CequensSmsSender>.Instance
        );
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);

        var sendTask = sender.SendAsync(SmsRequests.Single(), cts.Token).AsTask();
        await tokenRequestStarted.Task.WaitAsync(AbortToken);

        sender.Dispose();
        await cts.CancelAsync();

        var act = async () => await sendTask;
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_preserve_token_failure_outcome_when_disposed_during_in_flight_token_request()
    {
        var time = new FakeTimeProvider();
        var tokenRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResponse = new TaskCompletionSource<HttpResponseMessage>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var handler = new StubHttpMessageHandler(
            async (_, ct) =>
            {
                tokenRequestStarted.TrySetResult();
                return await releaseResponse.Task.WaitAsync(ct);
            }
        );
        var options = new OptionsMonitorWrapper<CequensSmsOptions>(
            new CequensSmsOptions
            {
                SingleSmsEndpoint = "https://sms.example.test/sms",
                TokenEndpoint = "https://sms.example.test/auth",
                ApiKey = "api-key",
                UserName = "user",
                SenderName = "SENDER",
            }
        );
        var sender = new CequensSmsSender(
            new HandlerHttpClientFactory(handler),
            SetupCequens.HttpClientName,
            time,
            options,
            optionsName: null,
            NullLogger<CequensSmsSender>.Instance
        );

        var sendTask = sender.SendAsync(SmsRequests.Single(), AbortToken).AsTask();
        await tokenRequestStarted.Task.WaitAsync(AbortToken);

        sender.Dispose();
        releaseResponse.TrySetResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));

        var result = await sendTask;
        result.Success.Should().BeFalse();
        result.FailureKind.Should().Be(SmsFailureKind.AuthFailure);
    }

    [Fact]
    public async Task should_fail_queued_token_waiter_with_object_disposed_when_disposed_while_another_caller_holds_token_lock()
    {
        var time = new FakeTimeProvider();
        var tokenRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResponse = new TaskCompletionSource<HttpResponseMessage>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var handler = new StubHttpMessageHandler(
            async (_, ct) =>
            {
                tokenRequestStarted.TrySetResult();
                return await releaseResponse.Task.WaitAsync(ct);
            }
        );
        var options = new OptionsMonitorWrapper<CequensSmsOptions>(
            new CequensSmsOptions
            {
                SingleSmsEndpoint = "https://sms.example.test/sms",
                TokenEndpoint = "https://sms.example.test/auth",
                ApiKey = "api-key",
                UserName = "user",
                SenderName = "SENDER",
            }
        );
        var sender = new CequensSmsSender(
            new HandlerHttpClientFactory(handler),
            SetupCequens.HttpClientName,
            time,
            options,
            optionsName: null,
            NullLogger<CequensSmsSender>.Instance
        );

        var holderTask = sender.SendAsync(SmsRequests.Single(), AbortToken).AsTask();
        await tokenRequestStarted.Task.WaitAsync(AbortToken);

        // Second caller passes CancellationToken.None and blocks on _tokenLock.WaitAsync while holder is in flight.
        var waiterTask = sender.SendAsync(SmsRequests.Single(), CancellationToken.None).AsTask();
        waiterTask.IsCompleted.Should().BeFalse();

        sender.Dispose();

        // Queued waiter must fail promptly with ObjectDisposedException instead of hanging forever.
        var waiterAct = async () => await waiterTask.WaitAsync(AbortToken);
        await waiterAct.Should().ThrowAsync<ObjectDisposedException>();

        // Active holder's in-flight HTTP call finishes uninterrupted.
        releaseResponse.TrySetResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var holderResult = await holderTask.WaitAsync(AbortToken);
        holderResult.Success.Should().BeFalse();
        holderResult.FailureKind.Should().Be(SmsFailureKind.AuthFailure);
    }

    [Fact]
    public async Task should_throw_object_disposed_when_sending_after_dispose()
    {
        var time = new FakeTimeProvider();
        var sender = _CreateSender(time);
        sender.Dispose();
        sender.Dispose();

        var act = async () => await sender.SendAsync(SmsRequests.Single(), AbortToken);
        await act.Should().ThrowAsync<ObjectDisposedException>();
    }

    private static string _BuildJwt(string payloadJson)
    {
        var header = Base64Url.EncodeToString(Encoding.UTF8.GetBytes("""{"alg":"HS256","typ":"JWT"}"""));
        var payload = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(payloadJson));
        return $"{header}.{payload}.sig";
    }

    private sealed class HandlerHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
