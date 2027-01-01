// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Notifications;

/// <summary>Well-known channel identifiers handled by the built-in notification channel senders.</summary>
/// <remarks>
/// Channel identifiers are case-sensitive portable keys. Applications may add custom channels by registering an
/// <see cref="INotificationChannelSender"/> for any other valid channel key.
/// </remarks>
public static class NotificationChannels
{
    /// <summary>Email delivery through <c>IEmailSender</c>.</summary>
    public const string Email = "email";

    /// <summary>SMS delivery through <c>ISmsSender</c>.</summary>
    public const string Sms = "sms";

    /// <summary>Push notification delivery through <c>IPushNotificationService</c>.</summary>
    public const string Push = "push";
}

/// <summary>Names of the tags that the built-in email channel sender adds to an outgoing email.</summary>
public static class NotificationEmailTags
{
    /// <summary>
    /// The tag that holds <see cref="NotificationRenderContext.CallbackToken"/>. Amazon SES and Resend return it in
    /// their delivery events, so a webhook verifier can copy it to <see cref="NotificationCallbackEvent.CallbackToken"/>.
    /// </summary>
    public const string CallbackToken = "headless_notification_token";
}

/// <summary>Maximum lengths of persisted send-ledger text columns across all storage providers.</summary>
/// <remarks>
/// The natural-key columns (<c>TenantId</c>, <c>EventId</c>, <c>Channel</c>, <c>RecipientKind</c>,
/// <c>RecipientId</c>) total 768 characters (1,536 bytes as <c>nvarchar</c>), fitting within SQL Server's
/// 1,700-byte non-clustered index key limit.
/// </remarks>
public static class NotificationFieldLimits
{
    /// <summary>Maximum length of a tenant identifier.</summary>
    public const int TenantIdMaxLength = 128;

    /// <summary>Maximum length of a logical event identifier.</summary>
    public const int EventIdMaxLength = 256;

    /// <summary>Maximum length of a notification type identifier.</summary>
    public const int NotificationTypeMaxLength = 128;

    /// <summary>Maximum length of a template code.</summary>
    public const int TemplateCodeMaxLength = 128;

    /// <summary>Maximum length of a channel identifier.</summary>
    public const int ChannelMaxLength = 64;

    /// <summary>Maximum length of a recipient kind identifier.</summary>
    public const int RecipientKindMaxLength = 64;

    /// <summary>Maximum length of a recipient identifier.</summary>
    public const int RecipientIdMaxLength = 256;

    /// <summary>Maximum length of a <see cref="NotificationReference.Kind"/>.</summary>
    public const int ReferenceKindMaxLength = 64;

    /// <summary>Maximum length of a <see cref="NotificationReference.Id"/>.</summary>
    public const int ReferenceIdMaxLength = 256;

    /// <summary>Maximum length of a provider-assigned message identifier.</summary>
    public const int ProviderMessageIdMaxLength = 256;

    /// <summary>Maximum length of a delivery-status callback token.</summary>
    public const int CallbackTokenMaxLength = 128;

    /// <summary>Maximum length of a named sender chosen by the channel policy.</summary>
    public const int SenderNameMaxLength = 128;

    /// <summary>Maximum length of a channel-policy denial reason.</summary>
    public const int DenialReasonMaxLength = 256;

    /// <summary>Maximum length of a recorded failure kind tag.</summary>
    public const int FailureKindMaxLength = 64;

    /// <summary>
    /// Maximum length of a provider failure code. A code holds only ASCII letters, digits, and <c>_ . : -</c>; any other
    /// value is stored as <see langword="null"/>.
    /// </summary>
    public const int FailureCodeMaxLength = 128;

    /// <summary>Maximum length of a recorded failure error summary.</summary>
    public const int FailureErrorMaxLength = 1024;

    /// <summary>Maximum length of a persisted BCP-47 locale tag (for example <c>ar-EG</c> or <c>en-US</c>).</summary>
    public const int LocaleMaxLength = 35;
}
