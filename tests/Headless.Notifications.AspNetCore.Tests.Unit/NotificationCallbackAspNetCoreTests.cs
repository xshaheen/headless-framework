// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Text;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Notifications;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class NotificationCallbackAspNetCoreTests : TestBase
{
    [Fact]
    public async Task should_handle_minimal_api_and_mvc_callbacks_with_raw_body_form_parsing_and_status_codes()
    {
        var capturedRawBodies = new List<string>();
        var verifier = new TestTwilioVerifier(capturedRawBodies);

        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.WebHost.UseTestServer();
        builder.Services.AddControllers().AddApplicationPart(typeof(TestNotificationWebhookController).Assembly);
        builder.Services.AddSingleton<INotificationWebhookVerifier>(verifier);
        builder.Services.AddHeadlessJobs(static jobs => jobs.DisableBackgroundServices());
        builder.Services.AddHeadlessMessaging(static setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
        });
        builder.Services.AddHeadlessNotifications(setup => setup.UseInMemory().UseMessagingDelivery());

        await using var app = builder.Build();
        app.MapNotificationCallback("/minimal/webhooks/{channel}/{provider}");
        app.MapNotificationCallback("/minimal/small", NotificationChannels.Sms, "twilio", o => o.MaxBodyBytes = 16);
        app.MapNotificationCallback("/minimal/notfound-202", NotificationChannels.Sms, "twilio", o =>
            o.NotFoundStatusCode = 202
        );
        app.MapControllers();
        await app.StartAsync(AbortToken);

        var store = app.Services.GetRequiredService<INotificationLedgerStore>();
        var inspector = app.Services.GetRequiredService<INotificationLedgerInspector>();
        var sendId = Guid.CreateVersion7();

        await store.TryInsertAsync(
            new NotificationLedgerInsertRequest
            {
                Id = sendId,
                Key = new NotificationLedgerKey
                {
                    TenantId = string.Empty,
                    EventId = "evt-http-1",
                    Channel = NotificationChannels.Sms,
                    RecipientKind = "user",
                    RecipientId = "u-1",
                },
                NotificationType = "auth.otp",
                TemplateCode = "otp",
                IsCritical = false,
                SendStatus = NotificationSendStatus.Sent,
                CallbackToken = "tok-http-1",
            },
            null,
            AbortToken
        );

        using var client = app.GetTestClient();

        // 1. Minimal API: valid form-urlencoded webhook -> 200 OK, raw body preserved, delivery_status -> Sent.
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/minimal/webhooks/sms/twilio?token=tok-http-1"))
        {
            req.Headers.Add("X-Test-Sig", "valid");
            req.Content = new StringContent(
                "MessageSid=SM999&MessageStatus=sent",
                Encoding.UTF8,
                "application/x-www-form-urlencoded"
            );
            var res = await client.SendAsync(req, AbortToken);
            res.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        capturedRawBodies.Should().Contain("MessageSid=SM999&MessageStatus=sent");
        (await inspector.GetByIdAsync(sendId, AbortToken))!.DeliveryStatus.Should().Be(NotificationDeliveryStatus.Sent);

        // 2. MVC Controller: valid form-urlencoded webhook advances status to Delivered -> 200 OK.
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/mvc/webhooks/twilio/sms?token=tok-http-1"))
        {
            req.Headers.Add("X-Test-Sig", "valid");
            req.Content = new StringContent(
                "MessageSid=SM999&MessageStatus=delivered",
                Encoding.UTF8,
                "application/x-www-form-urlencoded"
            );
            var res = await client.SendAsync(req, AbortToken);
            res.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        (await inspector.GetByIdAsync(sendId, AbortToken))!
            .DeliveryStatus.Should()
            .Be(NotificationDeliveryStatus.Delivered);

        // 2b. MVC Controller with [NotificationCallbackRawBody]: preserves raw body bytes alongside form fields.
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/mvc/webhooks/twilio/sms-buffered?token=tok-http-1"))
        {
            req.Headers.Add("X-Test-Sig", "valid");
            req.Content = new StringContent(
                "MessageSid=SM999&MessageStatus=delivered&RawCheck=1",
                Encoding.UTF8,
                "application/x-www-form-urlencoded"
            );
            var res = await client.SendAsync(req, AbortToken);
            res.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        capturedRawBodies.Should().Contain("MessageSid=SM999&MessageStatus=delivered&RawCheck=1");

        // 3. Invalid signature -> 401 Unauthorized (both Minimal API and MVC).
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/mvc/webhooks/twilio/sms?token=tok-http-1"))
        {
            req.Headers.Add("X-Test-Sig", "bad");
            req.Content = new StringContent(
                "MessageSid=SM999&MessageStatus=delivered",
                Encoding.UTF8,
                "application/x-www-form-urlencoded"
            );
            var res = await client.SendAsync(req, AbortToken);
            res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        // 3b. A verifier that cannot decide now -> 503, so the provider sends the event again (both Minimal API and MVC).
        foreach (var path in new[] { "/minimal/webhooks/sms/twilio", "/mvc/webhooks/twilio/sms" })
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, path + "?token=tok-http-1");
            req.Headers.Add("X-Test-Sig", "unavailable");
            req.Content = new StringContent(
                "MessageSid=SM999&MessageStatus=delivered",
                Encoding.UTF8,
                "application/x-www-form-urlencoded"
            );
            var res = await client.SendAsync(req, AbortToken);
            res.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        }

        // 4. Unknown provider -> 404 NotFound.
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/minimal/webhooks/sms/unknown"))
        {
            req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            var res = await client.SendAsync(req, AbortToken);
            res.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        // 5. Oversized body -> 413 PayloadTooLarge.
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/minimal/small?token=tok-http-1"))
        {
            req.Headers.Add("X-Test-Sig", "valid");
            req.Content = new StringContent(new string('x', 64), Encoding.UTF8, "text/plain");
            var res = await client.SendAsync(req, AbortToken);
            res.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        }

        // 5b. MVC with [NotificationCallbackRawBody] and oversized form payload -> 413 PayloadTooLarge.
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/mvc/webhooks/twilio/sms-small?token=tok-http-1"))
        {
            req.Headers.Add("X-Test-Sig", "valid");
            req.Content = new StringContent(
                "MessageSid=SM999&MessageStatus=delivered&Padding=0123456789abcdef",
                Encoding.UTF8,
                "application/x-www-form-urlencoded"
            );
            var res = await client.SendAsync(req, AbortToken);
            res.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        }

        // 6. Configurable NotFoundStatusCode -> 202 Accepted.
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/minimal/notfound-202?token=missing-token"))
        {
            req.Headers.Add("X-Test-Sig", "valid");
            req.Content = new StringContent(
                "MessageSid=SM404&MessageStatus=delivered",
                Encoding.UTF8,
                "application/x-www-form-urlencoded"
            );
            var res = await client.SendAsync(req, AbortToken);
            res.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }
    }

    [Fact]
    public async Task should_return_4xx_instead_of_500_for_malformed_or_empty_multipart_webhooks()
    {
        var capturedRawBodies = new List<string>();
        var verifier = new TestTwilioVerifier(capturedRawBodies);

        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.WebHost.UseTestServer();
        builder.Services.AddControllers().AddApplicationPart(typeof(TestNotificationWebhookController).Assembly);
        builder.Services.AddSingleton<INotificationWebhookVerifier>(verifier);
        builder.Services.AddHeadlessJobs(static jobs => jobs.DisableBackgroundServices());
        builder.Services.AddHeadlessMessaging(static setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
        });
        builder.Services.AddHeadlessNotifications(setup => setup.UseInMemory().UseMessagingDelivery());

        await using var app = builder.Build();
        app.MapNotificationCallback("/minimal/webhooks/{channel}/{provider}");
        app.MapControllers();
        await app.StartAsync(AbortToken);

        using var client = app.GetTestClient();

        string[] rawBodyEndpoints = ["/minimal/webhooks/sms/twilio", "/mvc/webhooks/twilio/sms-buffered"];

        foreach (var endpoint in rawBodyEndpoints)
        {
            // Malformed multipart body (truncated / missing closing boundary), signed -> 400 MalformedPayload.
            using (var req = new HttpRequestMessage(HttpMethod.Post, endpoint))
            {
                req.Headers.Add("X-Test-Sig", "valid");
                req.Content = new StringContent("--abc\r\nContent-Disposition: form-data; name=\"a\"\r\n\r\nval");
                req.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(
                    "multipart/form-data; boundary=abc"
                );
                var res = await client.SendAsync(req, AbortToken);
                res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            }

            // Malformed multipart body, unsigned -> 401 InvalidSignature.
            using (var req = new HttpRequestMessage(HttpMethod.Post, endpoint))
            {
                req.Headers.Add("X-Test-Sig", "bad");
                req.Content = new StringContent("not-multipart");
                req.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(
                    "multipart/form-data; boundary=abc"
                );
                var res = await client.SendAsync(req, AbortToken);
                res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            }

            // Empty 0-byte multipart body without boundary, signed -> 400 MalformedPayload.
            using (var req = new HttpRequestMessage(HttpMethod.Post, endpoint))
            {
                req.Headers.Add("X-Test-Sig", "valid");
                req.Content = new ByteArrayContent([]);
                req.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(
                    "multipart/form-data"
                );
                var res = await client.SendAsync(req, AbortToken);
                res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            }

            // Empty 0-byte multipart body with boundary, unsigned -> 401 InvalidSignature.
            using (var req = new HttpRequestMessage(HttpMethod.Post, endpoint))
            {
                req.Headers.Add("X-Test-Sig", "bad");
                req.Content = new ByteArrayContent([]);
                req.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(
                    "multipart/form-data; boundary=abc"
                );
                var res = await client.SendAsync(req, AbortToken);
                res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            }

            // Overlong multipart boundary (> 70 chars), signed -> 400 MalformedPayload.
            using (var req = new HttpRequestMessage(HttpMethod.Post, endpoint))
            {
                req.Headers.Add("X-Test-Sig", "valid");
                var longBoundary = new string('b', 100);
                req.Content = new StringContent($"--{longBoundary}\r\n\r\nbody");
                req.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(
                    $"multipart/form-data; boundary={longBoundary}"
                );
                var res = await client.SendAsync(req, AbortToken);
                res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            }
        }

        // Unbuffered MVC action (without [NotificationCallbackRawBody]): malformed/empty multipart answers 400, never 500.
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/mvc/webhooks/twilio/sms"))
        {
            req.Headers.Add("X-Test-Sig", "valid");
            req.Content = new ByteArrayContent([]);
            req.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(
                "multipart/form-data; boundary=abc"
            );
            var res = await client.SendAsync(req, AbortToken);
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
    }

    [Fact]
    public async Task should_return_413_for_oversized_chunked_webhook_on_mvc_and_minimal_api()
    {
        var capturedRawBodies = new List<string>();
        var verifier = new TestTwilioVerifier(capturedRawBodies);

        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.WebHost.UseTestServer();
        builder.Services.AddControllers().AddApplicationPart(typeof(TestNotificationWebhookController).Assembly);
        builder.Services.AddSingleton<INotificationWebhookVerifier>(verifier);
        builder.Services.AddHeadlessJobs(static jobs => jobs.DisableBackgroundServices());
        builder.Services.AddHeadlessMessaging(static setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
        });
        builder.Services.AddHeadlessNotifications(setup => setup.UseInMemory().UseMessagingDelivery());

        await using var app = builder.Build();
        app.MapNotificationCallback("/minimal/small", NotificationChannels.Sms, "twilio", o => o.MaxBodyBytes = 16);
        app.MapControllers();
        await app.StartAsync(AbortToken);

        using var client = app.GetTestClient();

        // Oversized chunked request (no Content-Length) on MVC [NotificationCallbackRawBody(MaxBodyBytes = 16)] -> 413.
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/mvc/webhooks/twilio/sms-small-attr"))
        {
            req.Headers.Add("X-Test-Sig", "valid");
            req.Content = new UnknownLengthContent("0123456789abcdefX", "application/x-www-form-urlencoded");
            var res = await client.SendAsync(req, AbortToken);
            res.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        }

        // Oversized chunked request (no Content-Length) when only [NotificationCallbackRawBody(MaxBodyBytes = 16)] caps size -> 413.
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/mvc/webhooks/twilio/sms-attr-only-limit"))
        {
            req.Headers.Add("X-Test-Sig", "valid");
            req.Content = new UnknownLengthContent("0123456789abcdefX", "application/x-www-form-urlencoded");
            var res = await client.SendAsync(req, AbortToken);
            res.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        }

        // Oversized chunked request on Minimal API -> 413.
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/minimal/small"))
        {
            req.Headers.Add("X-Test-Sig", "valid");
            req.Content = new UnknownLengthContent("0123456789abcdefX", "application/x-www-form-urlencoded");
            var res = await client.SendAsync(req, AbortToken);
            res.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        }

        // Boundary check: exact 16-byte chunked request is accepted (reaches verifier -> 401 for bad sig, not 413).
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/mvc/webhooks/twilio/sms-small-attr"))
        {
            req.Headers.Add("X-Test-Sig", "bad");
            req.Content = new UnknownLengthContent("0123456789abcdef", "application/x-www-form-urlencoded");
            var res = await client.SendAsync(req, AbortToken);
            res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
    }

    [Fact]
    public async Task should_return_4xx_instead_of_500_for_oversized_multipart_boundary_on_minimal_api_and_mvc()
    {
        var capturedRawBodies = new List<string>();
        var verifier = new TestTwilioVerifier(capturedRawBodies);

        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.WebHost.UseTestServer();
        builder.Services.AddControllers().AddApplicationPart(typeof(TestNotificationWebhookController).Assembly);
        builder.Services.AddSingleton<INotificationWebhookVerifier>(verifier);
        builder.Services.AddHeadlessJobs(static jobs => jobs.DisableBackgroundServices());
        builder.Services.AddHeadlessMessaging(static setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
        });
        builder.Services.AddHeadlessNotifications(setup => setup.UseInMemory().UseMessagingDelivery());

        await using var app = builder.Build();
        app.MapNotificationCallback("/minimal/webhooks/{channel}/{provider}");
        app.MapControllers();
        await app.StartAsync(AbortToken);

        using var client = app.GetTestClient();

        string[] rawBodyEndpoints = ["/minimal/webhooks/sms/twilio", "/mvc/webhooks/twilio/sms-buffered"];
        var hugeBoundary = new string('b', 4090);
        var overLimitBoundary = new string('c', 129);
        var maxAllowedBoundary = new string('d', 128);

        foreach (var endpoint in rawBodyEndpoints)
        {
            // Boundary exceeding MultipartReader's 4 KiB buffer, unsigned -> 401 InvalidSignature (never 500).
            using (var req = new HttpRequestMessage(HttpMethod.Post, endpoint))
            {
                req.Headers.Add("X-Test-Sig", "bad");
                req.Content = new StringContent("x");
                req.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(
                    $"multipart/form-data; boundary={hugeBoundary}"
                );
                var res = await client.SendAsync(req, AbortToken);
                res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            }

            // Boundary exceeding MultipartReader's 4 KiB buffer, signed -> 400 MalformedPayload (never 500).
            using (var req = new HttpRequestMessage(HttpMethod.Post, endpoint))
            {
                req.Headers.Add("X-Test-Sig", "valid");
                req.Content = new StringContent("x");
                req.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(
                    $"multipart/form-data; boundary={hugeBoundary}"
                );
                var res = await client.SendAsync(req, AbortToken);
                res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            }

            // Boundary exceeding FormOptions.DefaultMultipartBoundaryLengthLimit (128), even with valid form body -> 400.
            using (var req = new HttpRequestMessage(HttpMethod.Post, $"{endpoint}?token=missing-token"))
            {
                req.Headers.Add("X-Test-Sig", "valid");
                req.Content = new StringContent(
                    $"--{overLimitBoundary}\r\nContent-Disposition: form-data; name=\"MessageStatus\"\r\n\r\ndelivered\r\n--{overLimitBoundary}--\r\n"
                );
                req.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(
                    $"multipart/form-data; boundary={overLimitBoundary}"
                );
                var res = await client.SendAsync(req, AbortToken);
                res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            }

            // Boundary at exact FormOptions.DefaultMultipartBoundaryLengthLimit (128) parses form fields -> 404 NotFound.
            using (var req = new HttpRequestMessage(HttpMethod.Post, $"{endpoint}?token=missing-token"))
            {
                req.Headers.Add("X-Test-Sig", "valid");
                req.Content = new StringContent(
                    $"--{maxAllowedBoundary}\r\nContent-Disposition: form-data; name=\"MessageStatus\"\r\n\r\ndelivered\r\n--{maxAllowedBoundary}--\r\n"
                );
                req.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(
                    $"multipart/form-data; boundary={maxAllowedBoundary}"
                );
                var res = await client.SendAsync(req, AbortToken);
                res.StatusCode.Should().Be(HttpStatusCode.NotFound);
            }
        }
    }

    [Fact]
    public async Task should_return_413_when_method_raw_body_attribute_exceeds_class_attribute_limit()
    {
        var capturedRawBodies = new List<string>();
        var verifier = new TestTwilioVerifier(capturedRawBodies);

        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.WebHost.UseTestServer();
        builder.Services.AddControllers().AddApplicationPart(typeof(TestNotificationWebhookController).Assembly);
        builder.Services.AddSingleton<INotificationWebhookVerifier>(verifier);
        builder.Services.AddHeadlessJobs(static jobs => jobs.DisableBackgroundServices());
        builder.Services.AddHeadlessMessaging(static setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
        });
        builder.Services.AddHeadlessNotifications(setup => setup.UseInMemory().UseMessagingDelivery());

        await using var app = builder.Build();
        app.MapControllers();
        await app.StartAsync(AbortToken);

        using var client = app.GetTestClient();

        // Class [NotificationCallbackRawBody(MaxBodyBytes = 16)] + Method [NotificationCallbackRawBody(MaxBodyBytes = 1024)]:
        // a 32-byte chunked body exceeds the class buffer limit and must return 413 instead of 500.
        using (
            var req = new HttpRequestMessage(
                HttpMethod.Post,
                "/mvc/webhooks-class-buffered/twilio/sms-wider-action-limit"
            )
        )
        {
            req.Headers.Add("X-Test-Sig", "valid");
            req.Content = new UnknownLengthContent(new string('x', 32), "application/x-www-form-urlencoded");
            var res = await client.SendAsync(req, AbortToken);
            res.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        }

        // Exact 16-byte chunked body stays within the clamped limit and reaches the verifier -> 401 for bad sig.
        using (
            var req = new HttpRequestMessage(
                HttpMethod.Post,
                "/mvc/webhooks-class-buffered/twilio/sms-wider-action-limit"
            )
        )
        {
            req.Headers.Add("X-Test-Sig", "bad");
            req.Content = new UnknownLengthContent("0123456789abcdef", "application/x-www-form-urlencoded");
            var res = await client.SendAsync(req, AbortToken);
            res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        // Class [NotificationCallbackRawBody(MaxBodyBytes = 1024)] + Method [NotificationCallbackRawBody(MaxBodyBytes = 16)]:
        // the tighter action limit still enforces 413 on a 17-byte chunked body.
        using (
            var req = new HttpRequestMessage(
                HttpMethod.Post,
                "/mvc/webhooks-class-wide-buffered/twilio/sms-tighter-action-limit"
            )
        )
        {
            req.Headers.Add("X-Test-Sig", "valid");
            req.Content = new UnknownLengthContent("0123456789abcdefX", "application/x-www-form-urlencoded");
            var res = await client.SendAsync(req, AbortToken);
            res.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        }
    }

    private sealed class UnknownLengthContent : HttpContent
    {
        private readonly byte[] _bytes;

        public UnknownLengthContent(string body, string mediaType)
        {
            _bytes = Encoding.UTF8.GetBytes(body);
            Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(mediaType);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(_bytes).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }
    }

    private sealed class TestTwilioVerifier(List<string> rawBodies) : INotificationWebhookVerifier
    {
        public string Provider => "twilio";

        public string Channel => NotificationChannels.Sms;

        public ValueTask<NotificationWebhookVerificationResult> VerifyAndParseAsync(
            NotificationCallbackRequest request,
            CancellationToken cancellationToken
        )
        {
            rawBodies.Add(Encoding.UTF8.GetString(request.RawBody.Span));

            if (request.Headers.GetValueOrDefault("X-Test-Sig") is "unavailable")
            {
                return ValueTask.FromResult(NotificationWebhookVerificationResult.Unavailable("Try again later"));
            }

            if (
                !request.Headers.TryGetValue("X-Test-Sig", out var sig)
                || !string.Equals(sig, "valid", StringComparison.Ordinal)
            )
            {
                return ValueTask.FromResult(
                    NotificationWebhookVerificationResult.InvalidSignature("Invalid signature")
                );
            }

            if (
                request.FormParameters is null
                || !request.FormParameters.TryGetValue("MessageStatus", out var statusText)
            )
            {
                return ValueTask.FromResult(
                    NotificationWebhookVerificationResult.MalformedPayload("Missing MessageStatus")
                );
            }

            var status = statusText switch
            {
                "sent" => NotificationDeliveryStatus.Sent,
                "delivered" => NotificationDeliveryStatus.Delivered,
                _ => NotificationDeliveryStatus.Queued,
            };

            request.FormParameters.TryGetValue("MessageSid", out var sid);

            return ValueTask.FromResult(
                NotificationWebhookVerificationResult.Verified(
                    new NotificationCallbackEvent
                    {
                        CallbackToken = request.CallbackToken,
                        ProviderMessageId = sid,
                        DeliveryStatus = status,
                    }
                )
            );
        }
    }
}

[ApiController]
[Route("mvc/webhooks")]
public sealed class TestNotificationWebhookController : ControllerBase
{
    [HttpPost("twilio/sms")]
    public Task<IActionResult> ReceiveTwilioSmsAsync(CancellationToken ct) =>
        this.ProcessNotificationCallbackAsync(NotificationChannels.Sms, "twilio", cancellationToken: ct);

    [HttpPost("twilio/sms-buffered")]
    [NotificationCallbackRawBody]
    public Task<IActionResult> ReceiveTwilioSmsBufferedAsync(CancellationToken ct) =>
        this.ProcessNotificationCallbackAsync(NotificationChannels.Sms, "twilio", cancellationToken: ct);

    [HttpPost("twilio/sms-small")]
    [NotificationCallbackRawBody]
    public Task<IActionResult> ReceiveTwilioSmsSmallAsync(CancellationToken ct) =>
        this.ProcessNotificationCallbackAsync(
            NotificationChannels.Sms,
            "twilio",
            configure: o => o.MaxBodyBytes = 16,
            cancellationToken: ct
        );

    [HttpPost("twilio/sms-small-attr")]
    [NotificationCallbackRawBody(MaxBodyBytes = 16)]
    public Task<IActionResult> ReceiveTwilioSmsSmallAttrAsync(CancellationToken ct) =>
        this.ProcessNotificationCallbackAsync(
            NotificationChannels.Sms,
            "twilio",
            configure: o => o.MaxBodyBytes = 16,
            cancellationToken: ct
        );

    [HttpPost("twilio/sms-attr-only-limit")]
    [NotificationCallbackRawBody(MaxBodyBytes = 16)]
    public Task<IActionResult> ReceiveTwilioSmsAttrOnlyLimitAsync(CancellationToken ct) =>
        this.ProcessNotificationCallbackAsync(NotificationChannels.Sms, "twilio", cancellationToken: ct);
}

[ApiController]
[Route("mvc/webhooks-class-buffered")]
[NotificationCallbackRawBody(MaxBodyBytes = 16)]
public sealed class TestClassBufferedNotificationWebhookController : ControllerBase
{
    [HttpPost("twilio/sms-wider-action-limit")]
    [NotificationCallbackRawBody(MaxBodyBytes = 1024)]
    public Task<IActionResult> ReceiveTwilioSmsWithWiderActionLimitAsync(CancellationToken ct) =>
        this.ProcessNotificationCallbackAsync(NotificationChannels.Sms, "twilio", cancellationToken: ct);
}

[ApiController]
[Route("mvc/webhooks-class-wide-buffered")]
[NotificationCallbackRawBody(MaxBodyBytes = 1024)]
public sealed class TestClassWideBufferedNotificationWebhookController : ControllerBase
{
    [HttpPost("twilio/sms-tighter-action-limit")]
    [NotificationCallbackRawBody(MaxBodyBytes = 16)]
    public Task<IActionResult> ReceiveTwilioSmsWithTighterActionLimitAsync(CancellationToken ct) =>
        this.ProcessNotificationCallbackAsync(NotificationChannels.Sms, "twilio", cancellationToken: ct);
}
