// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Emails;
using Headless.Messaging;
using Headless.Notifications;
using Headless.Notifications.Testing;
using Headless.PushNotifications;
using Headless.Sms;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class NotificationDispatchAndExecutionTests : TestBase
{
    [Fact]
    public async Task should_enqueue_every_channel_send_once_and_deny_the_one_without_an_address()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        var enqueuedMessages = new List<NotificationDispatchMessage>();
        var queue = Substitute.For<ICommittedQueue>();
        queue
            .EnqueueAsync(
                NotificationTopics.Dispatch,
                Arg.Any<NotificationDispatchMessage>(),
                Arg.Any<QueueOptions>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                enqueuedMessages.Add(call.Arg<NotificationDispatchMessage>());

                return Task.FromResult(new PublishReceipt("msg-1", StorageId: Guid.NewGuid()));
            });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(queue);
        services.AddHeadlessEmails(e => e.UseDevelopment());
        services.AddHeadlessSms(s => s.UseDevelopment());
        services.AddHeadlessPushNotifications(p => p.UseDevelopment());
        services.AddHeadlessNotifications(setup =>
        {
            setup.UseInMemory();
            setup.UseMessagingDelivery();
            setup.ConfigureOptions(o => o.CallbackBaseUrl = "https://api.example.com/webhooks/sms/twilio");
            setup.Services.AddSingleton<INotificationRecipientResolver>(
                new DelegateNotificationRecipientResolver(
                    (_, _) =>
                        ValueTask.FromResult<NotificationDestination?>(
                            new NotificationDestination
                            {
                                Email = "customer@example.com",
                                Phone = new SmsRequestDestination(1, "5550001234"),
                                PushToken = null, // ends the push send as missing_destination
                            }
                        )
                )
            );
            setup.Services.AddSingleton<INotificationRenderer>(
                new DelegateNotificationRenderer(
                    (ctx, _) =>
                        ctx.Channel switch
                        {
                            NotificationChannels.Email => ValueTask.FromResult(
                                RenderedNotification.ForEmail(
                                    new SendSingleEmailRequest
                                    {
                                        From = "noreply@example.com",
                                        Destination = new EmailRequestDestination
                                        {
                                            ToAddresses = [new EmailRequestAddress(ctx.Destination!.Email!)],
                                        },
                                        Subject = $"Order {ctx.TemplateCode}",
                                        MessageText = "Shipped",
                                    }
                                )
                            ),
                            NotificationChannels.Sms => ValueTask.FromResult(
                                RenderedNotification.ForSms(
                                    new SendSingleSmsRequest
                                    {
                                        Destination = ctx.Destination!.Phone!,
                                        Text = "Your order shipped",
                                    }
                                )
                            ),
                            NotificationChannels.Push => ValueTask.FromResult(
                                RenderedNotification.ForPush(
                                    new PushNotificationRequest { Title = "Shipped", Body = "Your order shipped" }
                                )
                            ),
                            _ => throw new InvalidOperationException($"Unexpected channel {ctx.Channel}"),
                        }
                )
            );
        });
        services.AddNotificationTestHarness();

        await using var provider = services.BuildServiceProvider();
        var dispatcher = provider.GetRequiredService<INotificationDispatcher>();
        var executor = provider.GetRequiredService<NotificationSendExecutor>();
        var harness = provider.GetRequiredService<NotificationTestHarness>();
        var emailInbox = provider.GetRequiredService<IEmailCaptureStore>();
        var smsInbox = provider.GetRequiredService<ISmsCaptureStore>();

        var request = new NotificationRequest
        {
            EventId = "order-shipped:42",
            NotificationType = "orders.shipped",
            TemplateCode = "order_shipped",
            Channels = [NotificationChannels.Email, NotificationChannels.Sms, NotificationChannels.Push],
            Recipients = [new NotificationRecipient { Kind = "user", Id = "u-42" }],
        };

        var result = await dispatcher.DispatchAsync(request, AbortToken);

        result.Entries.Should().HaveCount(3);
        harness
            .WasDispatched("user", "u-42", NotificationChannels.Email, NotificationDispatchOutcome.Enqueued)
            .Should()
            .BeTrue();
        harness
            .WasDispatched("user", "u-42", NotificationChannels.Sms, NotificationDispatchOutcome.Enqueued)
            .Should()
            .BeTrue();
        harness
            .WasDispatched("user", "u-42", NotificationChannels.Push, NotificationDispatchOutcome.Enqueued)
            .Should()
            .BeTrue();
        enqueuedMessages.Should().HaveCount(3);

        // Second dispatch of the same EventId deduplicates all three channels.
        var duplicateResult = await dispatcher.DispatchAsync(request, AbortToken);
        duplicateResult.Entries.Should().OnlyContain(e => e.Outcome == NotificationDispatchOutcome.Duplicate);
        enqueuedMessages.Should().HaveCount(3);

        // Execute every message, then redeliver the first message -> must NOT send twice!
        foreach (var message in enqueuedMessages)
        {
            await executor.ExecuteAsync(message, AbortToken);
        }

        await executor.ExecuteAsync(enqueuedMessages[0], AbortToken);

        emailInbox.Query(new EmailCaptureQuery()).Should().ContainSingle();
        var capturedSms = smsInbox.Query(new SmsCaptureQuery()).Should().ContainSingle().Subject;
        capturedSms.MessageId.Should().NotBeNullOrWhiteSpace(); // CallbackToken stamped automatically

        var emailRecord = await harness.GetLedgerRecordAsync(
            null,
            "order-shipped:42",
            NotificationChannels.Email,
            "user",
            "u-42",
            AbortToken
        );
        emailRecord!.SendStatus.Should().Be(NotificationSendStatus.Sent);
        emailRecord.AttemptCount.Should().Be(1);

        var pushRecord = await harness.GetLedgerRecordAsync(
            null,
            "order-shipped:42",
            NotificationChannels.Push,
            "user",
            "u-42",
            AbortToken
        );
        pushRecord!.SendStatus.Should().Be(NotificationSendStatus.Denied);
        pushRecord.DenialReason.Should().Be("missing_destination");
    }

    [Fact]
    public async Task should_mark_unknown_and_never_retry_when_cancelled_or_timed_out_during_provider_call()
    {
        var sender = Substitute.For<INotificationChannelSender>();
        sender.Channel.Returns(NotificationChannels.Email);
        sender
            .SendAsync(
                Arg.Any<NotificationRenderContext>(),
                Arg.Any<RenderedNotification>(),
                Arg.Any<CancellationToken>()
            )
            .Returns<ValueTask<NotificationChannelSendResult>>(_ =>
                throw new OperationCanceledException("mid-flight cancel")
            );

        var (provider, message) = await _SetupSingleSendAsync(sender);
        await using (provider)
        {
            var executor = provider.GetRequiredService<NotificationSendExecutor>();
            var inspector = provider.GetRequiredService<INotificationLedgerInspector>();

            using var cancelledCts = new CancellationTokenSource();
            // Token is live when ExecuteAsync enters; sender simulates cancellation/timeout during provider call.
            await executor.ExecuteAsync(message, cancelledCts.Token);

            var record = await inspector.GetByIdAsync(message.SendId, AbortToken);
            record!.SendStatus.Should().Be(NotificationSendStatus.Unknown);
            record.FailureKind.Should().Be("CancelledInFlight");

            // Redelivery after Unknown MUST NOT call the provider again.
            await executor.ExecuteAsync(message, AbortToken);
            await sender
                .Received(1)
                .SendAsync(
                    Arg.Any<NotificationRenderContext>(),
                    Arg.Any<RenderedNotification>(),
                    Arg.Any<CancellationToken>()
                );
        }
    }

    [Fact]
    public async Task should_retry_pre_send_transient_failures_up_to_max_attempts_and_then_fail()
    {
        var sender = Substitute.For<INotificationChannelSender>();
        sender.Channel.Returns(NotificationChannels.Email);
        sender
            .SendAsync(
                Arg.Any<NotificationRenderContext>(),
                Arg.Any<RenderedNotification>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult(NotificationChannelSendResult.Retry("Transient", "Connection refused")));

        var (provider, message) = await _SetupSingleSendAsync(sender, maxAttempts: 2);
        await using (provider)
        {
            var executor = provider.GetRequiredService<NotificationSendExecutor>();
            var inspector = provider.GetRequiredService<INotificationLedgerInspector>();

            // Attempt 1 -> Retrying + throws NotificationRetryableSendException for Messaging retry.
            var attempt1 = async () => await executor.ExecuteAsync(message, AbortToken);
            await attempt1.Should().ThrowAsync<NotificationRetryableSendException>();

            var after1 = await inspector.GetByIdAsync(message.SendId, AbortToken);
            after1!.SendStatus.Should().Be(NotificationSendStatus.Retrying);
            after1.AttemptCount.Should().Be(1);

            // Attempt 2 (MaxAttempts = 2 reached) -> transitions to Failed and does NOT throw for retry.
            await executor.ExecuteAsync(message, AbortToken);

            var after2 = await inspector.GetByIdAsync(message.SendId, AbortToken);
            after2!.SendStatus.Should().Be(NotificationSendStatus.Failed);
            after2.AttemptCount.Should().Be(2);
        }
    }

    [Fact]
    public async Task should_verify_webhook_signatures_and_reject_unknown_providers()
    {
        var verifier = Substitute.For<INotificationWebhookVerifier>();
        verifier.Provider.Returns("twilio");
        verifier.Channel.Returns(NotificationChannels.Sms);
        verifier
            .VerifyAndParseAsync(Arg.Any<NotificationCallbackRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var req = call.Arg<NotificationCallbackRequest>();

                if (
                    !req.Headers.TryGetValue("X-Sig", out var sig)
                    || !string.Equals(sig, "valid", StringComparison.Ordinal)
                )
                {
                    return ValueTask.FromResult(
                        NotificationWebhookVerificationResult.InvalidSignature("Bad signature")
                    );
                }

                return ValueTask.FromResult(
                    NotificationWebhookVerificationResult.Verified(
                        new NotificationCallbackEvent
                        {
                            CallbackToken = req.CallbackToken,
                            ProviderMessageId = "SM123",
                            DeliveryStatus = NotificationDeliveryStatus.Delivered,
                        }
                    )
                );
            });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(verifier);
        services.AddHeadlessNotifications(setup => setup.UseInMemory().UseMessagingDelivery());

        await using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var processor = provider.GetRequiredService<INotificationCallbackProcessor>();

        var inserted = await store.TryInsertAsync(
            new NotificationLedgerInsertRequest
            {
                Id = Guid.CreateVersion7(),
                Key = new NotificationLedgerKey
                {
                    TenantId = string.Empty,
                    EventId = "evt-cb-1",
                    Channel = NotificationChannels.Sms,
                    RecipientKind = "user",
                    RecipientId = "u-1",
                },
                NotificationType = "auth.otp",
                TemplateCode = "otp",
                IsCritical = false,
                SendStatus = NotificationSendStatus.Sent,
                CallbackToken = "tok-123",
            },
            null,
            AbortToken
        );

        var unknown = await processor.ProcessAsync(
            new NotificationCallbackRequest { Provider = "unknown", Channel = NotificationChannels.Sms },
            AbortToken
        );
        unknown.Outcome.Should().Be(NotificationCallbackOutcome.UnknownProvider);

        var badSig = await processor.ProcessAsync(
            new NotificationCallbackRequest
            {
                Provider = "twilio",
                Channel = NotificationChannels.Sms,
                CallbackToken = "tok-123",
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["X-Sig"] = "wrong" },
            },
            AbortToken
        );
        badSig.Outcome.Should().Be(NotificationCallbackOutcome.InvalidSignature);

        var ok = await processor.ProcessAsync(
            new NotificationCallbackRequest
            {
                Provider = "twilio",
                Channel = NotificationChannels.Sms,
                CallbackToken = "tok-123",
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["X-Sig"] = "valid" },
            },
            AbortToken
        );
        ok.Outcome.Should().Be(NotificationCallbackOutcome.Applied);
        ok.Items.Should()
            .ContainSingle(i => i.SendId == inserted.SendId && i.CurrentStatus == NotificationDeliveryStatus.Delivered);
    }

    [Fact]
    public void should_reject_invalid_options_and_missing_or_duplicate_providers_and_deliveries()
    {
        var noProvider = () => new ServiceCollection().AddHeadlessNotifications(s => s.UseMessagingDelivery());
        noProvider.Should().Throw<InvalidOperationException>();

        var twoProviders = () =>
            new ServiceCollection().AddHeadlessNotifications(s =>
            {
                s.UseInMemory();
                s.UseInMemory();
                s.UseMessagingDelivery();
            });
        twoProviders.Should().Throw<InvalidOperationException>();

        var noDelivery = () => new ServiceCollection().AddHeadlessNotifications(s => s.UseInMemory());
        noDelivery.Should().Throw<InvalidOperationException>().WithMessage("*exactly one delivery*0 were chosen*");

        var twoDeliveries = () =>
            new ServiceCollection().AddHeadlessNotifications(s =>
                s.UseInMemory().UseMessagingDelivery().UseJobsDelivery()
            );
        twoDeliveries.Should().Throw<InvalidOperationException>().WithMessage("*exactly one delivery*2 were chosen*");

        var services = new ServiceCollection();
        services.AddHeadlessNotifications(s =>
        {
            s.UseInMemory();
            s.UseMessagingDelivery();
            s.ConfigureOptions(o =>
            {
                o.SendLeaseDuration = TimeSpan.Zero;
                o.MaxAttempts = 0;
                o.CallbackBaseUrl = "ftp://invalid.example.com";
            });
        });

        using var sp = services.BuildServiceProvider();
        var resolve = () => sp.GetRequiredService<IOptions<NotificationsOptions>>().Value;
        resolve.Should().Throw<OptionsValidationException>();
    }

    private async Task<(ServiceProvider Provider, NotificationDispatchMessage Message)> _SetupSingleSendAsync(
        INotificationChannelSender channelSender,
        int maxAttempts = 5
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<ICommittedQueue>());
        services.AddHeadlessNotifications(setup =>
        {
            setup.UseInMemory();
            setup.UseMessagingDelivery();
            setup.ConfigureOptions(o => o.MaxAttempts = maxAttempts);
            setup.Services.AddSingleton<INotificationRenderer>(
                new DelegateNotificationRenderer(
                    (_, _) =>
                        ValueTask.FromResult(
                            RenderedNotification.ForEmail(
                                new SendSingleEmailRequest
                                {
                                    From = "noreply@example.com",
                                    Destination = new EmailRequestDestination
                                    {
                                        ToAddresses = [new EmailRequestAddress("u@example.com")],
                                    },
                                    Subject = "Test",
                                    MessageText = "Body",
                                }
                            )
                        )
                )
            );
            setup.Services.AddSingleton(channelSender);
        });

        var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var sendId = Guid.CreateVersion7();

        await store.TryInsertAsync(
            new NotificationLedgerInsertRequest
            {
                Id = sendId,
                Key = new NotificationLedgerKey
                {
                    TenantId = string.Empty,
                    EventId = $"evt-{sendId:N}",
                    Channel = NotificationChannels.Email,
                    RecipientKind = "user",
                    RecipientId = "u-1",
                },
                NotificationType = "test.notice",
                TemplateCode = "test",
                IsCritical = false,
                SendStatus = NotificationSendStatus.Pending,
                CallbackToken = $"tok-{sendId:N}",
            },
            null,
            AbortToken
        );

        var message = new NotificationDispatchMessage { SendId = sendId };

        return (provider, message);
    }
}
