// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;
using Headless.Emails;
using Headless.Messaging;
using Headless.Notifications;
using Headless.Notifications.Testing;
using Headless.PushNotifications;
using Headless.Sms;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class NotificationSendersAndLifecycleTests : TestBase
{
    [Fact]
    public async Task should_add_the_callback_token_as_an_email_tag_and_keep_the_other_tags()
    {
        List<SendSingleEmailRequest> requests = [];
        var sender = Substitute.For<IEmailSender>();
        sender
            .SendAsync(Arg.Any<SendSingleEmailRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                requests.Add(call.Arg<SendSingleEmailRequest>());

                return ValueTask.FromResult(SendSingleEmailResponse.Succeeded("em-1"));
            });
        var email = new SendSingleEmailRequest
        {
            From = "noreply@example.com",
            Destination = new EmailRequestDestination { ToAddresses = [new("user@example.com")] },
            Subject = "Hi",
            MessageText = "World",
            Tags = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["category"] = "orders",
                [NotificationEmailTags.CallbackToken] = "token-of-another-send",
            },
        };
        var context = _CreateRenderContext(NotificationChannels.Email, callbackToken: "tok-email");
        var channelSender = new EmailNotificationChannelSender(sender);

        await channelSender.SendAsync(context, RenderedNotification.ForEmail(email), AbortToken);
        await channelSender.SendAsync(
            context with
            {
                CallbackToken = null,
            },
            RenderedNotification.ForEmail(email),
            AbortToken
        );

        requests[0]
            .Tags.Should()
            .BeEquivalentTo(
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["category"] = "orders",
                    [NotificationEmailTags.CallbackToken] = "tok-email",
                }
            );
        requests[1].Should().BeSameAs(email);
    }

    [Fact]
    public async Task should_handle_email_sms_and_push_channel_sender_branches()
    {
        var context = _CreateRenderContext(NotificationChannels.Email, callbackToken: "tok-1");
        var emailPayload = RenderedNotification.ForEmail(
            new SendSingleEmailRequest
            {
                From = "noreply@example.com",
                Destination = new EmailRequestDestination { ToAddresses = [new EmailRequestAddress("u@example.com")] },
                Subject = "Hello",
                MessageText = "World",
            }
        );
        var smsPayload = RenderedNotification.ForSms(
            new SendSingleSmsRequest { Destination = new SmsRequestDestination(1, "5550001111"), Text = "Code 1234" }
        );
        var pushPayload = RenderedNotification.ForPush(new PushNotificationRequest { Title = "Hi", Body = "Push" });

        // Email sender: missing payload, missing default/named sender, named sender success
        var emailSenderNoDep = new EmailNotificationChannelSender();
        (await emailSenderNoDep.SendAsync(context, smsPayload, AbortToken)).FailureKind.Should().Be("MissingPayload");
        (await emailSenderNoDep.SendAsync(context, emailPayload, AbortToken))
            .FailureKind.Should()
            .Be("SenderNotConfigured");

        var namedEmailSender = Substitute.For<IEmailSender>();
        namedEmailSender
            .SendAsync(Arg.Any<SendSingleEmailRequest>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(SendSingleEmailResponse.Succeeded("em-1")));
        var emailProvider = Substitute.For<IEmailSenderProvider>();
        emailProvider.GetSenderOrNull("transactional").Returns(namedEmailSender);

        var emailSenderNamed = new EmailNotificationChannelSender(senderProvider: emailProvider);
        var namedEmailResult = await emailSenderNamed.SendAsync(
            context with
            {
                SenderName = "transactional",
            },
            emailPayload,
            AbortToken
        );
        namedEmailResult.Outcome.Should().Be(NotificationChannelSendOutcome.Sent);
        namedEmailResult.ProviderMessageId.Should().Be("em-1");

        // SMS sender: missing payload, missing sender, named sender success with stamped MessageId
        var smsContext = _CreateRenderContext(NotificationChannels.Sms, callbackToken: "tok-sms");
        var smsSenderNoDep = new SmsNotificationChannelSender();
        (await smsSenderNoDep.SendAsync(smsContext, emailPayload, AbortToken))
            .FailureKind.Should()
            .Be("MissingPayload");
        (await smsSenderNoDep.SendAsync(smsContext, smsPayload, AbortToken))
            .FailureKind.Should()
            .Be("SenderNotConfigured");

        SendSingleSmsRequest? capturedSmsReq = null;
        var namedSmsSender = Substitute.For<ISmsSender>();
        namedSmsSender
            .SendAsync(Arg.Any<SendSingleSmsRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedSmsReq = call.Arg<SendSingleSmsRequest>();

                return ValueTask.FromResult(SendSingleSmsResponse.Succeeded("sm-1"));
            });
        var smsProvider = Substitute.For<ISmsSenderProvider>();
        smsProvider.GetSenderOrNull("otp").Returns(namedSmsSender);

        var smsSenderNamed = new SmsNotificationChannelSender(senderProvider: smsProvider);
        var smsResult = await smsSenderNamed.SendAsync(smsContext with { SenderName = "otp" }, smsPayload, AbortToken);
        smsResult.Outcome.Should().Be(NotificationChannelSendOutcome.Sent);
        capturedSmsReq!.MessageId.Should().Be("tok-sms");

        // Push sender: missing payload, missing token, missing sender, success & unregistered
        var pushContext = _CreateRenderContext(NotificationChannels.Push, pushToken: null);
        var pushSenderNoDep = new PushNotificationChannelSender();
        (await pushSenderNoDep.SendAsync(pushContext, emailPayload, AbortToken))
            .FailureKind.Should()
            .Be("MissingPayload");
        (await pushSenderNoDep.SendAsync(pushContext, pushPayload, AbortToken)).FailureKind.Should().Be("InvalidToken");
        (
            await pushSenderNoDep.SendAsync(
                pushContext with
                {
                    Destination = new NotificationDestination { PushToken = "dev-1" },
                },
                pushPayload,
                AbortToken
            )
        )
            .FailureKind.Should()
            .Be("SenderNotConfigured");

        var pushService = Substitute.For<IPushNotificationService>();
        pushService
            .SendToDeviceAsync("dev-override", Arg.Any<PushNotificationRequest>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(PushNotificationResponse.Succeeded("dev-override", "p-1")));
        var pushProvider = Substitute.For<IPushNotificationServiceProvider>();
        pushProvider.GetServiceOrNull("mobile").Returns(pushService);

        var pushSenderNamed = new PushNotificationChannelSender(serviceProvider: pushProvider);
        var pushResult = await pushSenderNamed.SendAsync(
            pushContext with
            {
                SenderName = "mobile",
            },
            RenderedNotification.ForPush(
                new PushNotificationRequest { Title = "Hi", Body = "Push" },
                clientIdentifier: "dev-override"
            ),
            AbortToken
        );
        pushResult.Outcome.Should().Be(NotificationChannelSendOutcome.Sent);
        pushResult.ProviderMessageId.Should().Be("p-1");
    }

    [Fact]
    public async Task should_handle_missing_renderer_render_failure_pre_send_cancel_and_timeout_during_send()
    {
        // 1. Missing renderer -> Failed (RendererNotRegistered)
        await using (var provider = _BuildProvider(renderer: null))
        {
            var (executor, inspector, message) = await _InsertAndCreateMessageAsync(provider);
            await executor.ExecuteAsync(message, AbortToken);

            var record = await inspector.GetByIdAsync(message.SendId, AbortToken);
            record!.SendStatus.Should().Be(NotificationSendStatus.Failed);
            record.FailureKind.Should().Be("RendererNotRegistered");
        }

        // 2. Renderer throws -> retried, because nothing was sent, then Failed once the attempts run out. The ledger
        // names the exception type only: the message may quote an address.
        await using (
            var provider = _BuildProvider(
                maxAttempts: 2,
                renderer: new DelegateNotificationRenderer(
                    (_, _) => throw new InvalidOperationException("no template for u@example.com")
                )
            )
        )
        {
            var (executor, inspector, message) = await _InsertAndCreateMessageAsync(provider);
            var firstAttempt = async () => await executor.ExecuteAsync(message, AbortToken);
            await firstAttempt.Should().ThrowAsync<NotificationRetryableSendException>();
            (await inspector.GetByIdAsync(message.SendId, AbortToken))!
                .SendStatus.Should()
                .Be(NotificationSendStatus.Retrying);

            await executor.ExecuteAsync(message, AbortToken);

            var record = await inspector.GetByIdAsync(message.SendId, AbortToken);
            record!.SendStatus.Should().Be(NotificationSendStatus.Failed);
            record.FailureKind.Should().Be("PreparationFailed");
            record.FailureError.Should().Contain("InvalidOperationException").And.NotContain("u@example.com");
        }

        // 3. Cancellation during render (before provider call) -> Retrying (CancelledBeforeSend) + rethrows
        using var cancelDuringRender = new CancellationTokenSource();
        await using (
            var provider = _BuildProvider(
                renderer: new DelegateNotificationRenderer(
                    (_, ct) =>
                    {
                        cancelDuringRender.Cancel();
                        ct.ThrowIfCancellationRequested();

                        throw new InvalidOperationException("unreachable");
                    }
                )
            )
        )
        {
            var (executor, inspector, message) = await _InsertAndCreateMessageAsync(provider);
            var act = async () => await executor.ExecuteAsync(message, cancelDuringRender.Token);
            await act.Should().ThrowAsync<OperationCanceledException>();

            var record = await inspector.GetByIdAsync(message.SendId, AbortToken);
            record!.SendStatus.Should().Be(NotificationSendStatus.Retrying);
            record.FailureKind.Should().Be("CancelledBeforeSend");
        }

        // 4. Unknown channel -> Failed (ChannelSenderNotRegistered)
        await using (
            var provider = _BuildProvider(
                renderer: new DelegateNotificationRenderer((_, _) => ValueTask.FromResult(_EmailPayload()))
            )
        )
        {
            var (executor, inspector, message) = await _InsertAndCreateMessageAsync(provider, channel: "whatsapp");
            await executor.ExecuteAsync(message, AbortToken);

            var record = await inspector.GetByIdAsync(message.SendId, AbortToken);
            record!.SendStatus.Should().Be(NotificationSendStatus.Failed);
            record.FailureKind.Should().Be("ChannelSenderNotRegistered");
        }

        // 5. TimeoutException during provider call -> Unknown (Timeout)
        var timeoutSender = Substitute.For<INotificationChannelSender>();
        timeoutSender.Channel.Returns(NotificationChannels.Email);
        timeoutSender
            .SendAsync(
                Arg.Any<NotificationRenderContext>(),
                Arg.Any<RenderedNotification>(),
                Arg.Any<CancellationToken>()
            )
            .Returns<ValueTask<NotificationChannelSendResult>>(_ => throw new TimeoutException("gateway timeout"));

        await using (
            var provider = _BuildProvider(
                renderer: new DelegateNotificationRenderer((_, _) => ValueTask.FromResult(_EmailPayload())),
                customSender: timeoutSender
            )
        )
        {
            var (executor, inspector, message) = await _InsertAndCreateMessageAsync(provider);
            await executor.ExecuteAsync(message, AbortToken);

            var record = await inspector.GetByIdAsync(message.SendId, AbortToken);
            record!.SendStatus.Should().Be(NotificationSendStatus.Unknown);
            record.FailureKind.Should().Be("Timeout");
        }
    }

    // A database driver reports a cancelled command as its own exception, not as OperationCanceledException.
    [Fact]
    public async Task should_release_a_send_whose_preparation_fails_because_the_host_stops()
    {
        using var shutdown = new CancellationTokenSource();
        await using var provider = _BuildProvider(
            renderer: new DelegateNotificationRenderer(
                (_, _) =>
                {
                    shutdown.Cancel();

                    throw new InvalidOperationException("The connection was closed.");
                }
            )
        );
        var (executor, inspector, message) = await _InsertAndCreateMessageAsync(provider);

        var act = async () => await executor.ExecuteAsync(message, shutdown.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        var record = await inspector.GetByIdAsync(message.SendId, AbortToken);
        record!.SendStatus.Should().Be(NotificationSendStatus.Retrying);
        record.FailureKind.Should().Be("CancelledBeforeSend");
    }

    [Fact]
    public async Task should_sweep_abandoned_pending_and_retrying_rows_and_notify_harness()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddHeadlessNotifications(setup =>
        {
            setup.UseInMemory();
            setup.UseMessagingDelivery();
            setup.ConfigureOptions(o =>
            {
                o.SendLeaseDuration = TimeSpan.FromMinutes(2);
                o.AbandonmentTimeout = TimeSpan.FromMinutes(10);
            });
        });
        services.AddNotificationTestHarness();

        await using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var sweeper = provider.GetRequiredService<INotificationAbandonmentSweeper>();
        var harness = provider.GetRequiredService<NotificationTestHarness>();

        var leaseExpiredId = Guid.CreateVersion7();
        var stalePendingId = Guid.CreateVersion7();

        await store.TryInsertAsync(_InsertRequest(leaseExpiredId, "evt-sw-1"), null, AbortToken);
        await store.TryInsertAsync(_InsertRequest(stalePendingId, "evt-sw-2"), null, AbortToken);

        var claim = await store.ClaimForSendAsync(leaseExpiredId, TimeSpan.FromMinutes(2), "worker-1", AbortToken);
        claim.Status.Should().Be(NotificationClaimStatus.Claimed);

        clock.Advance(TimeSpan.FromMinutes(20));

        var result = await sweeper.SweepAsync(AbortToken);
        result.ExpiredLeasesMarkedUnknown.Should().Be(1);
        result.AbandonedPendingMarkedFailed.Should().Be(1);

        var expiredRecord = await harness.WaitForSendStatusAsync(
            leaseExpiredId,
            NotificationSendStatus.Unknown,
            TimeSpan.FromSeconds(2),
            AbortToken
        );
        expiredRecord.SendStatus.Should().Be(NotificationSendStatus.Unknown);

        var pendingRecord = await harness.WaitForSendStatusAsync(
            stalePendingId,
            NotificationSendStatus.Failed,
            TimeSpan.FromSeconds(2),
            AbortToken
        );
        pendingRecord.SendStatus.Should().Be(NotificationSendStatus.Failed);

        // Waiting for a status that never arrives throws TimeoutException.
        var waitTimeout = async () =>
            await harness.WaitForSendStatusAsync(
                stalePendingId,
                NotificationSendStatus.Sent,
                TimeSpan.FromMilliseconds(50),
                AbortToken
            );
        await waitTimeout.Should().ThrowAsync<TimeoutException>();

        harness.Clear();
        harness.Dispatched.Should().BeEmpty();
    }

    [Fact]
    public async Task should_handle_callback_processor_edge_cases()
    {
        var emptyVerifier = Substitute.For<INotificationWebhookVerifier>();
        emptyVerifier.Provider.Returns("empty-provider");
        emptyVerifier.Channel.Returns(NotificationChannels.Email);
        emptyVerifier
            .VerifyAndParseAsync(Arg.Any<NotificationCallbackRequest>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(NotificationWebhookVerificationResult.Verified([])));

        var missingIdVerifier = Substitute.For<INotificationWebhookVerifier>();
        missingIdVerifier.Provider.Returns("no-id-provider");
        missingIdVerifier.Channel.Returns(NotificationChannels.Email);
        missingIdVerifier
            .VerifyAndParseAsync(Arg.Any<NotificationCallbackRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                ValueTask.FromResult(
                    NotificationWebhookVerificationResult.Verified(
                        new NotificationCallbackEvent { DeliveryStatus = NotificationDeliveryStatus.Delivered }
                    )
                )
            );

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(emptyVerifier);
        services.AddSingleton(missingIdVerifier);
        services.AddHeadlessNotifications(setup => setup.UseInMemory().UseMessagingDelivery());

        await using var provider = services.BuildServiceProvider();
        var processor = provider.GetRequiredService<INotificationCallbackProcessor>();

        var emptyResult = await processor.ProcessAsync(
            new NotificationCallbackRequest { Provider = "empty-provider", Channel = NotificationChannels.Email },
            AbortToken
        );
        emptyResult.Outcome.Should().Be(NotificationCallbackOutcome.AlreadyAtOrBeyond);
        emptyResult.Items.Should().BeEmpty();

        var missingIdResult = await processor.ProcessAsync(
            new NotificationCallbackRequest { Provider = "no-id-provider", Channel = NotificationChannels.Email },
            AbortToken
        );
        missingIdResult.Outcome.Should().Be(NotificationCallbackOutcome.MalformedPayload);
    }

    [Fact]
    public void should_wire_setup_builder_configuration_and_extension_hooks()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Notifications:MaxAttempts"] = "7",
                    ["Notifications:DefaultLocale"] = "ar-EG",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessNotifications(setup =>
        {
            setup.UseInMemory();
            setup.UseMessagingDelivery();
            setup.ConfigureOptions(config.GetSection("Notifications"));
            setup.ConfigureOptions((o, _) => o.SweepBatchSize = 250);
            setup.ConfigureStorage(s => s.Schema = "custom_notify");
            setup.UseRenderer<StubRenderer>();
            setup.UseRecipientResolver<StubRecipientResolver>();
            setup.UseChannelPolicy<StubPolicy>();
            setup.UsePreferenceProvider<StubPreferenceProvider>();
            setup.UseRecipientLocaleResolver<StubLocaleResolver>();
            setup.AddChannelSender<StubChannelSender>();
            setup.AddWebhookVerifier<StubVerifier>();
            setup.AddObserver<StubObserver>();
        });

        using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        var opts = provider.GetRequiredService<IOptions<NotificationsOptions>>().Value;
        var storageOpts = provider.GetRequiredService<IOptions<NotificationsStorageOptions>>().Value;

        opts.MaxAttempts.Should().Be(7);
        opts.DefaultLocale.Should().Be("ar-EG");
        opts.SweepBatchSize.Should().Be(250);
        storageOpts.Schema.Should().Be("custom_notify");

        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<INotificationRenderer>().Should().BeOfType<StubRenderer>();
        scope.ServiceProvider.GetRequiredService<INotificationChannelPolicy>().Should().BeOfType<StubPolicy>();
        scope
            .ServiceProvider.GetRequiredService<INotificationRecipientResolver>()
            .Should()
            .BeOfType<StubRecipientResolver>();
        scope
            .ServiceProvider.GetRequiredService<INotificationPreferenceProvider>()
            .Should()
            .BeOfType<StubPreferenceProvider>();
        scope.ServiceProvider.GetRequiredService<IRecipientLocaleResolver>().Should().BeOfType<StubLocaleResolver>();
        scope.ServiceProvider.GetServices<INotificationChannelSender>().Should().Contain(s => s is StubChannelSender);
        scope.ServiceProvider.GetServices<INotificationWebhookVerifier>().Should().Contain(v => v is StubVerifier);
        provider.GetServices<INotificationSendObserver>().Should().Contain(o => o is StubObserver);
    }

    [Fact]
    public async Task should_preserve_retrying_on_last_attempt_pre_send_cancel_and_isolate_observer_exceptions()
    {
        // 1. Pre-send cancellation on final attempt (MaxAttempts = 1) still releases as Retrying, never terminal Failed.
        using var cancelDuringRender = new CancellationTokenSource();
        var services1 = new ServiceCollection();
        services1.AddLogging();
        services1.AddSingleton(Substitute.For<ICommittedQueue>());
        services1.AddHeadlessNotifications(setup =>
        {
            setup.UseInMemory();
            setup.UseMessagingDelivery();
            setup.ConfigureOptions(o => o.MaxAttempts = 1);
            setup.Services.AddSingleton<INotificationRenderer>(
                new DelegateNotificationRenderer(
                    (_, ct) =>
                    {
                        cancelDuringRender.Cancel();
                        ct.ThrowIfCancellationRequested();

                        throw new InvalidOperationException("unreachable");
                    }
                )
            );
        });

        await using (
            var provider = services1.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true })
        )
        {
            var (executor, inspector, message) = await _InsertAndCreateMessageAsync(provider);
            var act = async () => await executor.ExecuteAsync(message, cancelDuringRender.Token);
            await act.Should().ThrowAsync<OperationCanceledException>();

            var record = await inspector.GetByIdAsync(message.SendId, AbortToken);
            record!.SendStatus.Should().Be(NotificationSendStatus.Retrying);
            record.FailureKind.Should().Be("CancelledBeforeSend");
        }

        // 2. A throwing INotificationSendObserver must not suppress NotificationRetryableSendException.
        var retryingSender = Substitute.For<INotificationChannelSender>();
        retryingSender.Channel.Returns(NotificationChannels.Email);
        retryingSender
            .SendAsync(
                Arg.Any<NotificationRenderContext>(),
                Arg.Any<RenderedNotification>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult(NotificationChannelSendResult.Retry("Transient", "Temporary outage")));

        var throwingObserver = Substitute.For<INotificationSendObserver>();
        throwingObserver
            .OnAttemptCompletedAsync(Arg.Any<NotificationAttemptContext>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask>(_ => throw new InvalidOperationException("observer boom"));

        var services2 = new ServiceCollection();
        services2.AddLogging();
        services2.AddSingleton(Substitute.For<ICommittedQueue>());
        services2.AddSingleton(throwingObserver);
        services2.AddHeadlessNotifications(setup =>
        {
            setup.UseInMemory();
            setup.UseMessagingDelivery();
            setup.Services.AddSingleton<INotificationRenderer>(
                new DelegateNotificationRenderer((_, _) => ValueTask.FromResult(_EmailPayload()))
            );
            setup.Services.AddSingleton(retryingSender);
        });

        await using (
            var provider = services2.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true })
        )
        {
            var (executor, inspector, message) = await _InsertAndCreateMessageAsync(provider);
            var act = async () => await executor.ExecuteAsync(message, AbortToken);
            await act.Should().ThrowAsync<NotificationRetryableSendException>();

            var record = await inspector.GetByIdAsync(message.SendId, AbortToken);
            record!.SendStatus.Should().Be(NotificationSendStatus.Retrying);
        }
    }

    [Fact]
    public async Task should_reject_malformed_callback_batch_without_partial_mutations_and_normalize_channel_casing()
    {
        var batchVerifier = Substitute.For<INotificationWebhookVerifier>();
        batchVerifier.Provider.Returns("batch-provider");
        batchVerifier.Channel.Returns(NotificationChannels.Sms);
        batchVerifier
            .VerifyAndParseAsync(Arg.Any<NotificationCallbackRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var req = call.Arg<NotificationCallbackRequest>();

                if (req.Headers.ContainsKey("X-Malformed-Second"))
                {
                    return ValueTask.FromResult(
                        NotificationWebhookVerificationResult.Verified(
                            new NotificationCallbackEvent
                            {
                                CallbackToken = "tok-batch-1",
                                DeliveryStatus = NotificationDeliveryStatus.Delivered,
                            },
                            new NotificationCallbackEvent { DeliveryStatus = NotificationDeliveryStatus.Delivered }
                        )
                    );
                }

                return ValueTask.FromResult(
                    NotificationWebhookVerificationResult.Verified(
                        new NotificationCallbackEvent
                        {
                            CallbackToken = "tok-batch-1",
                            DeliveryStatus = NotificationDeliveryStatus.Delivered,
                        }
                    )
                );
            });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(batchVerifier);
        services.AddHeadlessNotifications(setup => setup.UseInMemory().UseMessagingDelivery());

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var inspector = provider.GetRequiredService<INotificationLedgerInspector>();
        var processor = provider.GetRequiredService<INotificationCallbackProcessor>();

        var sendId = Guid.CreateVersion7();
        await store.TryInsertAsync(
            new NotificationLedgerInsertRequest
            {
                Id = sendId,
                Key = new NotificationLedgerKey
                {
                    TenantId = string.Empty,
                    EventId = "evt-batch",
                    Channel = NotificationChannels.Sms,
                    RecipientKind = "user",
                    RecipientId = "u-1",
                },
                NotificationType = "auth.otp",
                TemplateCode = "otp",
                IsCritical = false,
                SendStatus = NotificationSendStatus.Sent,
                CallbackToken = "tok-batch-1",
            },
            null,
            AbortToken
        );

        // Batch with a valid first event and a malformed second event must NOT mutate the first row.
        var badBatch = await processor.ProcessAsync(
            new NotificationCallbackRequest
            {
                Provider = "batch-provider",
                Channel = NotificationChannels.Sms,
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["X-Malformed-Second"] = "1",
                },
            },
            AbortToken
        );
        badBatch.Outcome.Should().Be(NotificationCallbackOutcome.MalformedPayload);
        (await inspector.GetByIdAsync(sendId, AbortToken))!.DeliveryStatus.Should().Be(NotificationDeliveryStatus.None);

        // Upper-case route channel ("SMS") resolves verifier.Channel ("sms") and updates the ledger row cleanly.
        var canonical = await processor.ProcessAsync(
            new NotificationCallbackRequest { Provider = "batch-provider", Channel = "SMS" },
            AbortToken
        );
        canonical.Outcome.Should().Be(NotificationCallbackOutcome.Applied);
        (await inspector.GetByIdAsync(sendId, AbortToken))!
            .DeliveryStatus.Should()
            .Be(NotificationDeliveryStatus.Delivered);
    }

    [Fact]
    public async Task should_fail_fast_without_inserting_orphan_rows_when_autonomous_queue_is_missing()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessNotifications(setup => setup.UseInMemory().UseMessagingDelivery());

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var dispatcher = provider.GetRequiredService<INotificationDispatcher>();
        var inspector = provider.GetRequiredService<INotificationLedgerInspector>();

        var act = async () =>
            await dispatcher.DispatchAsync(
                new NotificationRequest
                {
                    EventId = "evt-no-queue",
                    NotificationType = "orders.shipped",
                    TemplateCode = "order_shipped",
                    Channels = [NotificationChannels.Email],
                    Recipients = [new NotificationRecipient { Kind = "user", Id = "u-1" }],
                },
                AbortToken
            );

        await act.Should().ThrowAsync<InvalidOperationException>();
        (await inspector.GetByKeyAsync(null, "evt-no-queue", NotificationChannels.Email, "user", "u-1", AbortToken))
            .Should()
            .BeNull();
    }

    [Theory]
    [InlineData(PushFailureKind.None, NotificationChannelSendOutcome.Sent)]
    [InlineData(PushFailureKind.Transient, NotificationChannelSendOutcome.Retrying)]
    [InlineData(PushFailureKind.RateLimited, NotificationChannelSendOutcome.Retrying)]
    [InlineData(PushFailureKind.InvalidToken, NotificationChannelSendOutcome.Failed)]
    [InlineData(PushFailureKind.AuthFailure, NotificationChannelSendOutcome.Failed)]
    [InlineData(PushFailureKind.Configuration, NotificationChannelSendOutcome.Failed)]
    [InlineData(PushFailureKind.InvalidPayload, NotificationChannelSendOutcome.Failed)]
    [InlineData(PushFailureKind.Unknown, NotificationChannelSendOutcome.Unknown)]
    public void should_classify_push_failure_kind_enum_directly(
        PushFailureKind kind,
        NotificationChannelSendOutcome expected
    )
    {
        NotificationFailureClassifier.ClassifyPush(kind).Should().Be(expected);
    }

    private static NotificationRenderContext _CreateRenderContext(
        string channel,
        string? callbackToken = null,
        string? pushToken = "dev-token"
    ) =>
        new()
        {
            SendId = Guid.CreateVersion7(),
            EventId = "evt-1",
            NotificationType = "orders.shipped",
            TemplateCode = "order_shipped",
            Channel = channel,
            CallbackToken = callbackToken,
            Destination = new NotificationDestination { PushToken = pushToken },
            Recipient = new NotificationRecipient { Kind = "user", Id = "u-1" },
        };

    private static RenderedNotification _EmailPayload() =>
        RenderedNotification.ForEmail(
            new SendSingleEmailRequest
            {
                From = "noreply@example.com",
                Destination = new EmailRequestDestination { ToAddresses = [new EmailRequestAddress("u@example.com")] },
                Subject = "Subject",
                MessageText = "Body",
            }
        );

    private static ServiceProvider _BuildProvider(
        INotificationRenderer? renderer,
        INotificationChannelSender? customSender = null,
        int maxAttempts = 5,
        TimeSpan? abandonmentTimeout = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<ICommittedQueue>());
        services.AddHeadlessNotifications(setup =>
        {
            setup.UseInMemory();
            setup.UseMessagingDelivery();
            setup.ConfigureOptions(o =>
            {
                o.MaxAttempts = maxAttempts;
                o.AbandonmentTimeout = abandonmentTimeout ?? o.AbandonmentTimeout;
            });

            if (renderer is not null)
            {
                setup.Services.AddSingleton(renderer);
            }

            if (customSender is not null)
            {
                setup.Services.AddSingleton(customSender);
            }
        });

        return services.BuildServiceProvider();
    }

    private async Task<(
        NotificationSendExecutor Executor,
        INotificationLedgerInspector Inspector,
        NotificationDispatchMessage Message
    )> _InsertAndCreateMessageAsync(ServiceProvider provider, string channel = NotificationChannels.Email)
    {
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var sendId = Guid.CreateVersion7();

        await store.TryInsertAsync(_InsertRequest(sendId, $"evt-{sendId:N}", channel), null, AbortToken);

        var message = new NotificationDispatchMessage { SendId = sendId };

        return (
            provider.GetRequiredService<NotificationSendExecutor>(),
            provider.GetRequiredService<INotificationLedgerInspector>(),
            message
        );
    }

    [Fact]
    public async Task should_isolate_observer_operation_canceled_exceptions_across_all_post_commit_paths()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero));
        var secondObserverCalls = new List<string>();

        var cancellingObserver = Substitute.For<INotificationSendObserver>();
        cancellingObserver
            .OnDispatchedAsync(
                Arg.Any<NotificationRequest>(),
                Arg.Any<NotificationDispatchResult>(),
                Arg.Any<CancellationToken>()
            )
            .Returns<ValueTask>(_ => throw new TaskCanceledException("observer http timeout"));
        cancellingObserver
            .OnAttemptCompletedAsync(Arg.Any<NotificationAttemptContext>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask>(_ => throw new TaskCanceledException("observer http timeout"));
        cancellingObserver
            .OnDeliveryStatusUpdatedAsync(Arg.Any<NotificationCallbackItemResult>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask>(_ => throw new TaskCanceledException("observer http timeout"));
        cancellingObserver
            .OnSweepCompletedAsync(Arg.Any<NotificationSweepResult>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask>(_ => throw new TaskCanceledException("observer http timeout"));

        var recordingObserver = Substitute.For<INotificationSendObserver>();
        recordingObserver
            .OnDispatchedAsync(
                Arg.Any<NotificationRequest>(),
                Arg.Any<NotificationDispatchResult>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ =>
            {
                secondObserverCalls.Add("dispatched");
                return ValueTask.CompletedTask;
            });
        recordingObserver
            .OnAttemptCompletedAsync(Arg.Any<NotificationAttemptContext>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                secondObserverCalls.Add("attempt");
                return ValueTask.CompletedTask;
            });
        recordingObserver
            .OnDeliveryStatusUpdatedAsync(Arg.Any<NotificationCallbackItemResult>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                secondObserverCalls.Add("callback");
                return ValueTask.CompletedTask;
            });
        recordingObserver
            .OnSweepCompletedAsync(Arg.Any<NotificationSweepResult>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                secondObserverCalls.Add("sweep");
                return ValueTask.CompletedTask;
            });

        var retryingSender = Substitute.For<INotificationChannelSender>();
        retryingSender.Channel.Returns(NotificationChannels.Email);
        retryingSender
            .SendAsync(
                Arg.Any<NotificationRenderContext>(),
                Arg.Any<RenderedNotification>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult(NotificationChannelSendResult.Retry("Transient", "Temporary outage")));

        var queue = Substitute.For<ICommittedQueue>();
        queue
            .EnqueueAsync(
                NotificationTopics.Dispatch,
                Arg.Any<NotificationDispatchMessage>(),
                Arg.Any<QueueOptions>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(new PublishReceipt("m-1", Guid.NewGuid())));

        var batchVerifier = Substitute.For<INotificationWebhookVerifier>();
        batchVerifier.Provider.Returns("resend");
        batchVerifier.Channel.Returns(NotificationChannels.Email);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(queue);
        services.AddSingleton(cancellingObserver);
        services.AddSingleton(recordingObserver);
        services.AddSingleton(batchVerifier);
        services.AddHeadlessNotifications(setup =>
        {
            setup.UseInMemory();
            setup.UseMessagingDelivery();
            setup.Services.AddSingleton<INotificationRenderer>(
                new DelegateNotificationRenderer((_, _) => ValueTask.FromResult(_EmailPayload()))
            );
            setup.Services.AddSingleton(retryingSender);
        });

        await using var provider = services.BuildServiceProvider();
        var dispatcher = provider.GetRequiredService<INotificationDispatcher>();
        var executor = provider.GetRequiredService<NotificationSendExecutor>();
        var callbackProcessor = provider.GetRequiredService<INotificationCallbackProcessor>();
        var sweeper = provider.GetRequiredService<INotificationAbandonmentSweeper>();

        // 1. DispatchAsync
        var dispatched = await dispatcher.DispatchAsync(
            new NotificationRequest
            {
                EventId = "evt-obs-cancel-1",
                NotificationType = "orders.shipped",
                TemplateCode = "order_shipped",
                Channels = [NotificationChannels.Email],
                Recipients =
                [
                    new NotificationRecipient { Kind = "user", Id = "u-1" },
                    new NotificationRecipient { Kind = "user", Id = "u-2" },
                ],
            },
            AbortToken
        );
        dispatched.Entries.Should().HaveCount(2);
        secondObserverCalls.Should().Contain("dispatched");

        // 2. NotificationSendExecutor (must still throw NotificationRetryableSendException, not TaskCanceledException)
        var sendId1 = dispatched.Entries[0].SendId!.Value;
        var executeAct = async () =>
            await executor.ExecuteAsync(new NotificationDispatchMessage { SendId = sendId1 }, AbortToken);
        await executeAct.Should().ThrowAsync<NotificationRetryableSendException>();
        secondObserverCalls.Should().Contain("attempt");

        // 3. NotificationCallbackProcessor (both events in a multi-event batch must apply)
        batchVerifier
            .VerifyAndParseAsync(Arg.Any<NotificationCallbackRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                ValueTask.FromResult(
                    NotificationWebhookVerificationResult.Verified([
                        new NotificationCallbackEvent
                        {
                            CallbackToken = dispatched.Entries[0].CallbackToken,
                            DeliveryStatus = NotificationDeliveryStatus.Delivered,
                        },
                        new NotificationCallbackEvent
                        {
                            CallbackToken = dispatched.Entries[1].CallbackToken,
                            DeliveryStatus = NotificationDeliveryStatus.Delivered,
                        },
                    ])
                )
            );
        var callbackResult = await callbackProcessor.ProcessAsync(
            new NotificationCallbackRequest { Provider = "resend", Channel = NotificationChannels.Email },
            AbortToken
        );
        callbackResult.Outcome.Should().Be(NotificationCallbackOutcome.Applied);
        callbackResult.Items.Should().HaveCount(2);
        secondObserverCalls.Count(static x => string.Equals(x, "callback", StringComparison.Ordinal)).Should().Be(2);

        // 4. NotificationAbandonmentSweeper
        clock.Advance(TimeSpan.FromHours(2));
        var sweepResult = await sweeper.SweepAsync(AbortToken);
        sweepResult.AbandonedPendingMarkedFailed.Should().Be(2);
        secondObserverCalls.Should().Contain("sweep");
    }

    [Fact]
    public async Task should_notify_observers_and_wake_harness_on_expired_before_send()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero));
        var observer = Substitute.For<INotificationSendObserver>();
        NotificationChannelSendResult? observedResult = null;
        observer
            .OnAttemptCompletedAsync(Arg.Any<NotificationAttemptContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                observedResult = call.Arg<NotificationAttemptContext>().Result;
                return ValueTask.CompletedTask;
            });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(Substitute.For<ICommittedQueue>());
        services.AddSingleton(observer);
        services.AddHeadlessNotifications(setup => setup.UseInMemory().UseMessagingDelivery());
        services.AddNotificationTestHarness();

        await using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var executor = provider.GetRequiredService<NotificationSendExecutor>();
        var harness = provider.GetRequiredService<NotificationTestHarness>();

        var sendId = Guid.CreateVersion7();
        await store.TryInsertAsync(
            _InsertRequest(sendId, "evt-expired-before-send") with
            {
                ExpiresAt = clock.GetUtcNow().AddMinutes(-1),
            },
            null,
            AbortToken
        );

        await executor.ExecuteAsync(new NotificationDispatchMessage { SendId = sendId }, AbortToken);

        observedResult.Should().NotBeNull();
        observedResult!.Outcome.Should().Be(NotificationChannelSendOutcome.Failed);
        observedResult.FailureKind.Should().Be("Expired");

        var record = await harness.WaitForSendStatusAsync(
            sendId,
            NotificationSendStatus.Failed,
            TimeSpan.FromSeconds(5),
            AbortToken
        );
        record.SendStatus.Should().Be(NotificationSendStatus.Failed);
        record.FailureKind.Should().Be("Expired");
    }

    [Fact]
    public void should_reject_abandonment_timeout_shorter_than_lease_or_retry_backoff()
    {
        var validator = new NotificationsOptionsValidator();

        validator
            .Validate(
                new NotificationsOptions
                {
                    SendLeaseDuration = TimeSpan.FromMinutes(2),
                    AbandonmentTimeout = TimeSpan.FromMinutes(1),
                    MaxAttempts = 5,
                }
            )
            .IsValid.Should()
            .BeFalse();

        validator
            .Validate(
                new NotificationsOptions
                {
                    SendLeaseDuration = TimeSpan.FromMinutes(2),
                    AbandonmentTimeout = TimeSpan.FromMinutes(2),
                    MaxAttempts = 1,
                }
            )
            .IsValid.Should()
            .BeFalse();

        validator
            .Validate(
                new NotificationsOptions
                {
                    SendLeaseDuration = TimeSpan.FromMinutes(2),
                    AbandonmentTimeout = TimeSpan.FromMinutes(10),
                    MaxAttempts = 8,
                }
            )
            .IsValid.Should()
            .BeFalse();

        validator
            .Validate(
                new NotificationsOptions
                {
                    SendLeaseDuration = TimeSpan.FromMinutes(2),
                    AbandonmentTimeout = TimeSpan.FromMinutes(15),
                    MaxAttempts = 8,
                }
            )
            .IsValid.Should()
            .BeFalse();

        validator
            .Validate(
                new NotificationsOptions
                {
                    SendLeaseDuration = TimeSpan.FromMinutes(2),
                    AbandonmentTimeout = TimeSpan.FromMinutes(16),
                    MaxAttempts = 8,
                }
            )
            .IsValid.Should()
            .BeTrue();

        validator
            .Validate(
                new NotificationsOptions
                {
                    SendLeaseDuration = TimeSpan.FromMinutes(2),
                    AbandonmentTimeout = TimeSpan.FromMinutes(5),
                    MaxAttempts = 5,
                }
            )
            .IsValid.Should()
            .BeTrue();
    }

    // A provider's wait skips the immediate retry, so every attempt after the first can wait its full delay plus the 20% jitter.
    [Theory]
    [InlineData(2, 36)]
    [InlineData(5, 288)]
    public void should_reject_an_abandonment_timeout_no_longer_than_the_last_delay_the_attempts_allow(
        int maxAttempts,
        int seconds
    )
    {
        var options = new NotificationsOptions
        {
            SendLeaseDuration = TimeSpan.FromSeconds(20),
            AbandonmentTimeout = TimeSpan.FromSeconds(seconds),
            MaxAttempts = maxAttempts,
        };
        var validator = new NotificationsOptionsValidator();

        var error = validator
            .Validate(options)
            .Errors.Should()
            .ContainSingle(static failure => failure.PropertyName == nameof(NotificationsOptions.AbandonmentTimeout))
            .Subject;
        error.ErrorMessage.Should().Contain(nameof(NotificationsOptions.AbandonmentTimeout));
        error.ErrorMessage.Should().Contain(nameof(NotificationsOptions.MaxAttempts));

        options.AbandonmentTimeout += TimeSpan.FromSeconds(1);
        validator
            .Validate(options)
            .Errors.Should()
            .NotContain(static failure => failure.PropertyName == nameof(NotificationsOptions.AbandonmentTimeout));
    }

    [Theory]
    [InlineData(90, 90)]
    [InlineData(900, 300)]
    public async Task should_signal_the_wait_a_sender_reports_up_to_half_of_the_abandonment_timeout(
        int reportedSeconds,
        int signalledSeconds
    )
    {
        var sender = Substitute.For<INotificationChannelSender>();
        sender.Channel.Returns(NotificationChannels.Email);
        sender
            .SendAsync(
                Arg.Any<NotificationRenderContext>(),
                Arg.Any<RenderedNotification>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                ValueTask.FromResult(
                    NotificationChannelSendResult.Retry("RateLimited", "slow down") with
                    {
                        RetryAfter = TimeSpan.FromSeconds(reportedSeconds),
                    }
                )
            );
        await using var provider = _BuildProvider(
            new DelegateNotificationRenderer(
                static (_, _) => ValueTask.FromResult(RenderedNotification.ForCustom("body"))
            ),
            sender,
            abandonmentTimeout: TimeSpan.FromMinutes(10)
        );
        var (executor, _, message) = await _InsertAndCreateMessageAsync(provider);

        var act = async () => await executor.ExecuteAsync(message, AbortToken);

        (await act.Should().ThrowAsync<NotificationRetryableSendException>())
            .Which.RetryAfter.Should()
            .Be(TimeSpan.FromSeconds(signalledSeconds));
    }

    [Fact]
    public async Task should_record_invalid_rendered_email_sms_and_push_payloads_as_failed_invalid_payload()
    {
        var emailSender = Substitute.For<IEmailSender>();
        emailSender
            .SendAsync(Arg.Any<SendSingleEmailRequest>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<SendSingleEmailResponse>>(call =>
            {
                call.Arg<SendSingleEmailRequest>().Validate();
                return ValueTask.FromResult(SendSingleEmailResponse.Succeeded("e-1"));
            });

        var smsSender = Substitute.For<ISmsSender>();
        smsSender
            .SendAsync(Arg.Any<SendSingleSmsRequest>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<SendSingleSmsResponse>>(call =>
            {
                var req = call.Arg<SendSingleSmsRequest>();
                if (req.Destination is null || string.IsNullOrEmpty(req.Text))
                {
                    throw new InvalidOperationException("invalid sms");
                }

                return ValueTask.FromResult(SendSingleSmsResponse.Succeeded("s-1"));
            });

        var pushService = Substitute.For<IPushNotificationService>();
        pushService
            .SendToDeviceAsync(Arg.Any<string>(), Arg.Any<PushNotificationRequest>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<PushNotificationResponse>>(_ => throw new InvalidOperationException("invalid push"));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<ICommittedQueue>());
        services.AddSingleton(emailSender);
        services.AddSingleton(smsSender);
        services.AddSingleton(pushService);
        services.AddHeadlessNotifications(setup =>
        {
            setup.UseInMemory();
            setup.UseMessagingDelivery();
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
                                            ToAddresses = [new EmailRequestAddress("u@example.com")],
                                        },
                                        Subject = "Empty body",
                                    }
                                )
                            ),
                            NotificationChannels.Sms => ValueTask.FromResult(
                                RenderedNotification.ForSms(
                                    new SendSingleSmsRequest
                                    {
                                        Destination = new SmsRequestDestination(1, "5551234"),
                                        Text = string.Empty,
                                    }
                                )
                            ),
                            NotificationChannels.Push => ValueTask.FromResult(
                                new RenderedNotification
                                {
                                    Push = new PushNotificationRequest { Title = "Missing body" },
                                    PushClientIdentifier = "device-token-1",
                                }
                            ),
                            _ => throw new InvalidOperationException(),
                        }
                )
            );
        });

        await using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<INotificationLedgerStore>();
        var inspector = provider.GetRequiredService<INotificationLedgerInspector>();
        var executor = provider.GetRequiredService<NotificationSendExecutor>();

        string[] channels = [NotificationChannels.Email, NotificationChannels.Sms, NotificationChannels.Push];

        foreach (var channel in channels)
        {
            var sendId = Guid.CreateVersion7();
            await store.TryInsertAsync(_InsertRequest(sendId, $"evt-invalid-{channel}", channel), null, AbortToken);
            await executor.ExecuteAsync(new NotificationDispatchMessage { SendId = sendId }, AbortToken);

            var record = await inspector.GetByIdAsync(sendId, AbortToken);
            record!.SendStatus.Should().Be(NotificationSendStatus.Failed);
            record.FailureKind.Should().Be("InvalidPayload");
        }

        _ = emailSender.DidNotReceive().SendAsync(Arg.Any<SendSingleEmailRequest>(), Arg.Any<CancellationToken>());
        _ = smsSender.DidNotReceive().SendAsync(Arg.Any<SendSingleSmsRequest>(), Arg.Any<CancellationToken>());
        _ = pushService
            .DidNotReceive()
            .SendToDeviceAsync(Arg.Any<string>(), Arg.Any<PushNotificationRequest>(), Arg.Any<CancellationToken>());
    }

    private static NotificationLedgerInsertRequest _InsertRequest(
        Guid sendId,
        string eventId,
        string channel = NotificationChannels.Email
    ) =>
        new()
        {
            Id = sendId,
            Key = new NotificationLedgerKey
            {
                TenantId = string.Empty,
                EventId = eventId,
                Channel = channel,
                RecipientKind = "user",
                RecipientId = "u-1",
            },
            NotificationType = "orders.shipped",
            TemplateCode = "order_shipped",
            IsCritical = false,
            SendStatus = NotificationSendStatus.Pending,
            CallbackToken = $"tok-{sendId:N}",
        };

    private sealed class StubRenderer : INotificationRenderer
    {
        public ValueTask<RenderedNotification> RenderAsync(
            NotificationRenderContext context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(_EmailPayload());
    }

    private sealed class StubRecipientResolver : INotificationRecipientResolver
    {
        public ValueTask<NotificationDestination?> ResolveAsync(
            NotificationRecipientContext context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult<NotificationDestination?>(null);
    }

    private sealed class StubPolicy : INotificationChannelPolicy
    {
        public ValueTask<IReadOnlyList<NotificationChannelDecision>> EvaluateAsync(
            NotificationChannelPolicyContext context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult<IReadOnlyList<NotificationChannelDecision>>([]);
    }

    private sealed class StubPreferenceProvider : INotificationPreferenceProvider
    {
        public ValueTask<NotificationPreferences> GetPreferencesAsync(
            NotificationChannelPolicyContext context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(new NotificationPreferences());
    }

    private sealed class StubLocaleResolver : IRecipientLocaleResolver
    {
        public ValueTask<CultureInfo?> ResolveAsync(
            RecipientLocaleContext context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult<CultureInfo?>(null);
    }

    private sealed class StubChannelSender : INotificationChannelSender
    {
        public string Channel => "custom";

        public ValueTask<NotificationChannelSendResult> SendAsync(
            NotificationRenderContext context,
            RenderedNotification rendered,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(NotificationChannelSendResult.Sent("c-1"));
    }

    private sealed class StubVerifier : INotificationWebhookVerifier
    {
        public string Provider => "stub";

        public string Channel => "custom";

        public ValueTask<NotificationWebhookVerificationResult> VerifyAndParseAsync(
            NotificationCallbackRequest request,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(NotificationWebhookVerificationResult.Verified([]));
    }

    private sealed class StubObserver : INotificationSendObserver;
}
