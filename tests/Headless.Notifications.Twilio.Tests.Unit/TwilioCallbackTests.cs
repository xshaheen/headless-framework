// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using System.Text;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Notifications;
using Headless.Notifications.Twilio;
using Headless.Sms;
using Headless.Sms.Twilio;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class TwilioCallbackTests : TestBase
{
    private const string _DefaultUrl = "https://api.example.com/webhooks/twilio";
    private const string _OtpUrl = "https://otp.example.com/webhooks/twilio";

    [Theory]
    [InlineData("accepted", NotificationDeliveryStatus.Queued)]
    [InlineData("scheduled", NotificationDeliveryStatus.Queued)]
    [InlineData("queued", NotificationDeliveryStatus.Queued)]
    [InlineData("sending", NotificationDeliveryStatus.Queued)]
    [InlineData("sent", NotificationDeliveryStatus.Sent)]
    [InlineData("delivered", NotificationDeliveryStatus.Delivered)]
    [InlineData("read", NotificationDeliveryStatus.Opened)]
    [InlineData("undelivered", NotificationDeliveryStatus.Failed)]
    [InlineData("failed", NotificationDeliveryStatus.Failed)]
    [InlineData("canceled", NotificationDeliveryStatus.Failed)]
    public async Task should_store_the_status_of_a_callback(string messageStatus, NotificationDeliveryStatus status)
    {
        await using var provider = _CreateProvider();
        var send = await _DispatchAsync(provider);

        var result = await _PostAsync(provider, send.CallbackToken, ("MessageStatus", messageStatus));

        result.Outcome.Should().Be(NotificationCallbackOutcome.Applied);
        var record = await _GetAsync(provider, send);
        record.DeliveryStatus.Should().Be(status);
        record.ProviderMessageId.Should().Be("SM1");
    }

    [Fact]
    public async Task should_store_the_error_code_of_a_failed_message_only()
    {
        await using var provider = _CreateProvider();
        var send = await _DispatchAsync(provider);

        await _PostAsync(provider, send.CallbackToken, ("MessageStatus", "sent"), ("ErrorCode", "0"));
        (await _GetAsync(provider, send)).DeliveryFailureCode.Should().BeNull();

        await _PostAsync(provider, send.CallbackToken, ("MessageStatus", "undelivered"), ("ErrorCode", "30003"));
        (await _GetAsync(provider, send)).DeliveryFailureCode.Should().Be("30003");
    }

    [Fact]
    public async Task should_read_a_whatsapp_read_receipt_from_the_event_type()
    {
        await using var provider = _CreateProvider();
        var send = await _DispatchAsync(provider);

        await _PostAsync(provider, send.CallbackToken, ("EventType", "READ"), ("MessageStatus", "delivered"));

        (await _GetAsync(provider, send)).DeliveryStatus.Should().Be(NotificationDeliveryStatus.Opened);
    }

    [Fact]
    public async Task should_accept_a_status_it_does_not_know()
    {
        await using var provider = _CreateProvider();
        var send = await _DispatchAsync(provider);

        var result = await _PostAsync(provider, send.CallbackToken, ("MessageStatus", "receiving"));

        result.Outcome.Should().Be(NotificationCallbackOutcome.AlreadyAtOrBeyond);
        (await _GetAsync(provider, send)).DeliveryStatus.Should().Be(NotificationDeliveryStatus.None);
    }

    [Fact]
    public async Task should_find_the_send_by_message_sid_when_the_link_has_no_token()
    {
        await using var provider = _CreateProvider();
        var send = await _DispatchAsync(provider);
        await _PostAsync(provider, send.CallbackToken, ("MessageStatus", "sent"));

        var result = await _PostAsync(provider, token: null, ("MessageStatus", "delivered"));

        result.Outcome.Should().Be(NotificationCallbackOutcome.Applied);
        (await _GetAsync(provider, send)).DeliveryStatus.Should().Be(NotificationDeliveryStatus.Delivered);
    }

    [Fact]
    public async Task should_not_trust_a_token_that_the_signature_does_not_cover()
    {
        await using var provider = _CreateProvider();
        var send = await _DispatchAsync(provider);
        var request = _Request(token: null, _DefaultUrl, "default-token", ("MessageStatus", "failed"));

        var result = await _ProcessAsync(provider, request with { CallbackToken = send.CallbackToken });

        result.Outcome.Should().Be(NotificationCallbackOutcome.NotFound);
        (await _GetAsync(provider, send)).DeliveryStatus.Should().Be(NotificationDeliveryStatus.None);
    }

    [Fact]
    public async Task should_refuse_a_wrong_signature_and_a_callback_without_a_message_sid()
    {
        await using var provider = _CreateProvider();
        var wrong = _Request("t", _DefaultUrl, "wrong-token", ("MessageStatus", "sent"));
        var unsigned = wrong with { Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) };
        var withoutSid = _Request("t", _DefaultUrl, "default-token", ("MessageSid", ""), ("MessageStatus", "sent"));

        (await _ProcessAsync(provider, wrong)).Outcome.Should().Be(NotificationCallbackOutcome.InvalidSignature);
        (await _ProcessAsync(provider, unsigned)).Outcome.Should().Be(NotificationCallbackOutcome.InvalidSignature);
        (await _ProcessAsync(provider, withoutSid)).Outcome.Should().Be(NotificationCallbackOutcome.MalformedPayload);
    }

    [Fact]
    public async Task should_accept_each_listed_sender_and_refuse_the_others()
    {
        await using var all = _CreateProvider(setup => setup.UseTwilioCallbacks().UseTwilioCallbacks("otp"));
        await using var defaultOnly = _CreateProvider();
        var fromOtp = _Request("t", _OtpUrl, "otp-token", ("MessageStatus", "sent"));
        var fromDefault = _Request("t", _DefaultUrl, "default-token", ("MessageStatus", "sent"));

        (await _ProcessAsync(all, fromOtp)).Outcome.Should().Be(NotificationCallbackOutcome.NotFound);
        (await _ProcessAsync(all, fromDefault)).Outcome.Should().Be(NotificationCallbackOutcome.NotFound);
        (await _ProcessAsync(defaultOnly, fromOtp)).Outcome.Should().Be(NotificationCallbackOutcome.InvalidSignature);
    }

    [Theory]
    [InlineData("missing", "*'missing'*not registered*")]
    [InlineData("without-url", "*'without-url'*StatusCallbackUrl*")]
    public async Task should_fail_the_start_when_a_sender_cannot_verify_callbacks(string senderName, string message)
    {
        await using var provider = _CreateProvider(setup => setup.UseTwilioCallbacks(senderName));
        var validator = _GetStartupValidator(provider);

        var act = async () => await validator.ValidateAsync(AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage(message);
    }

    [Fact]
    public async Task should_start_when_every_sender_can_verify_callbacks()
    {
        await using var provider = _CreateProvider(setup => setup.UseTwilioCallbacks().UseTwilioCallbacks("otp"));
        var validator = _GetStartupValidator(provider);

        var act = async () => await validator.ValidateAsync(AbortToken);

        await act.Should().NotThrowAsync();
    }

    private static TwilioCallbackStartupValidator _GetStartupValidator(ServiceProvider provider)
    {
        return provider
            .GetServices<IHeadlessStartupValidator>()
            .OfType<TwilioCallbackStartupValidator>()
            .Should()
            .ContainSingle()
            .Subject;
    }

    private static ServiceProvider _CreateProvider(Action<HeadlessNotificationsSetupBuilder>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessJobs(static jobs => jobs.DisableBackgroundServices());
        services.AddHeadlessSms(setup =>
        {
            setup.UseTwilio(options => _Configure(options, "default-token", _DefaultUrl));
            setup.AddNamed("otp", x => x.UseTwilio(options => _Configure(options, "otp-token", _OtpUrl)));
            setup.AddNamed("without-url", x => x.UseTwilio(options => _Configure(options, "x-token", url: null)));
        });
        services.AddHeadlessNotifications(setup =>
        {
            setup.UseInMemory().UseJobsDelivery();
            (configure ?? (static s => s.UseTwilioCallbacks()))(setup);
        });

        return services.BuildServiceProvider();
    }

    private static void _Configure(TwilioSmsOptions options, string authToken, string? url)
    {
        options.Sid = "AC" + new string('1', 32);
        options.AuthToken = authToken;
        options.From = "+15550001111";
        options.StatusCallbackUrl = url;
    }

    private async Task<NotificationDispatchEntry> _DispatchAsync(ServiceProvider provider)
    {
        var result = await provider
            .GetRequiredService<INotificationDispatcher>()
            .DispatchAsync(
                new NotificationRequest
                {
                    EventId = "evt-1",
                    NotificationType = "orders.shipped",
                    TemplateCode = "order_shipped",
                    Channels = [NotificationChannels.Sms],
                    Recipients = [new NotificationRecipient { Kind = "user", Id = "u-1" }],
                },
                AbortToken
            );

        return result.Entries.Should().ContainSingle().Subject;
    }

    private async Task<NotificationSendRecord> _GetAsync(ServiceProvider provider, NotificationDispatchEntry send)
    {
        var record = await provider
            .GetRequiredService<INotificationLedgerInspector>()
            .GetByIdAsync(send.SendId!.Value, AbortToken);

        return record!;
    }

    private ValueTask<NotificationCallbackResult> _PostAsync(
        ServiceProvider provider,
        string? token,
        params (string Name, string Value)[] fields
    )
    {
        return _ProcessAsync(provider, _Request(token, _DefaultUrl, "default-token", fields));
    }

    private ValueTask<NotificationCallbackResult> _ProcessAsync(
        ServiceProvider provider,
        NotificationCallbackRequest request
    )
    {
        return provider.GetRequiredService<INotificationCallbackProcessor>().ProcessAsync(request, AbortToken);
    }

    private static NotificationCallbackRequest _Request(
        string? token,
        string url,
        string authToken,
        params (string Name, string Value)[] fields
    )
    {
        var query = token is null ? "" : $"?token={token}";
        var form = new Dictionary<string, string>(StringComparer.Ordinal) { ["MessageSid"] = "SM1" };

        foreach (var (name, value) in fields)
        {
            form[name] = value;
        }

        var signed =
            url + query + string.Concat(form.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => x.Key + x.Value));
#pragma warning disable CA5350 // Twilio signs its callbacks with HMAC-SHA1, so the test has to as well.
        var signature = Convert.ToBase64String(
            HMACSHA1.HashData(Encoding.UTF8.GetBytes(authToken), Encoding.UTF8.GetBytes(signed))
        );
#pragma warning restore CA5350

        return new NotificationCallbackRequest
        {
            Provider = SetupNotificationsTwilio.ProviderName,
            Channel = NotificationChannels.Sms,
            RawQueryString = query,
            QueryParameters = token is null
                ? null
                : new Dictionary<string, string>(StringComparer.Ordinal) { ["token"] = token },
            FormParameters = form,
            Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [TwilioWebhookValidator.SignatureHeaderName] = signature,
            },
        };
    }
}
