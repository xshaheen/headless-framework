// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Text;
using System.Text.Json;
using Headless.Emails.Aws.Testing;
using Headless.Emails.Aws.Tracking;
using Headless.Jobs;
using Headless.Notifications;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class SesCallbackTests : TestBase
{
    private const string _TopicArn = "arn:aws:sns:us-east-1:123456789012:ses-events";
    private const string _Path = "/webhooks/ses";

    private readonly SesWebhookTestSigner _signer = new(_TopicArn);

    protected override async ValueTask DisposeAsyncCore()
    {
        _signer.Dispose();
        await base.DisposeAsyncCore();
    }

    public static TheoryData<string, string, NotificationDeliveryStatus, string?> Events =>
        new()
        {
            { "Send", """ "send":{} """, NotificationDeliveryStatus.Sent, null },
            { "Delivery", """ "delivery":{} """, NotificationDeliveryStatus.Delivered, null },
            { "Open", """ "open":{} """, NotificationDeliveryStatus.Opened, null },
            { "Click", """ "click":{} """, NotificationDeliveryStatus.Clicked, null },
            { "Reject", """ "reject":{"reason":"Bad content"} """, NotificationDeliveryStatus.Failed, "Reject" },
            { "Rendering Failure", """ "failure":{} """, NotificationDeliveryStatus.Failed, "RenderingFailure" },
            {
                "Bounce",
                """ "bounce":{"bounceType":"Permanent","bounceSubType":"General"} """,
                NotificationDeliveryStatus.Bounced,
                "Permanent.General"
            },
            { "Bounce", """ "bounce":{"bounceType":"Permanent"} """, NotificationDeliveryStatus.Bounced, "Permanent" },
            { "Bounce", """ "bounce":{} """, NotificationDeliveryStatus.Bounced, null },
            {
                "Complaint",
                """ "complaint":{"complaintFeedbackType":"abuse"} """,
                NotificationDeliveryStatus.Complained,
                "abuse"
            },
            {
                "Complaint",
                """ "complaint":{"complaintSubType":"OnAccountSuppressionList"} """,
                NotificationDeliveryStatus.Complained,
                "OnAccountSuppressionList"
            },
        };

    [Theory]
    [MemberData(nameof(Events))]
    public async Task should_store_the_status_and_code_of_an_event(
        string eventType,
        string details,
        NotificationDeliveryStatus status,
        string? failureCode
    )
    {
        await using var app = await _StartAppAsync();
        var send = await _DispatchAsync(app);

        var response = await _PostEventAsync(app, eventType, details, send.CallbackToken);

        response.Should().Be(HttpStatusCode.OK);
        var record = await _GetAsync(app, send);
        record.DeliveryStatus.Should().Be(status);
        record.DeliveryFailureCode.Should().Be(failureCode);
        record.ProviderMessageId.Should().Be("ses-1");
    }

    [Theory]
    [InlineData("Bounce", """ "bounce":{"bounceType":"Transient","bounceSubType":"AutoReply"} """)]
    [InlineData("Complaint", """ "complaint":{"complaintFeedbackType":"not-spam"} """)]
    [InlineData("DeliveryDelay", """ "deliveryDelay":{} """)]
    [InlineData("SomethingNew", """ "other":{} """)]
    public async Task should_accept_an_event_that_says_nothing_about_the_result(string eventType, string details)
    {
        await using var app = await _StartAppAsync();
        var send = await _DispatchAsync(app);

        var response = await _PostEventAsync(app, eventType, details, send.CallbackToken);

        response.Should().Be(HttpStatusCode.OK);
        (await _GetAsync(app, send)).DeliveryStatus.Should().Be(NotificationDeliveryStatus.None);
    }

    [Theory]
    [InlineData("Bounce", """ "bounce":{"bounceType":"Permanent","bounceSubType":"General"} """, 1)]
    [InlineData("Bounce", """ "bounce":{"bounceType":"Transient","bounceSubType":"MailboxFull"} """, 0)]
    [InlineData("Bounce", """ "bounce":{"bounceType":"Undetermined","bounceSubType":"Undetermined"} """, 0)]
    [InlineData("Complaint", """ "complaint":{"complaintFeedbackType":"abuse"} """, 1)]
    [InlineData("Reject", """ "reject":{} """, 0)]
    public async Task should_queue_a_failure_only_when_the_address_is_dead_or_the_recipient_complained(
        string eventType,
        string details,
        int failures
    )
    {
        await using var app = await _StartAppAsync();
        var send = await _DispatchAsync(app);

        var response = await _PostEventAsync(app, eventType, details, send.CallbackToken);

        response.Should().Be(HttpStatusCode.OK);
        var queued = await app
            .Services.GetRequiredService<IJobInspector>()
            .CountRunsAsync(
                new JobRunQuery { Functions = [NotificationFailureMessage.MessageName] },
                cancellationToken: AbortToken
            );
        queued.Count.Should().Be(failures);
    }

    [Fact]
    public async Task should_keep_the_bounce_of_one_recipient_when_another_one_gets_the_email()
    {
        await using var app = await _StartAppAsync();
        var send = await _DispatchAsync(app);

        await _PostEventAsync(
            app,
            "Bounce",
            """ "bounce":{"bounceType":"Permanent","bounceSubType":"NoEmail"} """,
            send.CallbackToken
        );
        var response = await _PostEventAsync(app, "Delivery", """ "delivery":{} """, send.CallbackToken);

        response.Should().Be(HttpStatusCode.OK);
        var record = await _GetAsync(app, send);
        record.DeliveryStatus.Should().Be(NotificationDeliveryStatus.Bounced);
        record.DeliveryFailureCode.Should().Be("Permanent.NoEmail");
    }

    [Fact]
    public async Task should_accept_an_event_of_an_email_sent_outside_notifications()
    {
        await using var app = await _StartAppAsync();

        var response = await _PostEventAsync(app, "Delivery", """ "delivery":{} """, token: null);

        response.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task should_answer_404_when_the_token_matches_no_send()
    {
        await using var app = await _StartAppAsync();

        var response = await _PostEventAsync(app, "Delivery", """ "delivery":{} """, "unknown-token");

        response.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task should_confirm_the_subscription_of_a_configured_topic()
    {
        await using var app = await _StartAppAsync();

        var response = await _PostAsync(app, _signer.SignSubscriptionConfirmation());

        response.Should().Be(HttpStatusCode.OK);
        _signer.ConfirmationCount.Should().Be(1);
    }

    [Fact]
    public async Task should_answer_503_when_the_subscription_is_not_confirmed()
    {
        await using var app = await _StartAppAsync(() =>
            new FailingHandler(_signer.CreateHttpMessageHandler(), static uri =>
                uri.Query.Contains("ConfirmSubscription", StringComparison.Ordinal)
            )
        );

        var response = await _PostAsync(app, _signer.SignSubscriptionConfirmation());

        response.Should().Be(HttpStatusCode.ServiceUnavailable);
        _signer.ConfirmationCount.Should().Be(0);
    }

    [Fact]
    public async Task should_answer_503_when_the_certificate_is_unavailable()
    {
        await using var app = await _StartAppAsync(() =>
            new FailingHandler(_signer.CreateHttpMessageHandler(), static _ => true)
        );

        var response = await _PostEventAsync(app, "Delivery", """ "delivery":{} """, "token");

        response.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task should_refuse_a_message_of_another_topic()
    {
        await using var app = await _StartAppAsync();
        using var other = new SesWebhookTestSigner("arn:aws:sns:us-east-1:999999999999:other");

        (await _PostAsync(app, other.SignNotification("{}"))).Should().Be(HttpStatusCode.Unauthorized);
        (await _PostAsync(app, "not json")).Should().Be(HttpStatusCode.BadRequest);
    }

    private async Task<WebApplication> _StartAppAsync(Func<HttpMessageHandler>? handler = null)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = "Test" });
        builder.WebHost.UseTestServer();
        builder.Services.AddRoutingCore();
        builder.Services.AddLogging();
        builder.Services.AddHeadlessJobs(static jobs => jobs.DisableBackgroundServices());
        builder.Services.AddHeadlessNotifications(setup =>
            setup
                .UseInMemory()
                .UseJobsDelivery()
                .UseDeliveryFailureHandler<IdleHandler>()
                .UseSesCallbacks(options => options.TopicArns.Add(_TopicArn))
        );
        builder
            .Services.AddHttpClient(SesWebhookVerifier.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(handler ?? _signer.CreateHttpMessageHandler);

        var app = builder.Build();
        app.UseRouting();
        app.MapNotificationCallback(_Path, NotificationChannels.Email, SetupNotificationsSes.ProviderName);
        await app.StartAsync(AbortToken);

        return app;
    }

    private async Task<NotificationDispatchEntry> _DispatchAsync(WebApplication app)
    {
        var result = await app
            .Services.GetRequiredService<INotificationDispatcher>()
            .DispatchAsync(
                new NotificationRequest
                {
                    EventId = "evt-1",
                    NotificationType = "orders.shipped",
                    TemplateCode = "order_shipped",
                    Channels = [NotificationChannels.Email],
                    Recipients = [new NotificationRecipient { Kind = "user", Id = "u-1" }],
                },
                AbortToken
            );

        return result.Entries.Should().ContainSingle().Subject;
    }

    private async Task<NotificationSendRecord> _GetAsync(WebApplication app, NotificationDispatchEntry send)
    {
        var record = await app
            .Services.GetRequiredService<INotificationLedgerInspector>()
            .GetByIdAsync(send.SendId!.Value, AbortToken);

        return record!;
    }

    private Task<HttpStatusCode> _PostEventAsync(WebApplication app, string eventType, string details, string? token)
    {
        var tags = token is null
            ? "{}"
            : $$"""{"{{NotificationEmailTags.CallbackToken}}":[{{JsonSerializer.Serialize(token)}}]}""";

        return _PostAsync(
            app,
            _signer.SignNotification(
                $$"""{"eventType":"{{eventType}}","mail":{"messageId":"ses-1","tags":{{tags}}},{{details}}}"""
            )
        );
    }

    private async Task<HttpStatusCode> _PostAsync(WebApplication app, string body)
    {
        using var client = app.GetTestClient();
        using var content = new StringContent(body, Encoding.UTF8, "text/plain");
        using var response = await client.PostAsync(_Path, content, AbortToken);

        return response.StatusCode;
    }

    private sealed class FailingHandler(HttpMessageHandler inner, Func<Uri, bool> fails) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            return fails(request.RequestUri!)
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError))
                : base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class IdleHandler : INotificationDeliveryFailureHandler
    {
        public ValueTask HandleAsync(NotificationDeliveryFailure failure, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }
}
