// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Context;
using Headless.Emails;
using Headless.Messaging;
using Headless.Notifications;
using Headless.Notifications.Testing;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class NotificationRecipientLocaleTests : TestBase
{
    [Fact]
    public void should_convert_preferred_locale_to_culture_info_with_neutral_fallback()
    {
        var egyptArabic = new PreferredLocale("EGY", "ar").ToCultureInfo();
        egyptArabic.Should().NotBeNull();
        egyptArabic!.Name.Should().Be("ar-EG");

        var usEnglish = new PreferredLocale("USA", "en").ToCultureInfo();
        usEnglish.Should().NotBeNull();
        usEnglish!.Name.Should().Be("en-US");

        // Unknown region falls back to neutral language culture.
        var fallback = new PreferredLocale("ZZZ", "ar").ToCultureInfo();
        fallback.Should().NotBeNull();
        fallback!.TwoLetterISOLanguageName.Should().Be("ar");
    }

    [Fact]
    public async Task should_render_in_recipient_resolved_locale_beating_publisher_ambient_culture_and_persist_on_ledger()
    {
        var enqueued = new List<NotificationDispatchMessage>();
        var queue = Substitute.For<IQueue>();
        queue
            .EnqueueAsync(
                Arg.Any<NotificationDispatchMessage>(),
                Arg.Any<QueueOptions?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                enqueued.Add(call.Arg<NotificationDispatchMessage>());

                return Task.FromResult(new PublishReceipt("m-1", StorageId: Guid.NewGuid()));
            });

        var localeResolver = Substitute.For<IRecipientLocaleResolver>();
        localeResolver
            .ResolveAsync(Arg.Is<RecipientLocaleContext>(c => c.RecipientId == "user-ar"), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<CultureInfo?>(new PreferredLocale("EGY", "ar").ToCultureInfo()));

        string? observedUiCulture = null;
        string? observedFormatCulture = null;
        string? observedCurrentLocale = null;
        string? observedContextLocale = null;
        var currentLocale = new CurrentCultureCurrentLocale();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(queue);
        services.AddSingleton(localeResolver);
        services.AddHeadlessEmails(e => e.UseDevelopment());
        services.AddHeadlessNotifications(setup =>
        {
            setup.UseInMemory();
            setup.Services.AddSingleton<INotificationRenderer>(
                new DelegateNotificationRenderer(
                    (ctx, _) =>
                    {
                        observedUiCulture = CultureInfo.CurrentUICulture.Name;
                        observedFormatCulture = CultureInfo.CurrentCulture.Name;
                        observedCurrentLocale = currentLocale.Locale;
                        observedContextLocale = ctx.Locale;

                        return ValueTask.FromResult(
                            RenderedNotification.ForEmail(
                                new SendSingleEmailRequest
                                {
                                    From = "noreply@example.com",
                                    Destination = new EmailRequestDestination
                                    {
                                        ToAddresses = [new EmailRequestAddress(ctx.Recipient.Email!)],
                                    },
                                    Subject = "Subject",
                                    MessageText = "Body",
                                }
                            )
                        );
                    }
                )
            );
        });

        await using var provider = services.BuildServiceProvider();
        var dispatcher = provider.GetRequiredService<INotificationDispatcher>();
        var executor = provider.GetRequiredService<NotificationSendExecutor>();
        var inspector = provider.GetRequiredService<INotificationLedgerInspector>();

        // Publisher runs under en-US; recipient resolves to ar-EG -> ar-EG MUST win!
        using (CultureHelper.Use("en-US"))
        {
            var dispatchResult = await dispatcher.DispatchAsync(
                new NotificationRequest
                {
                    EventId = "evt-locale-1",
                    NotificationType = "orders.shipped",
                    TemplateCode = "order_shipped",
                    Recipients =
                    [
                        new NotificationRecipient
                        {
                            Kind = "user",
                            Id = "user-ar",
                            Email = "user-ar@example.com",
                        },
                    ],
                },
                AbortToken
            );

            dispatchResult.Entries.Should().ContainSingle(e => e.Locale == "ar-EG");

            // Consumer also runs under publisher ambient culture en-US (simulating feat/culture-flow).
            await executor.ExecuteAsync(enqueued.Single(), AbortToken);

            // Culture scope must restore cleanly after render.
            CultureInfo.CurrentUICulture.Name.Should().Be("en-US");
        }

        observedUiCulture.Should().Be("ar-EG");
        observedFormatCulture.Should().Be("ar-EG");
        observedCurrentLocale.Should().Be("ar-EG");
        observedContextLocale.Should().Be("ar-EG");

        var record = await inspector.GetByIdAsync(enqueued.Single().SendId, AbortToken);
        record!.Locale.Should().Be("ar-EG");

        var filtered = await inspector.ListAsync(
            new NotificationLedgerQuery { Locale = "ar-EG" },
            cancellationToken: AbortToken
        );
        filtered.Items.Should().ContainSingle(r => r.Id == record.Id);
    }

    [Fact]
    public async Task should_apply_locale_precedence_request_over_recipient_over_resolver_over_ambient_over_default()
    {
        var enqueued = new List<NotificationDispatchMessage>();
        var queue = Substitute.For<IQueue>();
        queue
            .EnqueueAsync(
                Arg.Any<NotificationDispatchMessage>(),
                Arg.Any<QueueOptions?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                enqueued.Add(call.Arg<NotificationDispatchMessage>());

                return Task.FromResult(new PublishReceipt("m-1", StorageId: Guid.NewGuid()));
            });

        var localeResolver = Substitute.For<IRecipientLocaleResolver>();
        localeResolver
            .ResolveAsync(Arg.Any<RecipientLocaleContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
                string.Equals(call.Arg<RecipientLocaleContext>().RecipientId, "u-none", StringComparison.Ordinal)
                    ? ValueTask.FromResult<CultureInfo?>(null)
                    : ValueTask.FromResult<CultureInfo?>(CultureInfo.GetCultureInfo("ar-EG"))
            );

        var renderedCultures = new Dictionary<string, string>(StringComparer.Ordinal);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(queue);
        services.AddSingleton(localeResolver);
        services.AddHeadlessEmails(e => e.UseDevelopment());
        services.AddHeadlessNotifications(setup =>
        {
            setup.UseInMemory();
            setup.Configure(o => o.DefaultLocale = "es-ES");
            setup.Services.AddSingleton<INotificationRenderer>(
                new DelegateNotificationRenderer(
                    (ctx, _) =>
                    {
                        renderedCultures[ctx.EventId] = CultureInfo.CurrentUICulture.Name;

                        return ValueTask.FromResult(
                            RenderedNotification.ForEmail(
                                new SendSingleEmailRequest
                                {
                                    From = "noreply@example.com",
                                    Destination = new EmailRequestDestination
                                    {
                                        ToAddresses = [new EmailRequestAddress(ctx.Recipient.Email!)],
                                    },
                                    Subject = "Subject",
                                    MessageText = "Body",
                                }
                            )
                        );
                    }
                )
            );
        });

        await using var provider = services.BuildServiceProvider();
        var dispatcher = provider.GetRequiredService<INotificationDispatcher>();
        var executor = provider.GetRequiredService<NotificationSendExecutor>();

        // 1. Request.Locale ("fr-FR") beats Recipient.Locale ("de-DE") and resolver ("ar-EG").
        await dispatcher.DispatchAsync(
            new NotificationRequest
            {
                EventId = "evt-req",
                NotificationType = "orders.shipped",
                TemplateCode = "order_shipped",
                Locale = "fr-FR",
                Recipients =
                [
                    new NotificationRecipient
                    {
                        Kind = "user",
                        Id = "u-1",
                        Email = "u1@example.com",
                        Locale = "de-DE",
                    },
                ],
            },
            AbortToken
        );

        // 2. Recipient.Locale ("de-DE") beats resolver ("ar-EG").
        await dispatcher.DispatchAsync(
            new NotificationRequest
            {
                EventId = "evt-rec",
                NotificationType = "orders.shipped",
                TemplateCode = "order_shipped",
                Recipients =
                [
                    new NotificationRecipient
                    {
                        Kind = "user",
                        Id = "u-2",
                        Email = "u2@example.com",
                        Locale = "de-DE",
                    },
                ],
            },
            AbortToken
        );

        // 3. No request/recipient/resolver locale -> inherits ambient culture when set, or DefaultLocale when invariant.
        await dispatcher.DispatchAsync(
            new NotificationRequest
            {
                EventId = "evt-ambient",
                NotificationType = "orders.shipped",
                TemplateCode = "order_shipped",
                Recipients =
                [
                    new NotificationRecipient
                    {
                        Kind = "user",
                        Id = "u-none",
                        Email = "unone@example.com",
                    },
                ],
            },
            AbortToken
        );

        await dispatcher.DispatchAsync(
            new NotificationRequest
            {
                EventId = "evt-default",
                NotificationType = "orders.shipped",
                TemplateCode = "order_shipped",
                Recipients =
                [
                    new NotificationRecipient
                    {
                        Kind = "user",
                        Id = "u-none",
                        Email = "unone@example.com",
                    },
                ],
            },
            AbortToken
        );

        using (CultureHelper.Use("en-GB"))
        {
            await executor.ExecuteAsync(
                enqueued.Single(m => string.Equals(m.EventId, "evt-req", StringComparison.Ordinal)),
                AbortToken
            );
            await executor.ExecuteAsync(
                enqueued.Single(m => string.Equals(m.EventId, "evt-rec", StringComparison.Ordinal)),
                AbortToken
            );
            await executor.ExecuteAsync(
                enqueued.Single(m => string.Equals(m.EventId, "evt-ambient", StringComparison.Ordinal)),
                AbortToken
            );
        }

        using (CultureHelper.Use(CultureInfo.InvariantCulture))
        {
            await executor.ExecuteAsync(
                enqueued.Single(m => string.Equals(m.EventId, "evt-default", StringComparison.Ordinal)),
                AbortToken
            );
        }

        renderedCultures["evt-req"].Should().Be("fr-FR");
        renderedCultures["evt-rec"].Should().Be("de-DE");
        renderedCultures["evt-ambient"].Should().Be("en-GB");
        renderedCultures["evt-default"].Should().Be("es-ES");
    }
}
