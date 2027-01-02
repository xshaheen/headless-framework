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
/// Notification dispatch scenarios for the sandbox: sends across host and tenant scopes and across email, SMS, and push
/// channels, including localized sends, a missing-destination denial, and a preference opt-out denial; an email that
/// bounces for good and reaches the delivery-failure handler; and planned reminders that are cancelled or left waiting.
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

    /// <summary>Dispatches one email of the tenant acme and reports it as bounced, as a provider's webhook would.</summary>
    public static async Task<IReadOnlyList<string>> BounceAsync(
        IServiceProvider provider,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(provider);

        var stamp = provider
            .GetRequiredService<TimeProvider>()
            .GetUtcNow()
            .ToUnixTimeMilliseconds()
            .ToString(CultureInfo.InvariantCulture);

        var result = await provider
            .GetRequiredService<INotificationDispatcher>()
            .DispatchAsync(
                new NotificationRequest
                {
                    EventId = $"order-bounced:{stamp}",
                    NotificationType = "orders.shipped",
                    TemplateCode = "order_shipped",
                    TenantId = "acme",
                    Reference = new NotificationReference("order", stamp),
                    Channels = [NotificationChannels.Email],
                    Recipients = [new NotificationRecipient { Kind = "user", Id = "u-ada" }],
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        var callback = await provider
            .GetRequiredService<INotificationCallbackProcessor>()
            .ProcessAsync(
                new NotificationCallbackRequest
                {
                    Provider = SandboxBounceVerifier.ProviderName,
                    Channel = NotificationChannels.Email,
                    CallbackToken = result.Entries[0].CallbackToken,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return [.. _Summarize("acme", result), $"hard bounce -> {callback.Outcome}"];
    }

    /// <summary>Plans a reminder for two orders three days ahead and cancels one, as paying that order would.</summary>
    public static async Task<IReadOnlyList<string>> ScheduleThenCancelAsync(
        IServiceProvider provider,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(provider);

        var dispatcher = provider.GetRequiredService<INotificationDispatcher>();
        var now = provider.GetRequiredService<TimeProvider>().GetUtcNow();
        var stamp = now.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        List<string> created = [];

        // A cancel reaches the sends of the current tenant only.
        using (provider.GetRequiredService<ICurrentTenant>().Change("acme"))
        {
            foreach (var order in new[] { $"{stamp}-paid", $"{stamp}-unpaid" })
            {
                var result = await dispatcher
                    .DispatchAsync(
                        new NotificationRequest
                        {
                            EventId = $"payment-reminder:{order}",
                            NotificationType = "orders.payment_reminder",
                            TemplateCode = "payment_reminder",
                            Reference = new NotificationReference("order", order),
                            SendAt = now.AddDays(3),
                            Channels = [NotificationChannels.Email, NotificationChannels.Sms],
                            Recipients = [new NotificationRecipient { Kind = "user", Id = "u-ada" }],
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                created.AddRange(_Summarize("acme", result));
            }

            var cancelled = await dispatcher
                .CancelAsync(new NotificationReference("order", $"{stamp}-paid"), cancellationToken)
                .ConfigureAwait(false);
            created.Add(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"cancel order {stamp}-paid -> {cancelled.CancelledCount} cancelled, {cancelled.InFlightCount} in flight"
                )
            );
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

/// <summary>
/// Reports every callback as a hard bounce. It checks no signature, which is safe only because the sandbox maps no
/// webhook endpoint and calls the processor itself.
/// </summary>
internal sealed class SandboxBounceVerifier(TimeProvider timeProvider) : INotificationWebhookVerifier
{
    public const string ProviderName = "sandbox";

    public string Provider => ProviderName;

    public string Channel => NotificationChannels.Email;

    public ValueTask<NotificationWebhookVerificationResult> VerifyAndParseAsync(
        NotificationCallbackRequest request,
        CancellationToken cancellationToken
    )
    {
        return ValueTask.FromResult(
            NotificationWebhookVerificationResult.Verified([
                new NotificationCallbackEvent
                {
                    CallbackToken = request.CallbackToken,
                    DeliveryStatus = NotificationDeliveryStatus.Bounced,
                    IsPermanent = true,
                    OccurredAt = timeProvider.GetUtcNow(),
                    FailureCode = "Permanent.General",
                },
            ])
        );
    }
}

/// <summary>Logs the failure. An application would stop using the address or delete the push token here.</summary>
internal sealed partial class SandboxDeliveryFailureHandler(
    ICurrentTenant currentTenant,
    ILogger<SandboxDeliveryFailureHandler> logger
) : INotificationDeliveryFailureHandler
{
    public ValueTask HandleAsync(NotificationDeliveryFailure failure, CancellationToken cancellationToken)
    {
        _LogFailure(
            logger,
            failure.Kind,
            failure.FailureCode,
            failure.Key.RecipientKind,
            failure.Key.RecipientId,
            currentTenant.Id,
            failure.SendId
        );

        return ValueTask.CompletedTask;
    }

    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Information,
        Message = "Delivery failure {Kind} ({FailureCode}) for {RecipientKind}:{RecipientId} in tenant {TenantId}, send {SendId}"
    )]
    private static partial void _LogFailure(
        ILogger logger,
        NotificationDeliveryFailureKind kind,
        string? failureCode,
        string recipientKind,
        string recipientId,
        string? tenantId,
        Guid sendId
    );
}
