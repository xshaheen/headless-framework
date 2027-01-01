// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Emails;
using Headless.PushNotifications;
using Headless.Sms;

namespace Headless.Notifications;

/// <summary>
/// Application-supplied renderer that turns a template code into a channel-specific payload at send time, loading the
/// data the template needs from the event and recipient identifiers. Executed inside a
/// <see cref="CultureHelper.Use(string, string?)"/> scope matching the resolved recipient culture, with
/// <c>ICurrentTenant</c> set to the send's tenant.
/// </summary>
public interface INotificationRenderer
{
    /// <summary>Renders the channel payload for <paramref name="context"/>.</summary>
    /// <param name="context">The send context carrying template code, channel, recipient, destination, and locale.</param>
    /// <param name="cancellationToken">Token used to cancel rendering.</param>
    /// <returns>The rendered channel payload. An exception is retried, because nothing was sent yet.</returns>
    ValueTask<RenderedNotification> RenderAsync(NotificationRenderContext context, CancellationToken cancellationToken);
}

/// <summary>Context handed to <see cref="INotificationRenderer"/> at send time inside the delivery consumer.</summary>
public sealed record NotificationRenderContext
{
    /// <summary>Gets the send-ledger row identifier.</summary>
    public required Guid SendId { get; init; }

    /// <summary>Gets the tenant identifier, or <see langword="null"/> for host scope.</summary>
    public string? TenantId { get; init; }

    /// <summary>Gets the logical event identifier.</summary>
    public required string EventId { get; init; }

    /// <summary>Gets the notification type identifier.</summary>
    public required string NotificationType { get; init; }

    /// <summary>Gets the template code to render.</summary>
    public required string TemplateCode { get; init; }

    /// <summary>Gets the channel identifier being sent.</summary>
    public required string Channel { get; init; }

    /// <summary>Gets the target recipient, with the locale recorded at dispatch and without metadata.</summary>
    public required NotificationRecipient Recipient { get; init; }

    /// <summary>
    /// Gets the destination returned by <see cref="INotificationRecipientResolver"/>, or <see langword="null"/> when
    /// none is registered.
    /// </summary>
    public NotificationDestination? Destination { get; init; }

    /// <summary>
    /// Gets the effective BCP-47 locale tag active during rendering (from request override, recipient preference,
    /// ambient culture, or host default), when available.
    /// </summary>
    public string? Locale { get; init; }

    /// <summary>Gets the application record the send is about, when the request named one.</summary>
    public NotificationReference? Reference { get; init; }

    /// <summary>Gets the opaque callback token generated for this send, when available.</summary>
    public string? CallbackToken { get; init; }

    /// <summary>Gets the pre-built callback URL when a base callback URL is configured.</summary>
    public string? CallbackUrl { get; init; }

    /// <summary>Gets an optional named sender override chosen by the channel policy.</summary>
    public string? SenderName { get; init; }
}

/// <summary>Channel-specific payload produced by <see cref="INotificationRenderer"/> at send time.</summary>
public sealed record RenderedNotification
{
    /// <summary>Gets the rendered email request when sending on <see cref="NotificationChannels.Email"/>.</summary>
    public SendSingleEmailRequest? Email { get; init; }

    /// <summary>Gets the rendered SMS request when sending on <see cref="NotificationChannels.Sms"/>.</summary>
    public SendSingleSmsRequest? Sms { get; init; }

    /// <summary>Gets the rendered push request when sending on <see cref="NotificationChannels.Push"/>.</summary>
    public PushNotificationRequest? Push { get; init; }

    /// <summary>
    /// Gets an optional push client identifier override. When <see langword="null"/>,
    /// <see cref="NotificationDestination.PushToken"/> is used.
    /// </summary>
    public string? PushClientIdentifier { get; init; }

    /// <summary>Gets an optional custom payload for application-defined <see cref="INotificationChannelSender"/> implementations.</summary>
    public object? CustomPayload { get; init; }

    /// <summary>Gets an optional named sender override.</summary>
    public string? SenderName { get; init; }

    /// <summary>Creates a rendered email payload.</summary>
    public static RenderedNotification ForEmail(SendSingleEmailRequest request, string? senderName = null)
    {
        Argument.IsNotNull(request);

        return new RenderedNotification { Email = request, SenderName = senderName };
    }

    /// <summary>Creates a rendered SMS payload.</summary>
    public static RenderedNotification ForSms(SendSingleSmsRequest request, string? senderName = null)
    {
        Argument.IsNotNull(request);

        return new RenderedNotification { Sms = request, SenderName = senderName };
    }

    /// <summary>Creates a rendered push payload.</summary>
    public static RenderedNotification ForPush(
        PushNotificationRequest request,
        string? clientIdentifier = null,
        string? senderName = null
    )
    {
        Argument.IsNotNull(request);

        return new RenderedNotification
        {
            Push = request,
            PushClientIdentifier = clientIdentifier,
            SenderName = senderName,
        };
    }

    /// <summary>Creates a rendered payload for a custom channel.</summary>
    public static RenderedNotification ForCustom(object payload, string? senderName = null)
    {
        Argument.IsNotNull(payload);

        return new RenderedNotification { CustomPayload = payload, SenderName = senderName };
    }
}
