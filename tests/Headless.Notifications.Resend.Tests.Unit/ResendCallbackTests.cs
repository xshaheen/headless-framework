// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Text;
using System.Text.Json;
using Headless.Emails.Resend.Tracking;
using Headless.Jobs;
using Headless.Notifications;
using Headless.Notifications.Resend;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class ResendCallbackTests : TestBase
{
    private static readonly string _Secret = "whsec_" + Convert.ToBase64String("secret-secret-secret"u8);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero));

    public static TheoryData<string, string, NotificationDeliveryStatus, string?> Events =>
        new()
        {
            { "email.scheduled", "", NotificationDeliveryStatus.Queued, null },
            { "email.sent", "", NotificationDeliveryStatus.Sent, null },
            { "email.delivered", "", NotificationDeliveryStatus.Delivered, null },
            { "email.opened", "", NotificationDeliveryStatus.Opened, null },
            { "email.clicked", "", NotificationDeliveryStatus.Clicked, null },
            {
                "email.failed",
                ""","failed":{"reason":"reached_daily_quota"}""",
                NotificationDeliveryStatus.Failed,
                "reached_daily_quota"
            },
            {
                "email.failed",
                ""","failed":{"reason":"The address user@example.com is invalid"}""",
                NotificationDeliveryStatus.Failed,
                null
            },
            {
                "email.suppressed",
                ""","suppressed":{"message":"m","type":"OnAccountSuppressionList"}""",
                NotificationDeliveryStatus.Failed,
                "OnAccountSuppressionList"
            },
            {
                "email.bounced",
                ""","bounce":{"message":"m","type":"Permanent","subType":"General"}""",
                NotificationDeliveryStatus.Bounced,
                "Permanent.General"
            },
            {
                "email.bounced",
                ""","bounce":{"message":"m","type":"Permanent"}""",
                NotificationDeliveryStatus.Bounced,
                "Permanent"
            },
            { "email.complained", "", NotificationDeliveryStatus.Complained, null },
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
        await using var provider = _CreateProvider();
        var send = await _DispatchAsync(provider);

        var result = await _PostAsync(provider, _Event(eventType, details, send.CallbackToken));

        result.Outcome.Should().Be(NotificationCallbackOutcome.Applied);
        var record = await _GetAsync(provider, send);
        record.DeliveryStatus.Should().Be(status);
        record.DeliveryFailureCode.Should().Be(failureCode);
        record.ProviderMessageId.Should().Be("re-1");
    }

    [Theory]
    [InlineData("email.delivery_delayed", "")]
    [InlineData("email.bounced", ""","bounce":{"message":"m","type":"Transient","subType":"AutoReply"}""")]
    [InlineData("email.something_new", "")]
    public async Task should_accept_an_event_that_says_nothing_about_the_result(string eventType, string details)
    {
        await using var provider = _CreateProvider();
        var send = await _DispatchAsync(provider);

        var result = await _PostAsync(provider, _Event(eventType, details, send.CallbackToken));

        result.Outcome.Should().Be(NotificationCallbackOutcome.AlreadyAtOrBeyond);
        (await _GetAsync(provider, send)).DeliveryStatus.Should().Be(NotificationDeliveryStatus.None);
    }

    [Theory]
    [InlineData("email.bounced", ""","bounce":{"message":"m","type":"Permanent","subType":"General"}""", 1)]
    [InlineData("email.bounced", ""","bounce":{"message":"m","type":"Transient","subType":"MailboxFull"}""", 0)]
    [InlineData("email.bounced", ""","bounce":{"message":"m","type":"Undetermined"}""", 0)]
    [InlineData("email.complained", "", 1)]
    [InlineData("email.failed", ""","failed":{"reason":"reached_daily_quota"}""", 0)]
    public async Task should_queue_a_failure_only_when_the_address_is_dead_or_the_recipient_complained(
        string eventType,
        string details,
        int failures
    )
    {
        await using var provider = _CreateProvider();
        var send = await _DispatchAsync(provider);

        var result = await _PostAsync(provider, _Event(eventType, details, send.CallbackToken));

        result.Outcome.Should().Be(NotificationCallbackOutcome.Applied);
        var queued = await provider
            .GetRequiredService<IJobInspector>()
            .CountRunsAsync(
                new JobRunQuery { Functions = [NotificationFailureMessage.MessageName] },
                cancellationToken: AbortToken
            );
        queued.Count.Should().Be(failures);
    }

    [Fact]
    public async Task should_accept_an_event_without_the_tag_and_not_find_an_unknown_token()
    {
        await using var provider = _CreateProvider();

        (await _PostAsync(provider, _Event("email.delivered", "", token: null)))
            .Outcome.Should()
            .Be(NotificationCallbackOutcome.AlreadyAtOrBeyond);
        (await _PostAsync(provider, _Event("email.delivered", "", "unknown-token")))
            .Outcome.Should()
            .Be(NotificationCallbackOutcome.NotFound);
    }

    [Fact]
    public async Task should_refuse_a_wrong_or_old_signature_and_a_body_that_is_not_an_event()
    {
        await using var provider = _CreateProvider();
        var body = _Event("email.delivered", "", "token");

        (await _PostAsync(provider, body, secret: "whsec_" + Convert.ToBase64String("other-secret"u8)))
            .Outcome.Should()
            .Be(NotificationCallbackOutcome.InvalidSignature);
        (await _PostAsync(provider, body, age: TimeSpan.FromMinutes(6)))
            .Outcome.Should()
            .Be(NotificationCallbackOutcome.InvalidSignature);
        (await _PostAsync(provider, "{}")).Outcome.Should().Be(NotificationCallbackOutcome.MalformedPayload);
    }

    [Theory]
    [InlineData("")]
    [InlineData("whsec_")]
    [InlineData("whsec_   ")]
    [InlineData("re_123_not_base64")]
    public async Task should_refuse_options_without_a_signing_secret(string secret)
    {
        await using var provider = _CreateProvider(setup =>
            setup.UseResendCallbacks(options => options.SigningSecret = secret)
        );

        var act = () => provider.GetRequiredService<IOptions<ResendCallbackOptions>>().Value;

        act.Should().Throw<OptionsValidationException>();
    }

    [Fact]
    public async Task should_read_the_secret_from_every_configuration_source()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([new($"{ResendCallbackOptions.SectionPath}:SigningSecret", _Secret)])
            .Build();
        Action<HeadlessNotificationsSetupBuilder>[] setups =
        [
            setup => setup.UseResendCallbacks(),
            setup => setup.UseResendCallbacks(configuration.GetSection(ResendCallbackOptions.SectionPath)),
            setup => setup.UseResendCallbacks((options, _) => options.SigningSecret = _Secret),
        ];

        foreach (var configure in setups)
        {
            await using var provider = _CreateProvider(configure, configuration);

            var options = provider.GetRequiredService<IOptions<ResendCallbackOptions>>().Value;

            options.SigningSecret.Should().Be(_Secret);
            options.ToString().Should().NotContain(_Secret);
        }
    }

    private ServiceProvider _CreateProvider(
        Action<HeadlessNotificationsSetupBuilder>? configure = null,
        IConfiguration? configuration = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton(configuration ?? new ConfigurationBuilder().Build());
        services.AddHeadlessJobs(static jobs => jobs.DisableBackgroundServices());
        services.AddHeadlessNotifications(setup =>
        {
            setup.UseInMemory().UseJobsDelivery().UseDeliveryFailureHandler<IdleHandler>();
            (configure ?? (static s => s.UseResendCallbacks(options => options.SigningSecret = _Secret)))(setup);
        });

        return services.BuildServiceProvider();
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
                    Channels = [NotificationChannels.Email],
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

    private static string _Event(string eventType, string details, string? token)
    {
        var tags = token is null
            ? ""
            : $$""","tags":{"{{NotificationEmailTags.CallbackToken}}":{{JsonSerializer.Serialize(token)}}}""";

        return $$$"""{"type":"{{{eventType}}}","created_at":"2027-01-01T11:59:59Z","data":{"email_id":"re-1"{{{tags}}}{{{details}}}}}""";
    }

    private ValueTask<NotificationCallbackResult> _PostAsync(
        ServiceProvider provider,
        string body,
        string? secret = null,
        TimeSpan age = default
    )
    {
        var timestamp = (_clock.GetUtcNow() - age).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

        return provider
            .GetRequiredService<INotificationCallbackProcessor>()
            .ProcessAsync(
                new NotificationCallbackRequest
                {
                    Provider = SetupNotificationsResend.ProviderName,
                    Channel = NotificationChannels.Email,
                    RawBody = Encoding.UTF8.GetBytes(body),
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        [ResendWebhookVerifier.SvixIdHeader] = "msg-1",
                        [ResendWebhookVerifier.SvixTimestampHeader] = timestamp,
                        [ResendWebhookVerifier.SvixSignatureHeader] = ResendWebhookVerifier.ComputeSignature(
                            body,
                            "msg-1",
                            timestamp,
                            secret ?? _Secret
                        ),
                    },
                },
                AbortToken
            );
    }

    private sealed class IdleHandler : INotificationDeliveryFailureHandler
    {
        public ValueTask HandleAsync(NotificationDeliveryFailure failure, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }
}
