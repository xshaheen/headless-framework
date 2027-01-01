// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Emails;
using Headless.Messaging;
using Headless.Notifications;
using Headless.Notifications.Testing;
using Headless.PushNotifications;
using Headless.Sms;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>Provider text can repeat the address it rejected, so by default no trace of it may stay behind.</summary>
public sealed class NotificationProviderErrorTextTests : TestBase
{
    private const string _Address = "patient@example.com";
    private const string _ProviderText = $"Recipient {_Address} was rejected";

    private static readonly NotificationReference _Reference = new("receipt", "42");

    [Theory]
    [InlineData(NotificationChannels.Email, "MessageRejected")]
    [InlineData(NotificationChannels.Sms, "21211")]
    [InlineData(NotificationChannels.Push, "BadDeviceToken")]
    public async Task should_store_the_code_and_no_provider_text_when_a_built_in_channel_fails(
        string channel,
        string code
    )
    {
        var (record, attempt) = await _SendAsync(channel, code, thrown: false, storeText: false);

        record.SendStatus.Should().Be(NotificationSendStatus.Failed);
        record.FailureCode.Should().Be(code);
        record.FailureError.Should().NotBeNullOrWhiteSpace();
        record.ToString().Should().NotContain(_Address);
        attempt.Result.FailureCode.Should().Be(code);
        attempt.ToString().Should().NotContain(_Address);
    }

    [Theory]
    [InlineData(NotificationChannels.Email)]
    [InlineData(NotificationChannels.Sms)]
    [InlineData(NotificationChannels.Push)]
    public async Task should_store_no_exception_message_when_a_provider_throws(string channel)
    {
        var (record, attempt) = await _SendAsync(channel, code: null, thrown: true, storeText: false);

        record.SendStatus.Should().Be(NotificationSendStatus.Unknown);
        record.FailureKind.Should().Be(nameof(InvalidOperationException));
        record.FailureError.Should().Contain(nameof(InvalidOperationException));
        record.ToString().Should().NotContain(_Address);
        attempt.ToString().Should().NotContain(_Address);
    }

    [Theory]
    [InlineData(NotificationChannels.Email, false)]
    [InlineData(NotificationChannels.Email, true)]
    [InlineData(NotificationChannels.Sms, false)]
    [InlineData(NotificationChannels.Sms, true)]
    [InlineData(NotificationChannels.Push, false)]
    [InlineData(NotificationChannels.Push, true)]
    public async Task should_store_provider_text_when_the_application_opts_in(string channel, bool thrown)
    {
        var (record, attempt) = await _SendAsync(channel, "some_code", thrown, storeText: true);

        record.FailureError.Should().Contain(_ProviderText);
        attempt.Result.FailureError.Should().Contain(_ProviderText);
        attempt.Result.ProviderErrorText.Should().Contain(_ProviderText);
    }

    [Fact]
    public async Task should_tell_observers_which_send_and_attempt_completed()
    {
        var (record, attempt) = await _SendAsync(
            NotificationChannels.Email,
            "MessageRejected",
            thrown: false,
            storeText: false
        );

        attempt.SendId.Should().Be(record.Id);
        attempt.Key.EventId.Should().Be(record.EventId);
        attempt.Key.Channel.Should().Be(record.Channel);
        attempt.NotificationType.Should().Be("orders.shipped");
        attempt.AttemptCount.Should().Be(1);
        attempt.Reference.Should().Be(_Reference);
        record.Reference.Should().Be(_Reference);
    }

    [Theory]
    [InlineData("patient@example.com")]
    [InlineData("two words")]
    [InlineData("")]
    [InlineData("line\nbreak")]
    public async Task should_drop_a_code_that_is_not_shaped_like_a_code(string code)
    {
        var (record, attempt) = await _SendAsync(NotificationChannels.Email, code, thrown: false, storeText: false);

        record.SendStatus.Should().Be(NotificationSendStatus.Failed);
        record.FailureCode.Should().BeNull();
        attempt.Result.FailureCode.Should().BeNull();
    }

    private async Task<(NotificationSendRecord Record, RecordedNotificationAttempt Attempt)> _SendAsync(
        string channel,
        string? code,
        bool thrown,
        bool storeText
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<ICommittedQueue>());
        services.AddSingleton(_EmailSender(code, thrown));
        services.AddSingleton(_SmsSender(code, thrown));
        services.AddSingleton(_PushService(code, thrown));
        services.AddHeadlessNotifications(setup =>
        {
            setup.UseInMemory();
            setup.UseMessagingDelivery();
            setup.ConfigureOptions(options => options.StoreProviderErrorText = storeText);
            setup.Services.AddSingleton<INotificationRenderer>(
                new DelegateNotificationRenderer((_, _) => ValueTask.FromResult(_Render(channel)))
            );
        });
        services.AddNotificationTestHarness();

        await using var provider = services.BuildServiceProvider();
        var sendId = Guid.CreateVersion7();
        await provider
            .GetRequiredService<INotificationLedgerStore>()
            .TryInsertAsync(
                new NotificationLedgerInsertRequest
                {
                    Id = sendId,
                    Key = new NotificationLedgerKey
                    {
                        TenantId = string.Empty,
                        EventId = $"evt-{sendId:N}",
                        Channel = channel,
                        RecipientKind = "user",
                        RecipientId = "u-1",
                    },
                    NotificationType = "orders.shipped",
                    TemplateCode = "order_shipped",
                    IsCritical = false,
                    SendStatus = NotificationSendStatus.Pending,
                    Reference = _Reference,
                },
                unitOfWork: null,
                AbortToken
            );

        await provider
            .GetRequiredService<NotificationSendExecutor>()
            .ExecuteAsync(new NotificationDispatchMessage { SendId = sendId }, AbortToken);

        var record = await provider.GetRequiredService<INotificationLedgerInspector>().GetByIdAsync(sendId, AbortToken);
        var attempt = provider.GetRequiredService<NotificationTestHarness>().Attempts.Should().ContainSingle().Subject;

        return (record!, attempt);
    }

    private static IEmailSender _EmailSender(string? code, bool thrown)
    {
        var sender = Substitute.For<IEmailSender>();
        sender
            .SendAsync(Arg.Any<SendSingleEmailRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
                thrown
                    ? throw new InvalidOperationException(_ProviderText)
                    : ValueTask.FromResult(
                        SendSingleEmailResponse.Failed(
                            _ProviderText,
                            EmailFailureKind.MessageRejected,
                            failureCode: code
                        )
                    )
            );

        return sender;
    }

    private static ISmsSender _SmsSender(string? code, bool thrown)
    {
        var sender = Substitute.For<ISmsSender>();
        sender
            .SendAsync(Arg.Any<SendSingleSmsRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
                thrown
                    ? throw new InvalidOperationException(_ProviderText)
                    : ValueTask.FromResult(
                        SendSingleSmsResponse.Failed(_ProviderText, SmsFailureKind.InvalidRecipient, failureCode: code)
                    )
            );

        return sender;
    }

    private static IPushNotificationService _PushService(string? code, bool thrown)
    {
        var service = Substitute.For<IPushNotificationService>();
        service
            .SendToDeviceAsync(Arg.Any<string>(), Arg.Any<PushNotificationRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
                thrown
                    ? throw new InvalidOperationException(_ProviderText)
                    : ValueTask.FromResult(
                        PushNotificationResponse.Failed(
                            "device-1",
                            _ProviderText,
                            PushFailureKind.InvalidPayload,
                            failureCode: code
                        )
                    )
            );

        return service;
    }

    private static RenderedNotification _Render(string channel)
    {
        return channel switch
        {
            NotificationChannels.Email => RenderedNotification.ForEmail(
                new SendSingleEmailRequest
                {
                    From = "noreply@example.com",
                    Destination = new EmailRequestDestination { ToAddresses = [new EmailRequestAddress(_Address)] },
                    Subject = "Subject",
                    MessageText = "Body",
                }
            ),
            NotificationChannels.Sms => RenderedNotification.ForSms(
                new SendSingleSmsRequest { Destination = new SmsRequestDestination(1, "5550001111"), Text = "Text" }
            ),
            _ => RenderedNotification.ForPush(
                new PushNotificationRequest { Title = "Hi", Body = "Push" },
                clientIdentifier: "device-1"
            ),
        };
    }
}
