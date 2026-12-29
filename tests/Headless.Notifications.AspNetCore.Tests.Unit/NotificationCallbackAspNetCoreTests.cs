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
}
