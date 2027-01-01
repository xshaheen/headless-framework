// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Headless.Hosting;
using Headless.Sms;
using Headless.Sms.Twilio;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Twilio.Clients;
using Twilio.Exceptions;
using TwilioHttp = Twilio.Http;

namespace Tests;

public sealed class TwilioSmsSenderTests : TestBase
{
    private const string _LocalNumber = "7700900123";
    private const string _Text = "Your verification code is 441792";
    private const string _AccountSid = "AC0000000000000000000000000000000";
    private const string _MessagingServiceSid = "MG0123456789abcdef0123456789abcdef";
    private const string _CallbackUrl = "https://hooks.example.test/twilio/status";
    private static readonly string _ApiKeySid = $"SK{new string('b', 32)}";

    private static readonly SmsRequestDestination _Destination = new(44, _LocalNumber);

    [Fact]
    public async Task should_succeed_and_carry_the_message_sid()
    {
        var client = new ScriptedTwilioClient(_Accepted("SM0123456789abcdef0123456789abcdef"));

        var result = await _CreateSender(client).SendAsync(_Request(), AbortToken);

        result.Success.Should().BeTrue();
        result.ProviderMessageId.Should().Be("SM0123456789abcdef0123456789abcdef");
        result.FailureKind.Should().Be(SmsFailureKind.None);
    }

    [Fact]
    public async Task should_send_through_messaging_service_and_omit_from_when_configured()
    {
        var client = new ScriptedTwilioClient(_Accepted());

        _ = await _CreateSender(client, _Options(from: "MyApp", messagingServiceSid: _MessagingServiceSid))
            .SendAsync(_Request("msg-42"), AbortToken);

        var parameters = client.Requests.Should().ContainSingle().Subject.PostParams;
        parameters.Should().Contain(new KeyValuePair<string, string>("To", "+44" + _LocalNumber));
        parameters.Should().Contain(new KeyValuePair<string, string>("Body", _Text));
        parameters.Should().Contain(new KeyValuePair<string, string>("MessagingServiceSid", _MessagingServiceSid));
        parameters.Should().NotContain(x => string.Equals(x.Key, "From", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("+15551234567")]
    [InlineData("MyApp")]
    public async Task should_send_from_configured_sender_when_no_messaging_service_is_set(string from)
    {
        var client = new ScriptedTwilioClient(_Accepted());

        _ = await _CreateSender(client, _Options(from: from)).SendAsync(_Request(), AbortToken);

        var parameters = client.Requests.Should().ContainSingle().Subject.PostParams;
        parameters.Should().Contain(new KeyValuePair<string, string>("From", from));
        parameters.Should().NotContain(x => string.Equals(x.Key, "MessagingServiceSid", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_send_validity_period_smart_encoded_and_shorten_urls_when_configured()
    {
        var client = new ScriptedTwilioClient(_Accepted());
        var options = _Options(from: null, messagingServiceSid: _MessagingServiceSid);
        options.ValidityPeriod = TimeSpan.FromMinutes(5);
        options.SmartEncoded = true;
        options.ShortenUrls = true;

        _ = await _CreateSender(client, options).SendAsync(_Request(), AbortToken);

        var parameters = client.Requests.Should().ContainSingle().Subject.PostParams;
        parameters.Should().Contain(new KeyValuePair<string, string>("ValidityPeriod", "300"));
        parameters.Should().Contain(new KeyValuePair<string, string>("SmartEncoded", "true"));
        parameters.Should().Contain(new KeyValuePair<string, string>("ShortenUrls", "true"));
    }

    [Fact]
    public async Task should_authenticate_with_api_key_credentials_when_configured()
    {
        HttpRequestMessage? captured = null;
        using var handler = new StubHttpMessageHandler(req =>
        {
            captured = req;

            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent("""{"sid":"SM00000000000000000000000000000000","status":"queued"}"""),
            };
        });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessSms(setup =>
            setup.UseTwilio(options =>
            {
                options.Sid = _AccountSid;
                options.ApiKeySid = _ApiKeySid;
                options.ApiKeySecret = "my-api-secret";
                options.From = "MyApp";
            })
        );
        services.AddHttpClient(SetupTwilio.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);

        await using var provider = services.BuildServiceProvider();
        var response = await provider.GetRequiredService<ISmsSender>().SendAsync(_Request(), AbortToken);

        response.Success.Should().BeTrue();
        captured.Should().NotBeNull();
        captured!.RequestUri!.AbsolutePath.Should().Contain($"/Accounts/{_AccountSid}/Messages.json");
        var expectedAuth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_ApiKeySid}:my-api-secret"));
        captured.Headers.Authorization!.Scheme.Should().Be("Basic");
        captured.Headers.Authorization.Parameter.Should().Be(expectedAuth);
    }

    [Theory]
    [InlineData(_CallbackUrl, null, "msg-1", _CallbackUrl)]
    [InlineData(_CallbackUrl, "send", null, _CallbackUrl)]
    [InlineData(_CallbackUrl, "send", "msg-1", $"{_CallbackUrl}?send=msg-1")]
    [InlineData($"{_CallbackUrl}?tenant=acme", "send", "msg-1", $"{_CallbackUrl}?tenant=acme&send=msg-1")]
    [InlineData($"{_CallbackUrl}?tenant=acme&", "send", "a/b&c", $"{_CallbackUrl}?tenant=acme&send=a%2Fb%26c")]
    public async Task should_build_status_callback_url_with_optional_message_id_query_parameter(
        string callbackUrl,
        string? queryParameter,
        string? messageId,
        string expectedUrl
    )
    {
        var client = new ScriptedTwilioClient(_Accepted());
        var options = _Options();
        options.StatusCallbackUrl = callbackUrl;
        options.StatusCallbackMessageIdQueryParameter = queryParameter;

        _ = await _CreateSender(client, options).SendAsync(_Request(messageId), AbortToken);

        var parameters = client.Requests.Should().ContainSingle().Subject.PostParams;
        parameters.Should().Contain(new KeyValuePair<string, string>("StatusCallback", expectedUrl));
    }

    [Fact]
    public async Task should_omit_optional_delivery_params_by_default()
    {
        var client = new ScriptedTwilioClient(_Accepted());

        _ = await _CreateSender(client, _Options()).SendAsync(_Request(), AbortToken);

        var parameters = client.Requests.Should().ContainSingle().Subject.PostParams;
        parameters.Should().NotContain(x => string.Equals(x.Key, "StatusCallback", StringComparison.Ordinal));
        parameters.Should().NotContain(x => string.Equals(x.Key, "ContentRetention", StringComparison.Ordinal));
        parameters.Should().NotContain(x => string.Equals(x.Key, "AddressRetention", StringComparison.Ordinal));
        parameters.Should().NotContain(x => string.Equals(x.Key, "ValidityPeriod", StringComparison.Ordinal));
        parameters.Should().NotContain(x => string.Equals(x.Key, "SmartEncoded", StringComparison.Ordinal));
        parameters.Should().NotContain(x => string.Equals(x.Key, "ShortenUrls", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(TwilioContentRetention.Discard, "discard", TwilioAddressRetention.Obfuscate, "obfuscate")]
    [InlineData(TwilioContentRetention.Retain, "retain", TwilioAddressRetention.Retain, "retain")]
    public async Task should_send_configured_retention_policies(
        TwilioContentRetention contentRetention,
        string expectedContent,
        TwilioAddressRetention addressRetention,
        string expectedAddress
    )
    {
        var client = new ScriptedTwilioClient(_Accepted());
        var options = _Options();
        options.ContentRetention = contentRetention;
        options.AddressRetention = addressRetention;

        _ = await _CreateSender(client, options).SendAsync(_Request(), AbortToken);

        var parameters = client.Requests.Should().ContainSingle().Subject.PostParams;
        parameters.Should().Contain(new KeyValuePair<string, string>("ContentRetention", expectedContent));
        parameters.Should().Contain(new KeyValuePair<string, string>("AddressRetention", expectedAddress));
    }

    [Theory]
    [InlineData(false, 500, 0, SmsFailureKind.Transient, "twilio:http-500")]
    [InlineData(false, 503, 20500, SmsFailureKind.Transient, "twilio:20500")]
    [InlineData(false, 429, 20429, SmsFailureKind.RateLimited, "twilio:20429")]
    [InlineData(false, 401, 20003, SmsFailureKind.AuthFailure, "twilio:20003")]
    [InlineData(false, 403, 20005, SmsFailureKind.AuthFailure, "twilio:20005")]
    [InlineData(false, 403, 20008, SmsFailureKind.AuthFailure, "twilio:20008")]
    [InlineData(false, 403, 0, SmsFailureKind.AuthFailure, "twilio:http-403")]
    [InlineData(false, 400, 21211, SmsFailureKind.InvalidRecipient, "twilio:21211")]
    [InlineData(false, 400, 21214, SmsFailureKind.InvalidRecipient, "twilio:21214")]
    [InlineData(false, 400, 21408, SmsFailureKind.InvalidRecipient, "twilio:21408")]
    [InlineData(false, 400, 21610, SmsFailureKind.InvalidRecipient, "twilio:21610")]
    [InlineData(false, 400, 21612, SmsFailureKind.InvalidRecipient, "twilio:21612")]
    [InlineData(false, 400, 21614, SmsFailureKind.InvalidRecipient, "twilio:21614")]
    [InlineData(false, 400, 30006, SmsFailureKind.InvalidRecipient, "twilio:30006")]
    [InlineData(false, 400, 21212, SmsFailureKind.Configuration, "twilio:21212")]
    [InlineData(false, 400, 21606, SmsFailureKind.Configuration, "twilio:21606")]
    [InlineData(false, 400, 21659, SmsFailureKind.Configuration, "twilio:21659")]
    [InlineData(false, 400, 21660, SmsFailureKind.Configuration, "twilio:21660")]
    [InlineData(false, 400, 21703, SmsFailureKind.Configuration, "twilio:21703")]
    [InlineData(false, 400, 21704, SmsFailureKind.Configuration, "twilio:21704")]
    [InlineData(false, 400, 30029, SmsFailureKind.Configuration, "twilio:30029")]
    [InlineData(false, 400, 30030, SmsFailureKind.Configuration, "twilio:30030")]
    [InlineData(false, 400, 21617, SmsFailureKind.Unknown, "twilio:21617")]
    [InlineData(false, 0, 0, SmsFailureKind.Unknown, "twilio:unknown")]
    [InlineData(true, 500, 0, SmsFailureKind.Transient, "twilio:http-500")]
    [InlineData(true, 429, 20429, SmsFailureKind.RateLimited, "twilio:20429")]
    [InlineData(true, 401, 20003, SmsFailureKind.AuthFailure, "twilio:20003")]
    [InlineData(true, 400, 21211, SmsFailureKind.InvalidRecipient, "twilio:21211")]
    [InlineData(true, 400, 21212, SmsFailureKind.Configuration, "twilio:21212")]
    [InlineData(true, 400, 21606, SmsFailureKind.Configuration, "twilio:21606")]
    [InlineData(true, 400, 21659, SmsFailureKind.Configuration, "twilio:21659")]
    [InlineData(true, 400, 21660, SmsFailureKind.Configuration, "twilio:21660")]
    [InlineData(true, 400, 21703, SmsFailureKind.Configuration, "twilio:21703")]
    [InlineData(true, 400, 21704, SmsFailureKind.Configuration, "twilio:21704")]
    [InlineData(true, 400, 30029, SmsFailureKind.Configuration, "twilio:30029")]
    [InlineData(true, 400, 30030, SmsFailureKind.Configuration, "twilio:30030")]
    public async Task should_classify_api_refusals_by_status_and_code_without_leaking_provider_text(
        bool standardError,
        int status,
        int code,
        SmsFailureKind expectedKind,
        string expectedError
    )
    {
        // Twilio's own error text quotes the destination number; neither result nor logs may expose it.
        var message = $"The 'To' number +44{_LocalNumber} is not a valid phone number.";
        Exception refusal = standardError
            ? new ApiStandardException(code, status, "about:blank", message, message, "/Messages", [])
            : new ApiException(code, status, message, "https://www.twilio.com/docs/errors", null);
        var logger = new RecordingLogger<TwilioSmsSender>();

        var response = await _CreateSender(new ScriptedTwilioClient(refusal), logger: logger)
            .SendAsync(_Request(), AbortToken);

        response.Success.Should().BeFalse();
        response.FailureKind.Should().Be(expectedKind);
        response.FailureError.Should().Be(expectedError);
        response.FailureCode.Should().Be(code == 0 ? null : code.ToString(CultureInfo.InvariantCulture));
        logger.Rendered.Should().Contain(expectedError);
        logger.Rendered.Should().NotContain(_LocalNumber).And.NotContain(_Text);
    }

    [Theory]
    [InlineData(30007, SmsFailureKind.Unknown, "twilio:30007")]
    [InlineData(30006, SmsFailureKind.InvalidRecipient, "twilio:30006")]
    [InlineData(21606, SmsFailureKind.Configuration, "twilio:21606")]
    [InlineData(21211, SmsFailureKind.InvalidRecipient, "twilio:21211")]
    [InlineData(20003, SmsFailureKind.AuthFailure, "twilio:20003")]
    [InlineData(20429, SmsFailureKind.RateLimited, "twilio:20429")]
    public async Task should_fail_with_code_and_kind_when_accepted_message_carries_error_code(
        int errorCode,
        SmsFailureKind expectedKind,
        string expectedError
    )
    {
        var client = new ScriptedTwilioClient(
            new TwilioHttp.Response(
                HttpStatusCode.Created,
                $$"""{"sid":"SM0123456789abcdef0123456789abcdef","status":"failed","error_code":{{errorCode}}}"""
            )
        );

        var response = await _CreateSender(client).SendAsync(_Request(), AbortToken);

        response.Success.Should().BeFalse();
        response.FailureKind.Should().Be(expectedKind);
        response.FailureError.Should().Be(expectedError);
        response.FailureCode.Should().Be(errorCode.ToString(CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("""{"sid":"SM0123456789abcdef0123456789abcdef","status":"failed","error_code":null}""")]
    [InlineData("""{"sid":"SM0123456789abcdef0123456789abcdef","status":"undelivered","error_code":null}""")]
    [InlineData("""{"sid":"SM0123456789abcdef0123456789abcdef","status":"canceled","error_code":null}""")]
    [InlineData("""{}""")]
    [InlineData("""{"sid":"","status":"queued","error_code":null}""")]
    [InlineData("null")]
    public async Task should_fail_when_accepted_response_has_terminal_failure_status_without_error_code_or_missing_sid(
        string body
    )
    {
        var client = new ScriptedTwilioClient(new TwilioHttp.Response(HttpStatusCode.Created, body));
        var logger = new RecordingLogger<TwilioSmsSender>();

        var response = await _CreateSender(client, logger: logger).SendAsync(_Request(), AbortToken);

        response.Success.Should().BeFalse();
        response.FailureKind.Should().Be(SmsFailureKind.Unknown);
        response.FailureError.Should().Be("twilio:unknown");
        logger.Rendered.Should().Contain("twilio:unknown");
    }

    [Fact]
    public async Task should_capture_http_status_and_avoid_retry_when_edge_returns_html_502()
    {
        // Non-JSON 502 from Twilio's edge causes the SDK to throw with Status == 0 and the raw HTML in Message.
        using var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent($"<html><body>Bad gateway for +44{_LocalNumber}</body></html>"),
        });
        using var loggerProvider = new RecordingLoggerProvider();
        await using var provider = _BuildHttpHost(handler, loggerProvider);

        var response = await provider.GetRequiredService<ISmsSender>().SendAsync(_Request(), AbortToken);

        handler.CallCount.Should().Be(1);
        response.Success.Should().BeFalse();
        response.FailureKind.Should().Be(SmsFailureKind.Transient);
        response.FailureError.Should().Be("twilio:http-502");
        response.FailureCode.Should().BeNull();
        loggerProvider.Rendered.Should().Contain("twilio:http-502");
        loggerProvider.Rendered.Should().NotContain(_LocalNumber).And.NotContain(_Text);
    }

    [Fact]
    public async Task should_classify_connection_refused_through_sdk_pipeline_as_transient()
    {
        using var handler = StubHttpMessageHandler.FromException(
            new HttpRequestException(
                HttpRequestError.ConnectionError,
                "Connection refused",
                new SocketException((int)SocketError.ConnectionRefused)
            )
        );
        await using var provider = _BuildHttpHost(handler);

        var response = await provider.GetRequiredService<ISmsSender>().SendAsync(_Request(), AbortToken);

        handler.CallCount.Should().Be(1);
        response.Success.Should().BeFalse();
        response.FailureKind.Should().Be(SmsFailureKind.Transient);
        response.FailureError.Should().Be("twilio:connection");
    }

    [Fact]
    public async Task should_classify_http_timeout_through_sdk_pipeline_as_unknown()
    {
        using var handler = StubHttpMessageHandler.FromException(
            new TaskCanceledException("The request timed out.", new TimeoutException())
        );
        await using var provider = _BuildHttpHost(handler);

        var response = await provider.GetRequiredService<ISmsSender>().SendAsync(_Request(), AbortToken);

        handler.CallCount.Should().Be(1);
        response.Success.Should().BeFalse();
        response.FailureKind.Should().Be(SmsFailureKind.Unknown);
        response.FailureError.Should().Be("twilio:connection");
    }

    [Fact]
    public async Task should_capture_http_status_independently_for_named_twilio_instances()
    {
        using var otpHandler = new StubHttpMessageHandler(
            HttpStatusCode.ServiceUnavailable,
            "<html>Service Unavailable</html>",
            "text/html"
        );
        using var alertsHandler = new StubHttpMessageHandler(
            HttpStatusCode.TooManyRequests,
            "<html>Too Many Requests</html>",
            "text/html"
        );

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessSms(setup =>
        {
            setup.AddNamed("otp", instance =>
                instance.UseTwilio(options =>
                {
                    options.Sid = _AccountSid;
                    options.AuthToken = "token-1";
                    options.From = "MyOtp";
                })
            );
            setup.AddNamed("alerts", instance =>
                instance.UseTwilio(options =>
                {
                    options.Sid = _AccountSid;
                    options.AuthToken = "token-2";
                    options.From = "MyAlerts";
                })
            );
        });
        services.AddHttpClient("Headless:TwilioSms:otp").ConfigurePrimaryHttpMessageHandler(() => otpHandler);
        services.AddHttpClient("Headless:TwilioSms:alerts").ConfigurePrimaryHttpMessageHandler(() => alertsHandler);

        await using var provider = services.BuildServiceProvider();
        var senderProvider = provider.GetRequiredService<ISmsSenderProvider>();

        var otpResponse = await senderProvider.GetSender("otp").SendAsync(_Request(), AbortToken);
        var alertsResponse = await senderProvider.GetSender("alerts").SendAsync(_Request(), AbortToken);

        otpResponse.FailureError.Should().Be("twilio:http-503");
        otpResponse.FailureKind.Should().Be(SmsFailureKind.Transient);
        alertsResponse.FailureError.Should().Be("twilio:http-429");
        alertsResponse.FailureKind.Should().Be(SmsFailureKind.RateLimited);
    }

    [Fact]
    public async Task should_classify_unexpected_exception_without_leaking_message()
    {
        var client = new ScriptedTwilioClient(
            new InvalidOperationException($"Unexpected failure for +44{_LocalNumber}")
        );
        var logger = new RecordingLogger<TwilioSmsSender>();

        var response = await _CreateSender(client, logger: logger).SendAsync(_Request(), AbortToken);

        response.Success.Should().BeFalse();
        response.FailureKind.Should().Be(SmsFailureKind.Unknown);
        response.FailureError.Should().Be("twilio:unknown");
        logger.Rendered.Should().NotContain(_LocalNumber).And.NotContain(_Text);
    }

    private static TwilioSmsSender _CreateSender(
        ITwilioRestClient client,
        TwilioSmsOptions? options = null,
        ILogger<TwilioSmsSender>? logger = null
    )
    {
        var monitor = new OptionsMonitorWrapper<TwilioSmsOptions>(options ?? _Options());

        return new TwilioSmsSender(
            client,
            new TwilioResponseStatusCapture(),
            monitor,
            optionsName: null,
            logger ?? new RecordingLogger<TwilioSmsSender>()
        );
    }

    private static TwilioSmsOptions _Options(string? from = "MyApp", string? messagingServiceSid = null)
    {
        return new TwilioSmsOptions
        {
            Sid = _AccountSid,
            AuthToken = "test-auth-token",
            From = from,
            MessagingServiceSid = messagingServiceSid,
        };
    }

    private static SendSingleSmsRequest _Request(string? messageId = "msg-1")
    {
        return new SendSingleSmsRequest
        {
            MessageId = messageId,
            Destination = _Destination,
            Text = _Text,
        };
    }

    private static TwilioHttp.Response _Accepted(string sid = "SM00000000000000000000000000000000")
    {
        return new TwilioHttp.Response(
            HttpStatusCode.Created,
            $$"""{"sid":"{{sid}}","status":"queued","error_code":null}"""
        );
    }

    private static ServiceProvider _BuildHttpHost(
        StubHttpMessageHandler handler,
        ILoggerProvider? loggerProvider = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging(logging =>
        {
            if (loggerProvider is not null)
            {
                logging.AddProvider(loggerProvider);
            }
        });
        services.ConfigureHttpClientDefaults(http => http.AddStandardResilienceHandler());
        services.AddHeadlessSms(setup =>
            setup.UseTwilio(options =>
            {
                options.Sid = _AccountSid;
                options.AuthToken = "test-auth-token";
                options.From = "MyApp";
            })
        );
        services.AddHttpClient(SetupTwilio.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);

        return services.BuildServiceProvider();
    }

    private sealed class ScriptedTwilioClient : ITwilioRestClient
    {
        private readonly TwilioHttp.Response? _response;
        private readonly Exception? _exception;

        public ScriptedTwilioClient(TwilioHttp.Response response) => _response = response;

        public ScriptedTwilioClient(Exception exception) => _exception = exception;

        public ConcurrentQueue<TwilioHttp.Request> Requests { get; } = new();

        public string AccountSid => _AccountSid;

        public string? Region => null;

        public TwilioHttp.HttpClient HttpClient => throw new NotSupportedException();

        public TwilioHttp.Response Request(TwilioHttp.Request request) => throw new NotSupportedException();

        public Task<TwilioHttp.Response> RequestAsync(TwilioHttp.Request request)
        {
            Requests.Enqueue(request);

            return _exception is null
                ? Task.FromResult(_response!)
                : Task.FromException<TwilioHttp.Response>(_exception);
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<string> _entries = new();

        public string Rendered => string.Join(Environment.NewLine, _entries);

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => _entries.Enqueue(RecordingLoggerProvider.Render(state, exception, formatter));
    }

    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _entries = new();

        public string Rendered => string.Join(Environment.NewLine, _entries);

        public ILogger CreateLogger(string categoryName) => new Logger(_entries);

        public void Dispose() { }

        internal static string Render<TState>(
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            var properties = state is IEnumerable<KeyValuePair<string, object?>> pairs
                ? string.Join(' ', pairs.Select(static p => $"{p.Key}={p.Value}"))
                : string.Empty;

            return $"{formatter(state, exception)} {properties} {exception}";
        }

        private sealed class Logger(ConcurrentQueue<string> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter
            ) => entries.Enqueue(Render(state, exception, formatter));
        }
    }
}
