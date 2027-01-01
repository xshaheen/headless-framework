// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.PushNotifications;
using Headless.PushNotifications.Apns;
using Headless.PushNotifications.Apns.Internal;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Failure-classification tests: every reason in Apple's response table maps onto
/// <see cref="ApnsFailureKind"/>, an unknown reason maps by status class, and a transport fault with no
/// answer is <see cref="ApnsFailureKind.Transport"/>.
/// </summary>
public sealed class ApnsFailureClassificationTests : TestBase
{
    private const string _DeviceToken = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";

    private FakeApnsServer _server = null!;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        _server = await FakeApnsServer.StartAsync(AbortToken);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _server.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    public static TheoryData<string, int, ApnsFailureKind, bool> ReasonKinds { get; } =
        new()
        {
            // 400: bad request shaped problems. Apple: "Most notifications with the status code 4XX can be retried
            // after you fix the error noted in the reason field."
            { "BadCollapseId", 400, ApnsFailureKind.Payload, false },
            { "BadDeviceToken", 400, ApnsFailureKind.DeviceTokenInvalid, false },
            { "BadExpirationDate", 400, ApnsFailureKind.Payload, false },
            { "BadMessageId", 400, ApnsFailureKind.Payload, false },
            { "BadPriority", 400, ApnsFailureKind.Payload, false },
            { "BadTopic", 400, ApnsFailureKind.Configuration, false },
            { "DeviceTokenNotForTopic", 400, ApnsFailureKind.Configuration, false },
            { "DuplicateHeaders", 400, ApnsFailureKind.Payload, false },
            { "IdleTimeout", 400, ApnsFailureKind.Transport, true },
            { "InvalidPushType", 400, ApnsFailureKind.Payload, false },
            { "MissingDeviceToken", 400, ApnsFailureKind.Payload, false },
            { "MissingTopic", 400, ApnsFailureKind.Configuration, false },
            { "PayloadEmpty", 400, ApnsFailureKind.Payload, false },
            { "TopicDisallowed", 400, ApnsFailureKind.Configuration, false },
            // 403: certificate or token problems.
            { "BadCertificate", 403, ApnsFailureKind.Configuration, false },
            { "BadCertificateEnvironment", 403, ApnsFailureKind.Configuration, false },
            { "ExpiredProviderToken", 403, ApnsFailureKind.Authentication, true },
            { "Forbidden", 403, ApnsFailureKind.Configuration, false },
            { "InvalidProviderToken", 403, ApnsFailureKind.Authentication, false },
            { "MissingProviderToken", 403, ApnsFailureKind.Authentication, false },
            { "UnrelatedKeyIdInToken", 403, ApnsFailureKind.Authentication, false },
            { "BadEnvironmentKeyIdInToken", 403, ApnsFailureKind.Authentication, false },
            // 404 / 405: request targeting problems.
            { "BadPath", 404, ApnsFailureKind.Payload, false },
            { "MethodNotAllowed", 405, ApnsFailureKind.Payload, false },
            // 410: the token is gone.
            { "ExpiredToken", 410, ApnsFailureKind.DeviceTokenInvalid, false },
            { "Unregistered", 410, ApnsFailureKind.DeviceTokenInvalid, false },
            // 413: payload size.
            { "PayloadTooLarge", 413, ApnsFailureKind.Payload, false },
            // 429: throttling.
            { "TooManyProviderTokenUpdates", 429, ApnsFailureKind.Authentication, false },
            { "TooManyRequests", 429, ApnsFailureKind.Throttled, true },
            // 5xx: Apple's rule: "After 15 minutes, you can retry JSON payloads that receive response status codes
            // that begin with 5XX."
            { "InternalServerError", 500, ApnsFailureKind.ServerError, true },
            { "ServiceUnavailable", 503, ApnsFailureKind.ServerError, true },
            { "Shutdown", 503, ApnsFailureKind.ServerError, true },
        };

    [Theory]
    [MemberData(nameof(ReasonKinds))]
    public async Task should_classify_every_documented_reason(string reason, int status, ApnsFailureKind kind, bool _)
    {
        // given
        _server.Responder = _ => new FakeApnsReply(status, reason);
        using var logs = new RecordingLoggerProvider();
        await using var provider = _server.CreateProvider(loggerProvider: logs);
        var service = provider.GetRequiredService<IApnsPushNotificationService>();

        // when
        var result = await service.SendAsync(
            _DeviceToken,
            new ApnsAlertNotification { Alert = new ApnsAlert { Body = "Hi" } },
            AbortToken
        );

        // then
        result.FailureKind.Should().Be(kind);
        result
            .Response.FailureKind.Should()
            .Be(
                kind switch
                {
                    ApnsFailureKind.DeviceTokenInvalid => PushFailureKind.InvalidToken,
                    ApnsFailureKind.Authentication => PushFailureKind.AuthFailure,
                    ApnsFailureKind.Configuration => PushFailureKind.Configuration,
                    ApnsFailureKind.Payload => PushFailureKind.InvalidPayload,
                    ApnsFailureKind.Throttled => PushFailureKind.RateLimited,
                    ApnsFailureKind.ServerError or ApnsFailureKind.Transport => PushFailureKind.Transient,
                    _ => PushFailureKind.Unknown,
                }
            );
        result.StatusCode.Should().Be((HttpStatusCode)status);
        result.Reason.Should().Be(reason);
    }

    [Theory]
    [MemberData(nameof(ReasonKinds))]
    public async Task should_report_retryability_for_every_documented_reason(
        string reason,
        int status,
        ApnsFailureKind _1,
        bool retryable
    )
    {
        // given
        _server.Responder = _ => new FakeApnsReply(status, reason);
        await using var provider = _server.CreateProvider();
        var service = provider.GetRequiredService<IApnsPushNotificationService>();

        // when
        var result = await service.SendAsync(
            _DeviceToken,
            new ApnsAlertNotification { Alert = new ApnsAlert { Body = "Hi" } },
            AbortToken
        );

        // then
        result.IsRetryable.Should().Be(retryable);
    }

    [Fact]
    public async Task should_report_fifteen_minutes_retry_after_for_server_errors()
    {
        // given - Apple: "After 15 minutes, you can retry JSON payloads that receive response status codes that
        // begin with 5XX."
        _server.Responder = _ => new FakeApnsReply(500, "InternalServerError");
        await using var provider = _server.CreateProvider();
        var service = provider.GetRequiredService<IApnsPushNotificationService>();

        // when
        var result = await service.SendAsync(
            _DeviceToken,
            new ApnsAlertNotification { Alert = new ApnsAlert { Body = "Hi" } },
            AbortToken
        );

        // then
        result.RetryAfter.Should().Be(TimeSpan.FromMinutes(15));
        result.Response.RetryAfter.Should().Be(TimeSpan.FromMinutes(15));
    }

    [Fact]
    public async Task should_report_retry_after_from_header_when_apns_throttles_with_one()
    {
        // given
        _server.Responder = _ => new FakeApnsReply(429, "TooManyRequests", RetryAfterSeconds: 30);
        await using var provider = _server.CreateProvider();
        var service = provider.GetRequiredService<IApnsPushNotificationService>();

        // when
        var result = await service.SendAsync(
            _DeviceToken,
            new ApnsAlertNotification { Alert = new ApnsAlert { Body = "Hi" } },
            AbortToken
        );

        // then
        result.FailureKind.Should().Be(ApnsFailureKind.Throttled);
        result.RetryAfter.Should().Be(TimeSpan.FromSeconds(30));
        result.Response.RetryAfter.Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task should_report_null_retry_after_when_apns_throttles_without_a_header()
    {
        // given - Apple's response-header table does not list a Retry-After for 429.
        _server.Responder = _ => new FakeApnsReply(429, "TooManyRequests");
        await using var provider = _server.CreateProvider();
        var service = provider.GetRequiredService<IApnsPushNotificationService>();

        // when
        var result = await service.SendAsync(
            _DeviceToken,
            new ApnsAlertNotification { Alert = new ApnsAlert { Body = "Hi" } },
            AbortToken
        );

        // then
        result.FailureKind.Should().Be(ApnsFailureKind.Throttled);
        result.IsRetryable.Should().BeTrue();
        result.RetryAfter.Should().BeNull();
        result.Response.RetryAfter.Should().BeNull();
    }

    [Theory]
    [InlineData(400, ApnsFailureKind.Payload)]
    [InlineData(403, ApnsFailureKind.Authentication)]
    [InlineData(404, ApnsFailureKind.Payload)]
    [InlineData(405, ApnsFailureKind.Payload)]
    [InlineData(408, ApnsFailureKind.Transport)]
    [InlineData(409, ApnsFailureKind.Payload)]
    [InlineData(410, ApnsFailureKind.DeviceTokenInvalid)]
    [InlineData(413, ApnsFailureKind.Payload)]
    [InlineData(429, ApnsFailureKind.Throttled)]
    [InlineData(500, ApnsFailureKind.ServerError)]
    [InlineData(502, ApnsFailureKind.ServerError)]
    [InlineData(503, ApnsFailureKind.ServerError)]
    public async Task should_classify_an_unknown_reason_by_status_class(int status, ApnsFailureKind kind)
    {
        // given
        _server.Responder = _ => new FakeApnsReply(status, "SomeFutureReason");
        await using var provider = _server.CreateProvider();
        var service = provider.GetRequiredService<IApnsPushNotificationService>();

        // when
        var result = await service.SendAsync(
            _DeviceToken,
            new ApnsAlertNotification { Alert = new ApnsAlert { Body = "Hi" } },
            AbortToken
        );

        // then
        result.FailureKind.Should().Be(kind);
        result.Reason.Should().Be("SomeFutureReason");
    }

    [Theory]
    [InlineData(301, PushFailureKind.Unknown)]
    [InlineData(302, PushFailureKind.Unknown)]
    [InlineData(307, PushFailureKind.Unknown)]
    [InlineData(308, PushFailureKind.Unknown)]
    [InlineData(408, PushFailureKind.Transient)]
    public async Task should_classify_unexpected_redirects_and_request_timeout_as_transport(
        int status,
        PushFailureKind expectedSharedKind
    )
    {
        // given
        _server.Responder = _ => new FakeApnsReply(status);
        await using var provider = _server.CreateProvider();
        var service = provider.GetRequiredService<IApnsPushNotificationService>();

        // when
        var result = await service.SendAsync(
            _DeviceToken,
            new ApnsAlertNotification { Alert = new ApnsAlert { Body = "Hi" } },
            AbortToken
        );

        // then
        result.FailureKind.Should().Be(ApnsFailureKind.Transport);
        result.IsRetryable.Should().BeTrue();
        result.Response.FailureKind.Should().Be(expectedSharedKind);
    }

    [Fact]
    public async Task should_classify_a_cleartext_non_loopback_endpoint_as_configuration_failure()
    {
        // given
        await using var provider = _server.CreateProvider(configureClient: c =>
            c.BaseAddress = new Uri("http://apns.example.com")
        );
        var service = provider.GetRequiredService<IApnsPushNotificationService>();

        // when
        var sendResult = await service.SendAsync(
            _DeviceToken,
            new ApnsAlertNotification { Alert = new ApnsAlert { Body = "Hi" } },
            AbortToken
        );
        var broadcastResult = await service.SendBroadcastAsync(
            "YQ==",
            new ApnsLiveActivityNotification
            {
                Event = ApnsLiveActivityEvent.Update,
                ContentState = System.Text.Json.JsonElement.Parse("""{"score":1}"""),
            },
            AbortToken
        );

        // then
        sendResult.FailureKind.Should().Be(ApnsFailureKind.Configuration);
        sendResult.IsRetryable.Should().BeFalse();
        sendResult.Response.FailureKind.Should().Be(PushFailureKind.Configuration);
        broadcastResult.FailureKind.Should().Be(ApnsFailureKind.Configuration);
        broadcastResult.IsRetryable.Should().BeFalse();
    }

    [Fact]
    public async Task should_classify_a_conflicting_signing_key_as_configuration_failure()
    {
        // given
        using var otherKey = System.Security.Cryptography.ECDsa.Create(
            System.Security.Cryptography.ECCurve.NamedCurves.nistP256
        );
        var otherKeyPem = otherKey.ExportPkcs8PrivateKeyPem();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessPushNotifications(setup =>
        {
            setup.UseApns(o => _server.ConfigureOptions(o), configureClient: c => c.BaseAddress = _server.BaseAddress);
            setup.AddNamed("other", i =>
                i.UseApns(
                    o =>
                    {
                        _server.ConfigureOptions(o);
                        o.PrivateKey = otherKeyPem;
                    },
                    configureClient: c => c.BaseAddress = _server.BaseAddress
                )
            );
        });

        await using var provider = services.BuildServiceProvider();
        var defaultService = provider.GetRequiredService<IApnsPushNotificationService>();
        var otherService = provider.GetRequiredKeyedService<IApnsPushNotificationService>("other");

        // Prime the shared token source with the default key.
        var initial = await defaultService.SendAsync(
            _DeviceToken,
            new ApnsAlertNotification { Alert = new ApnsAlert { Body = "Hi" } },
            AbortToken
        );
        initial.Response.IsSucceeded().Should().BeTrue();

        // when
        var sendResult = await otherService.SendAsync(
            _DeviceToken,
            new ApnsAlertNotification { Alert = new ApnsAlert { Body = "Hi" } },
            AbortToken
        );
        var broadcastResult = await otherService.SendBroadcastAsync(
            "YQ==",
            new ApnsLiveActivityNotification
            {
                Event = ApnsLiveActivityEvent.Update,
                ContentState = System.Text.Json.JsonElement.Parse("""{"score":1}"""),
            },
            AbortToken
        );

        // then
        sendResult.FailureKind.Should().Be(ApnsFailureKind.Configuration);
        sendResult.IsRetryable.Should().BeFalse();
        sendResult.Response.FailureKind.Should().Be(PushFailureKind.Configuration);
        broadcastResult.FailureKind.Should().Be(ApnsFailureKind.Configuration);
        broadcastResult.IsRetryable.Should().BeFalse();
    }

    [Fact]
    public async Task should_propagate_object_disposed_exception_when_token_source_is_disposed()
    {
        // given
        await using var provider = _server.CreateProvider();
        var service = provider.GetRequiredService<IApnsPushNotificationService>();
        provider.GetRequiredService<ApnsTokenSource>().Dispose();

        // when
        var send = async () =>
            await service.SendAsync(
                _DeviceToken,
                new ApnsAlertNotification { Alert = new ApnsAlert { Body = "Hi" } },
                AbortToken
            );
        var broadcast = async () =>
            await service.SendBroadcastAsync(
                "YQ==",
                new ApnsLiveActivityNotification
                {
                    Event = ApnsLiveActivityEvent.Update,
                    ContentState = System.Text.Json.JsonElement.Parse("""{"score":1}"""),
                },
                AbortToken
            );

        // then
        await send.Should().ThrowAsync<ObjectDisposedException>();
        await broadcast.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task should_classify_a_transport_failure_as_retryable_and_keep_the_documented_failure_error()
    {
        // given
        await using var provider = _server.CreateProvider(configureClient: c =>
            c.BaseAddress = FakeApnsServer.UnreachableAddress
        );
        var service = provider.GetRequiredService<IApnsPushNotificationService>();

        // when
        var result = await service.SendAsync(
            _DeviceToken,
            new ApnsAlertNotification { Alert = new ApnsAlert { Body = "Hi" } },
            AbortToken
        );

        // then
        result.FailureKind.Should().Be(ApnsFailureKind.Transport);
        result.IsRetryable.Should().BeTrue();
        result.StatusCode.Should().BeNull();
        result.Reason.Should().BeNull();
        result.RetryAfter.Should().BeNull();
        result.Response.RetryAfter.Should().BeNull();
        // FailureError keeps its documented "<ExceptionType>: <message>" shape; the duplicate risk is documented on
        // ApnsFailureKind.Transport rather than appended to the message.
        result.Response.FailureError.Should().StartWith(nameof(HttpRequestException) + ":");
    }

    [Fact]
    public async Task should_report_no_failure_kind_on_success()
    {
        // given
        await using var provider = _server.CreateProvider();
        var service = provider.GetRequiredService<IApnsPushNotificationService>();

        // when
        var result = await service.SendAsync(
            _DeviceToken,
            new ApnsAlertNotification { Alert = new ApnsAlert { Body = "Hi" } },
            AbortToken
        );

        // then
        result.FailureKind.Should().BeNull();
        result.IsRetryable.Should().BeFalse();
        result.RetryAfter.Should().BeNull();
        result.Response.RetryAfter.Should().BeNull();
    }

    [Fact]
    public async Task should_leave_the_shared_response_unchanged_by_classification()
    {
        // given - the shared PushNotificationResponse keeps its Succeeded/Unregistered/Failure shape; only the typed
        // result gains the classification.
        _server.Responder = _ => new FakeApnsReply(410, "Unregistered");
        await using var provider = _server.CreateProvider();
        var service = provider.GetRequiredService<IApnsPushNotificationService>();

        // when
        var result = await service.SendAsync(
            _DeviceToken,
            new ApnsAlertNotification { Alert = new ApnsAlert { Body = "Hi" } },
            AbortToken
        );

        // then
        result.Response.IsUnregistered().Should().BeTrue();
        result.Response.FailureError.Should().BeNull();
        result.Response.FailureKind.Should().Be(PushFailureKind.InvalidToken);
        result.FailureKind.Should().Be(ApnsFailureKind.DeviceTokenInvalid);
    }

    [Fact]
    public async Task should_log_a_configuration_error_for_invalid_provider_token()
    {
        // given
        _server.Responder = _ => new FakeApnsReply(403, "InvalidProviderToken");
        using var logs = new RecordingLoggerProvider();
        await using var provider = _server.CreateProvider(loggerProvider: logs);
        var service = provider.GetRequiredService<IApnsPushNotificationService>();

        // when
        var result = await service.SendAsync(
            _DeviceToken,
            new ApnsAlertNotification { Alert = new ApnsAlert { Body = "Hi" } },
            AbortToken
        );

        // then
        result.FailureKind.Should().Be(ApnsFailureKind.Authentication);
        _Texts(logs)
            .Should()
            .Contain(e =>
                e.Contains("InvalidProviderToken", StringComparison.Ordinal)
                && e.Contains("configuration", StringComparison.OrdinalIgnoreCase)
            );
    }

    [Theory]
    [InlineData("InvalidProviderToken")]
    [InlineData("MissingProviderToken")]
    [InlineData("UnrelatedKeyIdInToken")]
    public async Task should_log_a_distinct_configuration_error_for_token_configuration_rejections(string reason)
    {
        // given
        _server.Responder = _ => new FakeApnsReply(403, reason);
        using var logs = new RecordingLoggerProvider();
        await using var provider = _server.CreateProvider(loggerProvider: logs);
        var service = provider.GetRequiredService<IApnsPushNotificationService>();

        // when
        _ = await service.SendAsync(
            _DeviceToken,
            new ApnsAlertNotification { Alert = new ApnsAlert { Body = "Hi" } },
            AbortToken
        );

        // then - the event names the reason and calls it a configuration problem to fix, distinct from the generic
        // rejection warning.
        _Texts(logs).Should().Contain(e => e.Contains(reason, StringComparison.Ordinal));
        _Texts(logs).Should().Contain(e => e.Contains("ApnsTokenConfigurationError", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_log_a_distinct_error_naming_the_twenty_minute_rule_for_token_update_throttling()
    {
        // given - Apple: "Update the authentication token no more than once every 20 minutes."
        _server.Responder = _ => new FakeApnsReply(429, "TooManyProviderTokenUpdates");
        using var logs = new RecordingLoggerProvider();
        await using var provider = _server.CreateProvider(loggerProvider: logs);
        var service = provider.GetRequiredService<IApnsPushNotificationService>();

        // when
        var result = await service.SendAsync(
            _DeviceToken,
            new ApnsAlertNotification { Alert = new ApnsAlert { Body = "Hi" } },
            AbortToken
        );

        // then
        result.FailureKind.Should().Be(ApnsFailureKind.Authentication);
        _Texts(logs)
            .Should()
            .Contain(e =>
                e.Contains("TooManyProviderTokenUpdates", StringComparison.Ordinal)
                && e.Contains("20 minutes", StringComparison.Ordinal)
            );
    }

    /// <summary>
    /// The event name, rendered message, every structured value, and the exception as one string per entry, because
    /// all of them count as logged text.
    /// </summary>
    private static IEnumerable<string> _Texts(RecordingLoggerProvider logs)
    {
        return logs.Entries.Select(static e => $"{e.EventId.Name} {e.Rendered}");
    }
}
