// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Notifications;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class NotificationCallbackTokenTests : TestBase
{
    private const string _MinimalApiPath = "/minimal/webhooks/twilio/sms";
    private const string _MvcPath = "/mvc/webhooks/twilio/sms";

    [Theory]
    [InlineData(_MinimalApiPath + "?ref=tok-a")]
    [InlineData(_MinimalApiPath + "?REF=tok-a")]
    [InlineData(_MvcPath + "?ref=tok-a")]
    [InlineData(_MvcPath + "?REF=tok-a")]
    public async Task should_update_the_send_when_the_query_carries_the_token_under_the_configured_name(string url)
    {
        await using var app = await _StartAppAsync(options => options.CallbackTokenQueryParameter = "ref");
        var sendId = await _InsertSendAsync(app, "tok-a");

        var statusCode = await _PostCallbackAsync(app, url);

        statusCode.Should().Be(HttpStatusCode.OK);
        (await _GetDeliveryStatusAsync(app, sendId)).Should().Be(NotificationDeliveryStatus.Delivered);
    }

    [Theory]
    [InlineData(_MinimalApiPath)]
    [InlineData(_MvcPath)]
    public async Task should_not_find_the_send_when_the_query_carries_the_token_under_another_name(string path)
    {
        await using var app = await _StartAppAsync(options => options.CallbackTokenQueryParameter = "ref");
        var sendId = await _InsertSendAsync(app, "tok-a");

        var statusCode = await _PostCallbackAsync(app, path + "?token=tok-a");

        statusCode.Should().Be(HttpStatusCode.NotFound);
        (await _GetDeliveryStatusAsync(app, sendId)).Should().Be(NotificationDeliveryStatus.None);
    }

    [Theory]
    [InlineData("cb")]
    [InlineData("callback token&x=1")]
    [InlineData("n234567890123456789012345678901234567890123456789012345678901234")]
    public async Task should_find_the_token_in_the_link_the_sender_writes(string parameterName)
    {
        await using var app = await _StartAppAsync(options =>
        {
            options.CallbackBaseUrl = "https://api.example.com" + _MinimalApiPath;
            options.CallbackTokenQueryParameter = parameterName;
        });
        var sendId = await _InsertSendAsync(app, "tok-a");
        var link = app.Services.GetRequiredService<NotificationRequestResolver>().BuildCallbackUrl("tok-a");

        var statusCode = await _PostCallbackAsync(app, new Uri(link!).PathAndQuery);

        statusCode.Should().Be(HttpStatusCode.OK);
        (await _GetDeliveryStatusAsync(app, sendId)).Should().Be(NotificationDeliveryStatus.Delivered);
    }

    [Theory]
    [InlineData("/minimal/route/tok-route?token=tok-query")]
    [InlineData("/mvc/token/route/tok-route?token=tok-query")]
    public async Task should_prefer_the_route_token_over_the_query_token(string url)
    {
        await using var app = await _StartAppAsync();
        var routeSendId = await _InsertSendAsync(app, "tok-route");
        var querySendId = await _InsertSendAsync(app, "tok-query");

        var statusCode = await _PostCallbackAsync(app, url);

        statusCode.Should().Be(HttpStatusCode.OK);
        (await _GetDeliveryStatusAsync(app, routeSendId)).Should().Be(NotificationDeliveryStatus.Delivered);
        (await _GetDeliveryStatusAsync(app, querySendId)).Should().Be(NotificationDeliveryStatus.None);
    }

    [Fact]
    public async Task should_prefer_the_token_the_action_passes_over_the_route_and_query_tokens()
    {
        await using var app = await _StartAppAsync();
        var explicitSendId = await _InsertSendAsync(app, "tok-explicit");
        var routeSendId = await _InsertSendAsync(app, "tok-route");
        var querySendId = await _InsertSendAsync(app, "tok-query");

        var statusCode = await _PostCallbackAsync(app, "/mvc/token/explicit/tok-route?token=tok-query");

        statusCode.Should().Be(HttpStatusCode.OK);
        (await _GetDeliveryStatusAsync(app, explicitSendId)).Should().Be(NotificationDeliveryStatus.Delivered);
        (await _GetDeliveryStatusAsync(app, routeSendId)).Should().Be(NotificationDeliveryStatus.None);
        (await _GetDeliveryStatusAsync(app, querySendId)).Should().Be(NotificationDeliveryStatus.None);
    }

    [Theory]
    [InlineData(_MinimalApiPath)]
    [InlineData(_MvcPath)]
    public async Task should_leave_the_query_lookup_to_a_processor_that_replaces_the_default(string path)
    {
        var processor = new CapturingProcessor();
        await using var app = await _StartAppAsync(processor: processor);

        var statusCode = await _PostCallbackAsync(app, path + "?token=tok-a");

        statusCode.Should().Be(HttpStatusCode.OK);
        processor.Request!.CallbackToken.Should().BeNull();
        processor.Request.QueryParameters.Should().Contain("token", "tok-a");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("n2345678901234567890123456789012345678901234567890123456789012345")]
    public async Task should_stop_the_start_when_the_parameter_name_is_blank_or_too_long(string parameterName)
    {
        var start = async () =>
        {
            await using var app = await _StartAppAsync(options => options.CallbackTokenQueryParameter = parameterName);
        };

        (await start.Should().ThrowAsync<OptionsValidationException>())
            .Which.Message.Should()
            .Contain(nameof(NotificationsOptions.CallbackTokenQueryParameter));
    }

    private async Task<WebApplication> _StartAppAsync(
        Action<NotificationsOptions>? configure = null,
        INotificationCallbackProcessor? processor = null
    )
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.WebHost.UseTestServer();
        builder.Services.AddControllers().AddApplicationPart(typeof(TestNotificationWebhookController).Assembly);
        builder.Services.AddSingleton<INotificationWebhookVerifier, TokenCopyingVerifier>();

        if (processor is not null)
        {
            builder.Services.AddSingleton(processor);
        }

        builder.Services.AddHeadlessJobs(static jobs => jobs.DisableBackgroundServices());
        builder.Services.AddHeadlessMessaging(static setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
        });
        builder.Services.AddHeadlessNotifications(setup =>
        {
            setup.UseInMemory().UseMessagingDelivery();
            setup.ConfigureOptions(options => configure?.Invoke(options));
        });

        var app = builder.Build();
        app.MapNotificationCallback(_MinimalApiPath, NotificationChannels.Sms, "twilio");
        app.MapNotificationCallback("/minimal/route/{token}", NotificationChannels.Sms, "twilio");
        app.MapControllers();

        try
        {
            await app.StartAsync(AbortToken);
        }
        catch
        {
            await app.DisposeAsync();

            throw;
        }

        return app;
    }

    private async Task<Guid> _InsertSendAsync(WebApplication app, string callbackToken)
    {
        var sendId = Guid.CreateVersion7();

        await app
            .Services.GetRequiredService<INotificationLedgerStore>()
            .TryInsertAsync(
                new NotificationLedgerInsertRequest
                {
                    Id = sendId,
                    Key = new NotificationLedgerKey
                    {
                        TenantId = string.Empty,
                        EventId = callbackToken,
                        Channel = NotificationChannels.Sms,
                        RecipientKind = "user",
                        RecipientId = "u-1",
                    },
                    NotificationType = "auth.otp",
                    TemplateCode = "otp",
                    IsCritical = false,
                    SendStatus = NotificationSendStatus.Sent,
                    CallbackToken = callbackToken,
                },
                null,
                AbortToken
            );

        return sendId;
    }

    private async Task<NotificationDeliveryStatus> _GetDeliveryStatusAsync(WebApplication app, Guid sendId)
    {
        var send = await app
            .Services.GetRequiredService<INotificationLedgerInspector>()
            .GetByIdAsync(sendId, AbortToken);

        return send!.DeliveryStatus;
    }

    private async Task<HttpStatusCode> _PostCallbackAsync(WebApplication app, string url)
    {
        using var client = app.GetTestClient();
        using var content = new StringContent("{}");
        using var response = await client.PostAsync(url, content, AbortToken);

        return response.StatusCode;
    }

    private sealed class TokenCopyingVerifier : INotificationWebhookVerifier
    {
        public string Provider => "twilio";

        public string Channel => NotificationChannels.Sms;

        public ValueTask<NotificationWebhookVerificationResult> VerifyAndParseAsync(
            NotificationCallbackRequest request,
            CancellationToken cancellationToken
        )
        {
            return ValueTask.FromResult(
                NotificationWebhookVerificationResult.Verified(
                    new NotificationCallbackEvent
                    {
                        CallbackToken = request.CallbackToken,
                        ProviderMessageId = "SM-1",
                        DeliveryStatus = NotificationDeliveryStatus.Delivered,
                    }
                )
            );
        }
    }

    private sealed class CapturingProcessor : INotificationCallbackProcessor
    {
        public NotificationCallbackRequest? Request { get; private set; }

        public ValueTask<NotificationCallbackResult> ProcessAsync(
            NotificationCallbackRequest request,
            CancellationToken cancellationToken = default
        )
        {
            Request = request;

            return ValueTask.FromResult(
                new NotificationCallbackResult { Outcome = NotificationCallbackOutcome.Applied }
            );
        }
    }
}

[ApiController]
[Route("mvc/token")]
public sealed class TestNotificationTokenController : ControllerBase
{
#pragma warning disable ASP0018 // False positive: the callback endpoint reads the token from the route values.
    [HttpPost("route/{token}")]
    public Task<IActionResult> ReceiveWithRouteTokenAsync(CancellationToken ct) =>
        this.ProcessNotificationCallbackAsync(NotificationChannels.Sms, "twilio", cancellationToken: ct);

    [HttpPost("explicit/{token}")]
    public Task<IActionResult> ReceiveWithExplicitTokenAsync(CancellationToken ct) =>
        this.ProcessNotificationCallbackAsync(
            NotificationChannels.Sms,
            "twilio",
            callbackToken: "tok-explicit",
            cancellationToken: ct
        );
#pragma warning restore ASP0018
}
