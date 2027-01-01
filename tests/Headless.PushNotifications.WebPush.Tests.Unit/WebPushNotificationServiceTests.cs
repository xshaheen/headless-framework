// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Net;
using System.Text.Json;
using Headless.PushNotifications;
using Headless.PushNotifications.WebPush;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Polly.Timeout;

namespace Tests;

public sealed class WebPushNotificationServiceTests : TestBase
{
    [Fact]
    public async Task should_encrypt_payload_sign_vapid_and_send_rfc_8030_headers()
    {
        var now = new DateTimeOffset(2026, 12, 17, 14, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var vapidKeys = WebPushTestRig.CreateVapidKeyPair();
        using var subscription = WebPushTestRig.CreateSubscription(
            "https://push.example.test/v1/subscriptions/opaque-secret-id"
        );
        var handler = new FakeWebPushHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.Created));

        await using var provider = WebPushTestRig.CreateServiceProvider(
            handler,
            vapidKeys,
            configureOptions: o => o.DefaultTimeToLive = TimeSpan.FromMinutes(30),
            timeProvider: clock
        );

        var service = provider.GetRequiredService<IPushNotificationService>();
        var request = new PushNotificationRequest
        {
            Title = "Hello",
            Body = "World",
            Badge = 3,
            Sound = "chime",
            Data = new Dictionary<string, string>(StringComparer.Ordinal) { ["orderId"] = "ord-42" },
            CollapseKey = "order_42-update",
            Priority = PushNotificationPriority.High,
            TimeToLive = TimeSpan.FromMinutes(15),
        };

        // when
        var response = await service.SendToDeviceAsync(subscription.Json, request, AbortToken);

        // then
        response.IsSucceeded().Should().BeTrue();
        response.ClientIdentifier.Should().Be(subscription.Json);
        response.MessageId.Should().NotBeNullOrWhiteSpace();

        handler.Requests.Should().ContainSingle();
        var captured = handler.Requests.Single();
        captured.Method.Should().Be(HttpMethod.Post);
        captured.RequestUri.AbsoluteUri.Should().Be(subscription.Endpoint);
        captured.ContentType.Should().Be("application/octet-stream");
        captured.ContentEncoding.Should().Be("aes128gcm");
        captured.Ttl.Should().Be("900");
        captured.Urgency.Should().Be("high");
        captured.Topic.Should().Be("order_42-update");

        WebPushTestRig.VerifyVapidAuthorization(
            captured.Authorization,
            vapidKeys,
            expectedAudience: "https://push.example.test",
            expectedSubject: "mailto:ops@example.com",
            expectedNow: now,
            expectedLifetime: TimeSpan.FromHours(12)
        );

        // Decrypt with the subscription's own private key and auth secret, proving end-to-end RFC 8291 interoperability.
        var plaintextBytes = WebPushTestRig.DecryptAes128Gcm(
            captured.Body,
            subscription.UserAgentKey,
            subscription.PublicKeyBytes,
            subscription.AuthBytes
        );

        using var doc = JsonDocument.Parse(plaintextBytes);
        doc.RootElement.GetProperty("title").GetString().Should().Be("Hello");
        doc.RootElement.GetProperty("body").GetString().Should().Be("World");
        doc.RootElement.GetProperty("badge").GetInt32().Should().Be(3);
        doc.RootElement.GetProperty("sound").GetString().Should().Be("chime");
        doc.RootElement.GetProperty("data").GetProperty("orderId").GetString().Should().Be("ord-42");
    }

    [Fact]
    public async Task should_encrypt_data_only_payload_and_apply_default_ttl_and_urgency()
    {
        using var subscription = WebPushTestRig.CreateSubscription();
        var handler = new FakeWebPushHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.Created));

        await using var provider = WebPushTestRig.CreateServiceProvider(handler, configureOptions: o =>
        {
            o.DefaultTimeToLive = TimeSpan.FromHours(2);
            o.DefaultUrgency = WebPushUrgency.Low;
        });

        var service = provider.GetRequiredService<IPushNotificationService>();
        var request = new PushNotificationRequest
        {
            Data = new Dictionary<string, string>(StringComparer.Ordinal) { ["sync"] = "inbox" },
        };

        var response = await service.SendToDeviceAsync(subscription.Json, request, AbortToken);

        response.IsSucceeded().Should().BeTrue();
        var captured = handler.Requests.Single();
        captured.Ttl.Should().Be("7200");
        captured.Urgency.Should().Be("low");
        captured.Topic.Should().BeNull();

        var decrypted = WebPushTestRig.DecryptAes128Gcm(
            captured.Body,
            subscription.UserAgentKey,
            subscription.PublicKeyBytes,
            subscription.AuthBytes
        );

        using var doc = JsonDocument.Parse(decrypted);
        doc.RootElement.TryGetProperty("title", out _).Should().BeFalse();
        doc.RootElement.TryGetProperty("body", out _).Should().BeFalse();
        doc.RootElement.GetProperty("data").GetProperty("sync").GetString().Should().Be("inbox");
    }

    [Theory]
    [InlineData(0, "0")]
    [InlineData(1, "1")]
    [InlineData(500, "1")]
    [InlineData(1500, "2")]
    public async Task should_round_positive_sub_second_time_to_live_up_to_whole_seconds(
        int milliseconds,
        string expectedTtl
    )
    {
        using var subscription = WebPushTestRig.CreateSubscription();
        var handler = new FakeWebPushHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.Created));
        await using var provider = WebPushTestRig.CreateServiceProvider(handler);

        var service = provider.GetRequiredService<IPushNotificationService>();
        var response = await service.SendToDeviceAsync(
            subscription.Json,
            new PushNotificationRequest
            {
                Title = "Hello",
                Body = "World",
                TimeToLive = TimeSpan.FromMilliseconds(milliseconds),
            },
            AbortToken
        );

        response.IsSucceeded().Should().BeTrue();
        handler.Requests.Should().ContainSingle().Subject.Ttl.Should().Be(expectedTtl);
    }

    [Fact]
    public async Task should_classify_http_408_request_timeout_as_transient_rather_than_invalid_payload()
    {
        using var subscription = WebPushTestRig.CreateSubscription();
        var handler = new FakeWebPushHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.RequestTimeout));
        await using var provider = WebPushTestRig.CreateServiceProvider(handler);

        var service = provider.GetRequiredService<IPushNotificationService>();
        var response = await service.SendToDeviceAsync(
            subscription.Json,
            new PushNotificationRequest { Title = "Hello", Body = "World" },
            AbortToken
        );

        response.IsFailed().Should().BeTrue();
        response.FailureKind.Should().Be(PushFailureKind.Transient);
    }

    [Fact]
    public async Task should_propagate_object_disposed_exception_when_sending_on_a_disposed_service()
    {
        using var subscription = WebPushTestRig.CreateSubscription();
        var handler = new FakeWebPushHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.Created));
        await using var provider = WebPushTestRig.CreateServiceProvider(handler);

        var service = provider.GetRequiredService<IPushNotificationService>();
        ((IDisposable)service).Dispose();

        var single = async () =>
            await service.SendToDeviceAsync(
                subscription.Json,
                new PushNotificationRequest { Title = "Hello", Body = "World" },
                AbortToken
            );
        var multicast = async () =>
            await service.SendMulticastAsync(
                [subscription.Json],
                new PushNotificationRequest { Title = "Hello", Body = "World" },
                AbortToken
            );

        await single.Should().ThrowExactlyAsync<ObjectDisposedException>();
        await multicast.Should().ThrowExactlyAsync<ObjectDisposedException>();
        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, PushFailureKind.RateLimited)]
    [InlineData(HttpStatusCode.ServiceUnavailable, PushFailureKind.Transient)]
    public async Task should_skip_in_process_retry_when_retry_after_exceeds_max_wait(
        HttpStatusCode statusCode,
        PushFailureKind expectedKind
    )
    {
        using var subscription = WebPushTestRig.CreateSubscription();
        var handler = new FakeWebPushHttpHandler(_ =>
        {
            var msg = new HttpResponseMessage(statusCode);
            msg.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(60));

            return msg;
        });
        await using var provider = WebPushTestRig.CreateServiceProvider(handler, configureResilience: resilience =>
        {
            resilience.AttemptTimeout.Timeout = TimeSpan.FromMilliseconds(100);
            resilience.TotalRequestTimeout.Timeout = TimeSpan.FromMilliseconds(200);
        });

        var service = provider.GetRequiredService<IPushNotificationService>();
        var response = await service.SendToDeviceAsync(
            subscription.Json,
            new PushNotificationRequest { Title = "Hello", Body = "World" },
            AbortToken
        );

        response.IsFailed().Should().BeTrue();
        response.FailureKind.Should().Be(expectedKind);
        response.FailureCode.Should().Be(((int)statusCode).ToString(CultureInfo.InvariantCulture));
        response.RetryAfter.Should().Be(TimeSpan.FromSeconds(60));
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task should_skip_in_process_retry_when_retry_after_http_date_exceeds_max_wait_or_lacks_date_header()
    {
        using var subscription = WebPushTestRig.CreateSubscription();
        var now = new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero);

        // Long Retry-After date relative to response Date header
        var longDateHandler = new FakeWebPushHttpHandler(_ =>
        {
            var msg = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            msg.Headers.Date = now;
            msg.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(now.AddSeconds(60));

            return msg;
        });
        await using var longDateProvider = WebPushTestRig.CreateServiceProvider(
            longDateHandler,
            configureResilience: resilience =>
            {
                resilience.AttemptTimeout.Timeout = TimeSpan.FromMilliseconds(100);
                resilience.TotalRequestTimeout.Timeout = TimeSpan.FromMilliseconds(200);
            }
        );

        var longDateResponse = await longDateProvider
            .GetRequiredService<IPushNotificationService>()
            .SendToDeviceAsync(
                subscription.Json,
                new PushNotificationRequest { Title = "Hello", Body = "World" },
                AbortToken
            );

        longDateResponse.IsFailed().Should().BeTrue();
        longDateResponse.FailureKind.Should().Be(PushFailureKind.RateLimited);
        longDateResponse.RetryAfter.Should().Be(TimeSpan.FromSeconds(60));
        longDateHandler.Requests.Should().ContainSingle();

        // Retry-After date with no Date header (unknown wait)
        var missingDateHandler = new FakeWebPushHttpHandler(_ =>
        {
            var msg = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            msg.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(now.AddSeconds(60));

            return msg;
        });
        await using var missingDateProvider = WebPushTestRig.CreateServiceProvider(
            missingDateHandler,
            configureResilience: resilience =>
            {
                resilience.AttemptTimeout.Timeout = TimeSpan.FromMilliseconds(100);
                resilience.TotalRequestTimeout.Timeout = TimeSpan.FromMilliseconds(200);
            }
        );

        var missingDateResponse = await missingDateProvider
            .GetRequiredService<IPushNotificationService>()
            .SendToDeviceAsync(
                subscription.Json,
                new PushNotificationRequest { Title = "Hello", Body = "World" },
                AbortToken
            );

        missingDateResponse.IsFailed().Should().BeTrue();
        missingDateResponse.FailureKind.Should().Be(PushFailureKind.Transient);
        missingDateResponse.RetryAfter.Should().BeNull("nothing in the response can measure the date");
        missingDateHandler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task should_honor_short_retry_after_http_date_relative_to_response_date_even_when_server_clock_is_ahead()
    {
        using var subscription = WebPushTestRig.CreateSubscription();
        // Server clock is decades ahead of local UTC, but Retry-After is only 1ms after the response Date header.
        var serverNow = new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var attempts = 0;

        var handler = new FakeWebPushHttpHandler(_ =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                var msg = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                msg.Headers.Date = serverNow;
                msg.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(
                    serverNow.AddMilliseconds(1)
                );

                return msg;
            }

            return new HttpResponseMessage(HttpStatusCode.Created);
        });

        await using var provider = WebPushTestRig.CreateServiceProvider(handler, configureResilience: resilience =>
        {
            resilience.AttemptTimeout.Timeout = TimeSpan.FromMilliseconds(250);
            resilience.TotalRequestTimeout.Timeout = TimeSpan.FromMilliseconds(500);
        });

        var response = await provider
            .GetRequiredService<IPushNotificationService>()
            .SendToDeviceAsync(
                subscription.Json,
                new PushNotificationRequest { Title = "Hello", Body = "World" },
                AbortToken
            );

        response.IsSucceeded().Should().BeTrue();
        handler.Requests.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task should_return_unregistered_without_retry_for_404_and_410(HttpStatusCode statusCode)
    {
        using var subscription = WebPushTestRig.CreateSubscription();
        var handler = new FakeWebPushHttpHandler(_ => new HttpResponseMessage(statusCode));
        await using var provider = WebPushTestRig.CreateServiceProvider(handler);

        var service = provider.GetRequiredService<IPushNotificationService>();
        var response = await service.SendToDeviceAsync(
            subscription.Json,
            new PushNotificationRequest { Title = "Hello", Body = "World" },
            AbortToken
        );

        response.IsUnregistered().Should().BeTrue();
        response.FailureKind.Should().Be(PushFailureKind.InvalidToken);
        response.FailureCode.Should().Be(((int)statusCode).ToString(CultureInfo.InvariantCulture));
        response.IsSucceeded().Should().BeFalse();
        response.IsFailed().Should().BeFalse();
        response.ClientIdentifier.Should().Be(subscription.Json);
        handler.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task should_retry_transient_http_errors_then_report_failure(HttpStatusCode statusCode)
    {
        using var subscription = WebPushTestRig.CreateSubscription();
        var handler = new FakeWebPushHttpHandler(_ => new HttpResponseMessage(statusCode));
        await using var provider = WebPushTestRig.CreateServiceProvider(handler);

        var service = provider.GetRequiredService<IPushNotificationService>();
        var response = await service.SendToDeviceAsync(
            subscription.Json,
            new PushNotificationRequest { Title = "Hello", Body = "World" },
            AbortToken
        );

        response.IsFailed().Should().BeTrue();
        response
            .FailureKind.Should()
            .Be(statusCode == HttpStatusCode.TooManyRequests ? PushFailureKind.RateLimited : PushFailureKind.Transient);
        response.FailureError.Should().Contain(((int)statusCode).ToString(CultureInfo.InvariantCulture));
        // 1 initial attempt + 2 default retries = 3 total requests.
        handler.Requests.Should().HaveCount(3);
    }

    [Fact]
    public async Task should_succeed_when_retry_recovers_after_500_with_intact_encrypted_body()
    {
        using var subscription = WebPushTestRig.CreateSubscription();
        var attempts = 0;
        var handler = new FakeWebPushHttpHandler(_ =>
        {
            var current = Interlocked.Increment(ref attempts);

            return current == 1
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : new HttpResponseMessage(HttpStatusCode.Created);
        });

        await using var provider = WebPushTestRig.CreateServiceProvider(handler);
        var service = provider.GetRequiredService<IPushNotificationService>();

        var response = await service.SendToDeviceAsync(
            subscription.Json,
            new PushNotificationRequest { Title = "Retry", Body = "Works" },
            AbortToken
        );

        response.IsSucceeded().Should().BeTrue();
        handler.Requests.Should().HaveCount(2);

        // Verify the retried request carried the complete decryptable ciphertext.
        var retried = handler.Requests.Last();
        var decrypted = WebPushTestRig.DecryptAes128Gcm(
            retried.Body,
            subscription.UserAgentKey,
            subscription.PublicKeyBytes,
            subscription.AuthBytes
        );
        using var doc = JsonDocument.Parse(decrypted);
        doc.RootElement.GetProperty("title").GetString().Should().Be("Retry");
    }

    [Fact]
    public async Task should_retry_timeout_and_transport_exceptions_then_report_failure()
    {
        using var subscription = WebPushTestRig.CreateSubscription();
        var timeoutHandler = new FakeWebPushHttpHandler(
            (_, _) => throw new TimeoutRejectedException("Attempt timed out")
        );
        await using var timeoutProvider = WebPushTestRig.CreateServiceProvider(timeoutHandler);

        var timeoutResponse = await timeoutProvider
            .GetRequiredService<IPushNotificationService>()
            .SendToDeviceAsync(
                subscription.Json,
                new PushNotificationRequest { Title = "Hello", Body = "World" },
                AbortToken
            );

        timeoutResponse.IsFailed().Should().BeTrue();
        timeoutResponse.FailureError.Should().Contain("TimeoutRejectedException");
        timeoutHandler.Requests.Should().HaveCount(3);

        var networkHandler = new FakeWebPushHttpHandler(
            (_, _) =>
                throw new HttpRequestException(
                    HttpRequestError.ConnectionError,
                    $"Connection refused to {subscription.Endpoint}"
                )
        );
        await using var networkProvider = WebPushTestRig.CreateServiceProvider(networkHandler);

        var networkResponse = await networkProvider
            .GetRequiredService<IPushNotificationService>()
            .SendToDeviceAsync(
                subscription.Json,
                new PushNotificationRequest { Title = "Hello", Body = "World" },
                AbortToken
            );

        networkResponse.IsFailed().Should().BeTrue();
        networkResponse.FailureError.Should().Be("HttpRequestException (ConnectionError)");
        networkResponse.FailureError.Should().NotContain(subscription.Endpoint);
        networkHandler.Requests.Should().HaveCount(3);
    }

    [Theory]
    [InlineData("http://push.example.test/abc")]
    [InlineData("http://localhost:8080/abc")]
    [InlineData("ftp://push.example.test/abc")]
    [InlineData("javascript:alert(1)")]
    public async Task should_refuse_non_https_endpoint_before_sending(string endpoint)
    {
        using var valid = WebPushTestRig.CreateSubscription();
        var badJson = JsonSerializer.Serialize(
            new { endpoint, keys = new { p256dh = valid.P256dh, auth = valid.Auth } }
        );

        var handler = new FakeWebPushHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.Created));
        await using var provider = WebPushTestRig.CreateServiceProvider(handler);
        var service = provider.GetRequiredService<IPushNotificationService>();

        var act = async () =>
            await service.SendToDeviceAsync(
                badJson,
                new PushNotificationRequest { Title = "Hello", Body = "World" },
                AbortToken
            );

        var ex = await act.Should().ThrowAsync<ArgumentException>();
        ex.Which.Message.Should().Contain("https").And.NotContain(endpoint);
        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("https://localhost/sub")]
    [InlineData("https://localhost./sub")]
    [InlineData("https://LOCALHOST:8443/sub")]
    [InlineData("https://\uff4c\uff4f\uff43\uff41\uff4c\uff48\uff4f\uff53\uff54/sub")]
    [InlineData("https://LOCALHOST\u3002/sub")]
    [InlineData("https://\uff11\uff12\uff17\uff0e\uff10\uff0e\uff10\uff0e\uff11/sub")]
    [InlineData("https://api.localhost/sub")]
    [InlineData("https://api.localhost./sub")]
    [InlineData("https://127.0.0.1/sub")]
    [InlineData("https://127.1/sub")]
    [InlineData("https://2130706433/sub")]
    [InlineData("https://0x7f000001/sub")]
    [InlineData("https://0.0.0.0/sub")]
    [InlineData("https://10.0.0.5/sub")]
    [InlineData("https://100.64.0.1/sub")]
    [InlineData("https://100.127.255.255/sub")]
    [InlineData("https://169.254.169.254/latest/meta-data/")]
    [InlineData("https://172.16.0.1/sub")]
    [InlineData("https://172.31.255.255/sub")]
    [InlineData("https://192.168.1.1/sub")]
    [InlineData("https://192.0.2.1/sub")]
    [InlineData("https://198.18.0.1/sub")]
    [InlineData("https://198.19.255.255/sub")]
    [InlineData("https://224.0.0.1/sub")]
    [InlineData("https://240.0.0.1/sub")]
    [InlineData("https://255.255.255.255/sub")]
    [InlineData("https://[::]/sub")]
    [InlineData("https://[::1]/sub")]
    [InlineData("https://[fe80::1]/sub")]
    [InlineData("https://[febf::1]/sub")]
    [InlineData("https://[fc00::1]/sub")]
    [InlineData("https://[fd12:3456:789a::1]/sub")]
    [InlineData("https://[ff02::1]/sub")]
    [InlineData("https://[2001::1]/sub")]
    [InlineData("https://[2001:2::1]/sub")]
    [InlineData("https://[2001:20::1]/sub")]
    [InlineData("https://[2001:db8::1]/sub")]
    [InlineData("https://[2002:a9fe:a9fe::1]/sub")]
    [InlineData("https://[2002:7f00:1::1]/sub")]
    [InlineData("https://[3fff::1]/sub")]
    [InlineData("https://[5f00::1]/sub")]
    [InlineData("https://[::ffff:127.0.0.1]/sub")]
    [InlineData("https://[::ffff:169.254.169.254]/sub")]
    [InlineData("https://[::ffff:10.0.0.1]/sub")]
    [InlineData("https://[::127.0.0.1]/sub")]
    [InlineData("https://[64:ff9b::169.254.169.254]/sub")]
    public async Task should_refuse_localhost_and_non_public_ip_literal_endpoints_before_sending(string endpoint)
    {
        using var valid = WebPushTestRig.CreateSubscription();
        var badJson = JsonSerializer.Serialize(
            new { endpoint, keys = new { p256dh = valid.P256dh, auth = valid.Auth } }
        );

        var handler = new FakeWebPushHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.Created));
        await using var provider = WebPushTestRig.CreateServiceProvider(handler);
        var service = provider.GetRequiredService<IPushNotificationService>();

        var act = async () =>
            await service.SendToDeviceAsync(
                badJson,
                new PushNotificationRequest { Title = "Hello", Body = "World" },
                AbortToken
            );

        var parsed = new Uri(endpoint);
        var ex = await act.Should().ThrowAsync<ArgumentException>();
        ex.Which.Message.Should().NotContain(endpoint).And.NotContain(parsed.Host).And.NotContain(parsed.IdnHost);
        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("https://93.184.216.34/sub/1")]
    [InlineData("https://100.63.255.255/sub/1")]
    [InlineData("https://100.128.0.0/sub/1")]
    [InlineData("https://169.253.255.255/sub/1")]
    [InlineData("https://169.255.0.0/sub/1")]
    [InlineData("https://172.15.255.255/sub/1")]
    [InlineData("https://172.32.0.0/sub/1")]
    [InlineData("https://192.167.255.255/sub/1")]
    [InlineData("https://192.169.0.0/sub/1")]
    [InlineData("https://198.17.255.255/sub/1")]
    [InlineData("https://198.20.0.0/sub/1")]
    [InlineData("https://[2606:4700::1]/sub/1")]
    [InlineData("https://[fbff::1]/sub/1")]
    [InlineData("https://[fe7f::1]/sub/1")]
    [InlineData("https://[2002:5db8:d822::1]/sub/1")]
    [InlineData("https://[::ffff:93.184.216.34]/sub/1")]
    [InlineData("https://[64:ff9b::93.184.216.34]/sub/1")]
    public async Task should_accept_public_ip_literal_endpoints(string endpoint)
    {
        using var subscription = WebPushTestRig.CreateSubscription(endpoint);
        var handler = new FakeWebPushHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.Created));
        await using var provider = WebPushTestRig.CreateServiceProvider(handler);
        var service = provider.GetRequiredService<IPushNotificationService>();

        var response = await service.SendToDeviceAsync(
            subscription.Json,
            new PushNotificationRequest { Title = "Hello", Body = "World" },
            AbortToken
        );

        response.IsSucceeded().Should().BeTrue();
        handler.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"endpoint":"https://push.example.test/abc"}""")]
    [InlineData("""{"endpoint":"https://push.example.test/abc","keys":{"p256dh":"short","auth":"short"}}""")]
    public async Task should_refuse_malformed_subscription_json_without_leaking_input(string badSubscription)
    {
        var handler = new FakeWebPushHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.Created));
        await using var provider = WebPushTestRig.CreateServiceProvider(handler);
        var service = provider.GetRequiredService<IPushNotificationService>();

        var act = async () =>
            await service.SendToDeviceAsync(
                badSubscription,
                new PushNotificationRequest { Title = "Hello", Body = "World" },
                AbortToken
            );

        var ex = await act.Should().ThrowAsync<ArgumentException>();
        ex.Which.Message.Should().NotContain("push.example.test");
        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("has:colon")]
    [InlineData("this_topic_is_longer_than_32_characters_total")]
    public async Task should_refuse_invalid_rfc_8030_topic_collapse_key(string collapseKey)
    {
        using var subscription = WebPushTestRig.CreateSubscription();
        var handler = new FakeWebPushHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.Created));
        await using var provider = WebPushTestRig.CreateServiceProvider(handler);
        var service = provider.GetRequiredService<IPushNotificationService>();

        var act = async () =>
            await service.SendToDeviceAsync(
                subscription.Json,
                new PushNotificationRequest
                {
                    Title = "Hello",
                    Body = "World",
                    CollapseKey = collapseKey,
                },
                AbortToken
            );

        await act.Should().ThrowAsync<ArgumentException>();
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task should_never_log_endpoint_or_keys_on_any_outcome()
    {
        var vapidKeys = WebPushTestRig.CreateVapidKeyPair();
        using var subscription = WebPushTestRig.CreateSubscription(
            "https://unique-push-host.example.test/secret-cap-url/9f8e7d6c5b4a"
        );
        var loggerProvider = new RecordingLoggerProvider();

        var step = 0;
        var handler = new FakeWebPushHttpHandler(
            (_, _) =>
            {
                var current = Interlocked.Increment(ref step);

                return current switch
                {
                    1 => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)),
                    2 => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)),
                    3 => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Gone)),
                    4 => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)),
                    5 or 6 or 7 => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)),
                    _ => throw new HttpRequestException(
                        HttpRequestError.ConnectionError,
                        $"Failed connecting to {subscription.Endpoint} with {vapidKeys.PrivateKey}"
                    ),
                };
            }
        );

        await using var provider = WebPushTestRig.CreateServiceProvider(
            handler,
            vapidKeys,
            loggerProvider: loggerProvider
        );
        var service = provider.GetRequiredService<IPushNotificationService>();
        var request = new PushNotificationRequest { Title = "Hi", Body = "There" };

        // Exercise success, 404, 410, 400, retried 500, and retried transport exception with endpoint/key in message.
        for (var i = 0; i < 6; i++)
        {
            _ = await service.SendToDeviceAsync(subscription.Json, request, AbortToken);
        }

        // Confirm logs were actually produced (so the negative assertion is not vacuous).
        loggerProvider.Lines.Should().NotBeEmpty();

        string[] forbiddenTokens =
        [
            subscription.Endpoint,
            "unique-push-host.example.test",
            "secret-cap-url",
            "9f8e7d6c5b4a",
            subscription.P256dh,
            subscription.Auth,
            vapidKeys.PublicKey,
            vapidKeys.PrivateKey,
        ];

        foreach (var line in loggerProvider.Lines)
        {
            foreach (var secret in forbiddenTokens)
            {
                line.Should().NotContain(secret);
            }
        }
    }

    [Fact]
    public async Task should_reject_multicast_before_sending_when_any_subscription_is_invalid()
    {
        using var good = WebPushTestRig.CreateSubscription("https://push.example.test/good");
        var bad = JsonSerializer.Serialize(
            new
            {
                endpoint = "http://push.example.test/insecure",
                keys = new { p256dh = good.P256dh, auth = good.Auth },
            }
        );

        var handler = new FakeWebPushHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.Created));
        await using var provider = WebPushTestRig.CreateServiceProvider(handler);
        var service = provider.GetRequiredService<IPushNotificationService>();

        var act = async () =>
            await service.SendMulticastAsync(
                [good.Json, bad],
                new PushNotificationRequest { Title = "Hello", Body = "World" },
                AbortToken
            );

        await act.Should().ThrowAsync<ArgumentException>();
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task should_report_mixed_multicast_outcomes_in_input_order()
    {
        using var subOk = WebPushTestRig.CreateSubscription("https://push.example.test/ok");
        using var sub404 = WebPushTestRig.CreateSubscription("https://push.example.test/missing");
        using var sub410 = WebPushTestRig.CreateSubscription("https://push.example.test/gone");
        using var sub400 = WebPushTestRig.CreateSubscription("https://push.example.test/rejected");

        var handler = new FakeWebPushHttpHandler(req =>
            req.RequestUri.AbsolutePath switch
            {
                "/ok" => new HttpResponseMessage(HttpStatusCode.Created),
                "/missing" => new HttpResponseMessage(HttpStatusCode.NotFound),
                "/gone" => new HttpResponseMessage(HttpStatusCode.Gone),
                _ => new HttpResponseMessage(HttpStatusCode.BadRequest),
            }
        );

        await using var provider = WebPushTestRig.CreateServiceProvider(handler);
        var service = provider.GetRequiredService<IPushNotificationService>();

        string[] targets = [subOk.Json, sub404.Json, sub410.Json, sub400.Json];
        var batch = await service.SendMulticastAsync(
            targets,
            new PushNotificationRequest { Title = "Batch", Body = "Update" },
            AbortToken
        );

        batch.SuccessCount.Should().Be(1);
        batch.FailureCount.Should().Be(3);
        batch.Responses.Select(r => r.ClientIdentifier).Should().Equal(targets);
        batch.Responses[0].IsSucceeded().Should().BeTrue();
        batch.Responses[1].IsUnregistered().Should().BeTrue();
        batch.Responses[2].IsUnregistered().Should().BeTrue();
        batch.Responses[3].IsFailed().Should().BeTrue();
    }

    [Fact]
    public async Task should_not_leak_endpoint_through_inner_exception_on_malformed_json()
    {
        var malformed = """{"keys":{"auth":notjson},"endpoint":"https://secret-leak.example.test/cap/abc"}""";
        var handler = new FakeWebPushHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.Created));
        await using var provider = WebPushTestRig.CreateServiceProvider(handler);
        var service = provider.GetRequiredService<IPushNotificationService>();

        var act = async () =>
            await service.SendToDeviceAsync(
                malformed,
                new PushNotificationRequest { Title = "Hello", Body = "World" },
                AbortToken
            );

        var ex = await act.Should().ThrowAsync<ArgumentException>();
        ex.Which.InnerException.Should().BeNull();
        ex.Which.ToString().Should().NotContain("secret-leak.example.test").And.NotContain("/cap/abc");
    }

    [Fact]
    public async Task should_sanitize_transport_and_caller_cancellation_exceptions_before_polly_logs()
    {
        var vapidKeys = WebPushTestRig.CreateVapidKeyPair();
        using var subscription = WebPushTestRig.CreateSubscription(
            "https://cancel-leak.example.test/cap/secret-cancel-path"
        );
        var loggerProvider = new RecordingLoggerProvider();

        // Non-caller TaskCanceledException (transport timeout) containing endpoint text: must retry and never log endpoint.
        var timeoutHandler = new FakeWebPushHttpHandler(
            (_, _) =>
                throw new TaskCanceledException(
                    $"Timed out calling {subscription.Endpoint}",
                    new TimeoutException($"Inner timeout for {subscription.Endpoint}")
                )
        );
        await using var timeoutProvider = WebPushTestRig.CreateServiceProvider(
            timeoutHandler,
            vapidKeys,
            loggerProvider: loggerProvider
        );

        var timeoutResponse = await timeoutProvider
            .GetRequiredService<IPushNotificationService>()
            .SendToDeviceAsync(
                subscription.Json,
                new PushNotificationRequest { Title = "Hello", Body = "World" },
                AbortToken
            );

        timeoutResponse.IsFailed().Should().BeTrue();
        timeoutResponse.FailureError.Should().NotContain("cancel-leak.example.test");
        timeoutHandler.Requests.Should().HaveCount(3);

        // Caller cancellation with sensitive inner exception: must rethrow sanitized OperationCanceledException with caller's token.
        using var cts = new CancellationTokenSource();
        var cancelHandler = new FakeWebPushHttpHandler(
            (_, ct) =>
            {
                cts.Cancel();

                throw new TaskCanceledException(
                    $"Canceled {subscription.Endpoint}",
                    new InvalidOperationException($"Sensitive inner {subscription.Endpoint}"),
                    ct
                );
            }
        );
        await using var cancelProvider = WebPushTestRig.CreateServiceProvider(
            cancelHandler,
            vapidKeys,
            loggerProvider: loggerProvider
        );

        var act = async () =>
            await cancelProvider
                .GetRequiredService<IPushNotificationService>()
                .SendToDeviceAsync(
                    subscription.Json,
                    new PushNotificationRequest { Title = "Hello", Body = "World" },
                    cts.Token
                );

        var canceled = await act.Should().ThrowAsync<OperationCanceledException>();
        canceled.Which.CancellationToken.Should().Be(cts.Token);
        canceled.Which.ToString().Should().NotContain("cancel-leak.example.test").And.NotContain("Sensitive inner");

        foreach (var line in loggerProvider.Lines)
        {
            line.Should().NotContain("cancel-leak.example.test").And.NotContain("secret-cancel-path");
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.Created, PushNotificationResponseStatus.Success)]
    [InlineData(HttpStatusCode.Gone, PushNotificationResponseStatus.Unregistered)]
    public async Task should_not_read_unused_response_body_when_classifying_status(
        HttpStatusCode statusCode,
        PushNotificationResponseStatus expectedStatus
    )
    {
        using var subscription = WebPushTestRig.CreateSubscription();
        var handler = new FakeWebPushHttpHandler(_ => new HttpResponseMessage(statusCode)
        {
            Content = new ThrowingHttpContent(),
        });

        await using var provider = WebPushTestRig.CreateServiceProvider(handler);
        var service = provider.GetRequiredService<IPushNotificationService>();

        var response = await service.SendToDeviceAsync(
            subscription.Json,
            new PushNotificationRequest { Title = "Hello", Body = "World" },
            AbortToken
        );

        response.Status.Should().Be(expectedStatus);
        handler.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData("https://push.example.test:443/sub/1", "https://push.example.test")]
    [InlineData("https://push.example.test:8443/sub/1", "https://push.example.test:8443")]
    [InlineData("https://xn--mnchen-3ya.example.test/sub/1", "https://münchen.example.test")]
    [InlineData("https://[2606:4700::1]/sub/1", "https://[2606:4700::1]")]
    [InlineData("https://[2606:4700::1]:8443/sub/1", "https://[2606:4700::1]:8443")]
    public async Task should_compute_rfc_8292_unicode_origin_audience(string endpoint, string expectedAudience)
    {
        var now = new DateTimeOffset(2026, 12, 17, 15, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var vapidKeys = WebPushTestRig.CreateVapidKeyPair();
        using var subscription = WebPushTestRig.CreateSubscription(endpoint);
        var handler = new FakeWebPushHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.Created));

        await using var provider = WebPushTestRig.CreateServiceProvider(handler, vapidKeys, timeProvider: clock);
        var service = provider.GetRequiredService<IPushNotificationService>();

        var response = await service.SendToDeviceAsync(
            subscription.Json,
            new PushNotificationRequest { Title = "Origin", Body = "Test" },
            AbortToken
        );

        response.IsSucceeded().Should().BeTrue();
        WebPushTestRig.VerifyVapidAuthorization(
            handler.Requests.Single().Authorization,
            vapidKeys,
            expectedAudience,
            expectedSubject: "mailto:ops@example.com",
            expectedNow: now,
            expectedLifetime: TimeSpan.FromHours(12)
        );
    }

    [Fact]
    public async Task should_refuse_endpoint_with_user_info()
    {
        using var valid = WebPushTestRig.CreateSubscription();
        var badJson = JsonSerializer.Serialize(
            new
            {
                endpoint = "https://user:pass@push.example.test/sub/1",
                keys = new { p256dh = valid.P256dh, auth = valid.Auth },
            }
        );

        var handler = new FakeWebPushHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.Created));
        await using var provider = WebPushTestRig.CreateServiceProvider(handler);
        var service = provider.GetRequiredService<IPushNotificationService>();

        var act = async () =>
            await service.SendToDeviceAsync(
                badJson,
                new PushNotificationRequest { Title = "Hello", Body = "World" },
                AbortToken
            );

        var ex = await act.Should().ThrowAsync<ArgumentException>();
        ex.Which.ToString().Should().NotContain("user:pass").And.NotContain("push.example.test");
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task should_not_trip_healthy_origin_when_unrelated_origin_returns_repeated_503s()
    {
        using var brokenSub = WebPushTestRig.CreateSubscription("https://broken-origin.example.test/sub/1");
        using var healthySub = WebPushTestRig.CreateSubscription("https://healthy-origin.example.test/sub/2");

        var handler = new FakeWebPushHttpHandler(req =>
            string.Equals(req.RequestUri.Host, "broken-origin.example.test", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.Created)
        );

        await using var provider = WebPushTestRig.CreateServiceProvider(handler);
        var service = provider.GetRequiredService<IPushNotificationService>();
        var request = new PushNotificationRequest { Title = "Hello", Body = "World" };

        // Exhaust well past the default circuit-breaker minimum throughput on the broken origin.
        for (var i = 0; i < 15; i++)
        {
            var failed = await service.SendToDeviceAsync(brokenSub.Json, request, AbortToken);
            failed.IsFailed().Should().BeTrue();
        }

        // An unrelated healthy push-service origin must still succeed immediately.
        var healthy = await service.SendToDeviceAsync(healthySub.Json, request, AbortToken);
        healthy.IsSucceeded().Should().BeTrue();
    }

    [Fact]
    public async Task should_accept_standard_base64_encoded_subscription_keys_and_encrypt_interoperably()
    {
        using var subscription = WebPushTestRig.CreateSubscription("https://push.example.test/std-b64");
        // Force bytes containing 0xFB/0xFF so Convert.ToBase64String definitely contains '+' and '/' plus '=' padding.
        byte[] authBytes =
        [
            0xFB,
            0xFF,
            0xFE,
            0x01,
            0x02,
            0x03,
            0x04,
            0x05,
            0x06,
            0x07,
            0x08,
            0x09,
            0x0A,
            0x0B,
            0x0C,
            0x0D,
        ];
        var standardP256dh = Convert.ToBase64String(subscription.PublicKeyBytes);
        var standardAuth = Convert.ToBase64String(authBytes);
        standardAuth.Should().Contain("+").And.Contain("/").And.EndWith("==");

        var standardJson = JsonSerializer.Serialize(
            new { endpoint = subscription.Endpoint, keys = new { p256dh = standardP256dh, auth = standardAuth } }
        );

        var handler = new FakeWebPushHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.Created));
        await using var provider = WebPushTestRig.CreateServiceProvider(handler);
        var service = provider.GetRequiredService<IPushNotificationService>();

        var response = await service.SendToDeviceAsync(
            standardJson,
            new PushNotificationRequest { Title = "StdBase64", Body = "Works" },
            AbortToken
        );

        response.IsSucceeded().Should().BeTrue();

        var decrypted = WebPushTestRig.DecryptAes128Gcm(
            handler.Requests.Single().Body,
            subscription.UserAgentKey,
            subscription.PublicKeyBytes,
            authBytes
        );
        using var doc = JsonDocument.Parse(decrypted);
        doc.RootElement.GetProperty("title").GetString().Should().Be("StdBase64");
        doc.RootElement.GetProperty("body").GetString().Should().Be("Works");
    }

    private sealed class ThrowingHttpContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            throw new IOException("Unused response body should never be read.");
        }

        protected override Task<Stream> CreateContentReadStreamAsync()
        {
            throw new IOException("Unused response body should never be read.");
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;

            return false;
        }
    }
}
