// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Checks;
using Headless.Emails;
using Headless.MultiTenancy;
using Headless.Notifications;
using Headless.PushNotifications;
using Headless.Sms;

namespace Headless.Dashboards.Sandbox;

/// <summary>
/// Notification dispatch scenarios for the sandbox: sends across host and tenant scopes across email, SMS, and push
/// channels, including localized sends, a missing-destination denial, and a preference opt-out denial.
/// </summary>
public static class SandboxNotifications
{
    public const string OptedOutRecipientId = "u-opted-out";

    public static async Task<IReadOnlyList<string>> SeedAsync(
        IServiceProvider provider,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(provider);

        var dispatcher = provider.GetRequiredService<INotificationDispatcher>();
        var tenant = provider.GetRequiredService<ICurrentTenant>();
        var clock = provider.GetRequiredService<TimeProvider>();
        var stamp = clock.GetUtcNow().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        List<string> created = [];

        var hostResult = await dispatcher
            .DispatchAsync(
                new NotificationRequest
                {
                    EventId = $"security-login:{stamp}",
                    NotificationType = "security.login",
                    TemplateCode = "security_login",
                    IsCritical = true,
                    Locale = "en-GB",
                    Channels = [NotificationChannels.Email, NotificationChannels.Push],
                    Recipients = [new NotificationRecipient { Kind = "user", Id = "u-admin" }],
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        created.AddRange(_Summarize("host", hostResult));

        using (tenant.Change("acme"))
        {
            var shipped = await dispatcher
                .DispatchAsync(
                    new NotificationRequest
                    {
                        EventId = $"order-shipped:{stamp}",
                        NotificationType = "orders.shipped",
                        TemplateCode = "order_shipped",
                        Reference = new NotificationReference("order", stamp),
                        Channels = [NotificationChannels.Email, NotificationChannels.Sms, NotificationChannels.Push],
                        Recipients =
                        [
                            new NotificationRecipient
                            {
                                Kind = "user",
                                Id = "u-ada",
                                Locale = "en-US",
                            },
                            new NotificationRecipient
                            {
                                Kind = "user",
                                Id = "u-omar",
                                Locale = "ar-EG",
                            },
                        ],
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
            created.AddRange(_Summarize("acme", shipped));
        }

        using (tenant.Change("globex"))
        {
            var digest = await dispatcher
                .DispatchAsync(
                    new NotificationRequest
                    {
                        EventId = $"weekly-digest:{stamp}",
                        NotificationType = "digest.weekly",
                        TemplateCode = "weekly_digest",
                        Channels = [NotificationChannels.Email],
                        Recipients =
                        [
                            new NotificationRecipient
                            {
                                Kind = "user",
                                Id = OptedOutRecipientId,
                                Locale = "en-US",
                            },
                        ],
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
            created.AddRange(_Summarize("globex", digest));
        }

        return created;
    }

    private static IEnumerable<string> _Summarize(string scope, NotificationDispatchResult result) =>
        result.Entries.Select(entry =>
            $"{scope} {entry.Channel} {entry.RecipientKind}:{entry.RecipientId} -> {entry.Outcome} ({entry.SendId})"
        );
}

/// <summary>The sandbox's address book. Omar has no push token, so that send ends as a missing-destination denial.</summary>
internal sealed class SandboxNotificationRecipientResolver : INotificationRecipientResolver
{
    public ValueTask<NotificationDestination?> ResolveAsync(
        NotificationRecipientContext context,
        CancellationToken cancellationToken
    )
    {
        NotificationDestination? destination = context.RecipientId switch
        {
            "u-admin" => new() { Email = "admin@example.com" },
            "u-ada" => new()
            {
                Email = "ada@example.com",
                Phone = new SmsRequestDestination(20, "1000000001"),
                PushToken = "device-token-ada-iphone",
            },
            "u-omar" => new() { Email = "omar@example.com", Phone = new SmsRequestDestination(20, "1000000002") },
            SandboxNotifications.OptedOutRecipientId => new() { Email = "opted-out@example.com" },
            _ => null,
        };

        return ValueTask.FromResult(destination);
    }
}

internal sealed class SandboxNotificationRenderer : INotificationRenderer
{
    public ValueTask<RenderedNotification> RenderAsync(
        NotificationRenderContext context,
        CancellationToken cancellationToken
    )
    {
        var locale = context.Locale ?? CultureInfo.CurrentUICulture.Name;

        var rendered = context.Channel switch
        {
            NotificationChannels.Email => RenderedNotification.ForEmail(
                new SendSingleEmailRequest
                {
                    From = new EmailRequestAddress("notifications@example.com", "Headless Sandbox"),
                    Destination = new EmailRequestDestination { ToAddresses = [new(context.Destination!.Email!)] },
                    Subject = $"[{context.NotificationType}] ({locale})",
                    MessageText = $"Notification {context.TemplateCode} for event {context.EventId}.",
                }
            ),
            NotificationChannels.Sms => RenderedNotification.ForSms(
                new SendSingleSmsRequest
                {
                    Destination = context.Destination!.Phone!,
                    Text = $"[{context.NotificationType}] Event {context.EventId} ({locale})",
                }
            ),
            _ => RenderedNotification.ForPush(
                new PushNotificationRequest
                {
                    Title = context.NotificationType,
                    Body = $"Event {context.EventId} ({locale})",
                }
            ),
        };

        return ValueTask.FromResult(rendered);
    }
}

internal sealed class SandboxNotificationPreferenceProvider : INotificationPreferenceProvider
{
    public ValueTask<NotificationPreferences> GetPreferencesAsync(
        NotificationChannelPolicyContext context,
        CancellationToken cancellationToken
    )
    {
        if (string.Equals(context.Recipient.Id, SandboxNotifications.OptedOutRecipientId, StringComparison.Ordinal))
        {
            return ValueTask.FromResult(
                new NotificationPreferences
                {
                    UserNotificationType = new NotificationPreferenceLayer { Global = NotificationPreferenceState.Off },
                }
            );
        }

        return ValueTask.FromResult(NotificationPreferences.Default);
    }
}
