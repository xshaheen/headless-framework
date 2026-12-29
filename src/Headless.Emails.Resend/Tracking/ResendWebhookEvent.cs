// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Serialization;

namespace Headless.Emails.Resend.Tracking;

/// <summary>
/// A webhook event envelope published by Resend for email delivery, bounce, complaint, open, click,
/// failure, and suppression events.
/// </summary>
/// <remarks>
/// Verify the request signature with <see cref="ResendWebhookVerifier.Verify"/> (or verify and deserialize in one
/// step with <see cref="ResendWebhookVerifier.TryVerifyAndDeserialize"/>) before trusting the payload. Correlate
/// an event with an earlier send through <see cref="ResendEmailEventData.EmailId"/>, which equals
/// <see cref="SendSingleEmailResponse.ProviderMessageId"/>.
/// </remarks>
public sealed record ResendWebhookEvent
{
    /// <summary>Gets the event type string. See <see cref="ResendWebhookEventTypes"/> for known values.</summary>
    [JsonPropertyName("type")]
    public string EventType { get; init; } = null!;

    /// <summary>Gets the UTC timestamp when the webhook event was created.</summary>
    [JsonPropertyName("created_at")]
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>Gets the email event payload.</summary>
    [JsonPropertyName("data")]
    public ResendEmailEventData Data { get; init; } = null!;

    /// <summary>Captures any additional fields Resend adds to the envelope.</summary>
    [JsonExtensionData]
    public IDictionary<string, object?> ExtensionData { get; set; } =
        new Dictionary<string, object?>(StringComparer.Ordinal);
}

/// <summary>
/// The <c>data</c> payload of a Resend email webhook event.
/// </summary>
public sealed record ResendEmailEventData
{
    /// <summary>Gets the UTC timestamp when the email record was created.</summary>
    [JsonPropertyName("created_at")]
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>Gets the Resend email identifier, matching <see cref="SendSingleEmailResponse.ProviderMessageId"/>.</summary>
    [JsonPropertyName("email_id")]
    public string EmailId { get; init; } = null!;

    /// <summary>Gets the RFC 5322 <c>Message-ID</c> header value when present.</summary>
    [JsonPropertyName("message_id")]
    public string? MessageId { get; init; }

    /// <summary>Gets the sender address string.</summary>
    [JsonPropertyName("from")]
    public string From { get; init; } = null!;

    /// <summary>Gets the primary recipient addresses.</summary>
    [JsonPropertyName("to")]
    public IReadOnlyList<string> To
    {
        get;
        // Source-generated deserialization assigns null to an init property the JSON omits.
        init => field = value ?? [];
    } = [];

    /// <summary>Gets the carbon copy recipient addresses when present.</summary>
    [JsonPropertyName("cc")]
    public IReadOnlyList<string>? Cc { get; init; }

    /// <summary>Gets the blind carbon copy recipient addresses when present.</summary>
    [JsonPropertyName("bcc")]
    public IReadOnlyList<string>? Bcc { get; init; }

    /// <summary>Gets the reply-to addresses when present.</summary>
    [JsonPropertyName("reply_to")]
    public IReadOnlyList<string>? ReplyTo { get; init; }

    /// <summary>Gets the addresses an inbound email was received for, when present.</summary>
    [JsonPropertyName("received_for")]
    public IReadOnlyList<string>? ReceivedFor { get; init; }

    /// <summary>Gets the email subject line.</summary>
    [JsonPropertyName("subject")]
    public string Subject { get; init; } = null!;

    /// <summary>Gets custom headers attached to the email when present.</summary>
    [JsonPropertyName("headers")]
    public IReadOnlyList<ResendWebhookHeader>? Headers { get; init; }

    /// <summary>Gets the broadcast identifier when the email came from a Resend broadcast.</summary>
    [JsonPropertyName("broadcast_id")]
    public string? BroadcastId { get; init; }

    /// <summary>Gets the hosted template identifier when the email used a Resend template.</summary>
    [JsonPropertyName("template_id")]
    public string? TemplateId { get; init; }

    /// <summary>Gets metadata tags attached to the email when present.</summary>
    [JsonPropertyName("tags")]
    public IReadOnlyDictionary<string, string>? Tags { get; init; }

    /// <summary>Gets attachment metadata for received emails when present.</summary>
    [JsonPropertyName("attachments")]
    public IReadOnlyList<ResendWebhookAttachment>? Attachments { get; init; }

    /// <summary>Gets bounce details. Present when <see cref="ResendWebhookEvent.EventType"/> is <c>email.bounced</c>.</summary>
    [JsonPropertyName("bounce")]
    public ResendBounceEvent? Bounce { get; init; }

    /// <summary>Gets click details. Present when <see cref="ResendWebhookEvent.EventType"/> is <c>email.clicked</c>.</summary>
    [JsonPropertyName("click")]
    public ResendClickEvent? Click { get; init; }

    /// <summary>Gets open details. Present when <see cref="ResendWebhookEvent.EventType"/> is <c>email.opened</c>.</summary>
    [JsonPropertyName("open")]
    public ResendOpenEvent? Open { get; init; }

    /// <summary>Gets failure details. Present when <see cref="ResendWebhookEvent.EventType"/> is <c>email.failed</c>.</summary>
    [JsonPropertyName("failed")]
    public ResendFailedEvent? Failed { get; init; }

    /// <summary>Gets suppression details. Present when <see cref="ResendWebhookEvent.EventType"/> is <c>email.suppressed</c>.</summary>
    [JsonPropertyName("suppressed")]
    public ResendSuppressedEvent? Suppressed { get; init; }

    /// <summary>Captures any additional fields Resend adds to the event data.</summary>
    [JsonExtensionData]
    public IDictionary<string, object?> ExtensionData { get; set; } =
        new Dictionary<string, object?>(StringComparer.Ordinal);
}

/// <summary>A custom header included in a Resend webhook event.</summary>
public sealed record ResendWebhookHeader
{
    /// <summary>Gets the header name.</summary>
    [JsonPropertyName("name")]
    public string Name { get; init; } = null!;

    /// <summary>Gets the header value.</summary>
    [JsonPropertyName("value")]
    public string Value { get; init; } = null!;
}

/// <summary>Attachment metadata included in a Resend <c>email.received</c> webhook event.</summary>
public sealed record ResendWebhookAttachment
{
    /// <summary>Gets the attachment identifier.</summary>
    [JsonPropertyName("id")]
    public string Id { get; init; } = null!;

    /// <summary>Gets the MIME content type.</summary>
    [JsonPropertyName("content_type")]
    public string ContentType { get; init; } = null!;

    /// <summary>Gets the attachment file name when present.</summary>
    [JsonPropertyName("filename")]
    public string? Filename { get; init; }

    /// <summary>Gets the MIME content disposition when present.</summary>
    [JsonPropertyName("content_disposition")]
    public string? ContentDisposition { get; init; }

    /// <summary>Gets the inline Content-ID when present.</summary>
    [JsonPropertyName("content_id")]
    public string? ContentId { get; init; }
}

/// <summary>Bounce details from a Resend <c>email.bounced</c> webhook event.</summary>
public sealed record ResendBounceEvent
{
    /// <summary>Gets the human-readable bounce message.</summary>
    [JsonPropertyName("message")]
    public string Message { get; init; } = null!;

    /// <summary>Gets the bounce type (for example <c>Permanent</c> or <c>Transient</c>).</summary>
    [JsonPropertyName("type")]
    public string Type { get; init; } = null!;

    /// <summary>Gets the bounce sub-type (for example <c>General</c>, <c>NoEmail</c>, or <c>Suppressed</c>).</summary>
    [JsonPropertyName("subType")]
    public string SubType { get; init; } = null!;

    /// <summary>Gets SMTP diagnostic codes when reported by the receiving mail server.</summary>
    [JsonPropertyName("diagnosticCode")]
    public IReadOnlyList<string>? DiagnosticCode { get; init; }
}

/// <summary>Click details from a Resend <c>email.clicked</c> webhook event.</summary>
public sealed record ResendClickEvent
{
    /// <summary>Gets the IP address of the client that clicked the link.</summary>
    [JsonPropertyName("ipAddress")]
    public string IpAddress { get; init; } = null!;

    /// <summary>Gets the clicked URL.</summary>
    [JsonPropertyName("link")]
    public string Link { get; init; } = null!;

    /// <summary>Gets the UTC timestamp when the link was clicked.</summary>
    [JsonPropertyName("timestamp")]
    public DateTimeOffset ClickedAt { get; init; }

    /// <summary>Gets the HTTP <c>User-Agent</c> of the client that clicked the link.</summary>
    [JsonPropertyName("userAgent")]
    public string UserAgent { get; init; } = null!;
}

/// <summary>Open details from a Resend <c>email.opened</c> webhook event.</summary>
public sealed record ResendOpenEvent
{
    /// <summary>Gets the IP address of the client that opened the email.</summary>
    [JsonPropertyName("ipAddress")]
    public string IpAddress { get; init; } = null!;

    /// <summary>Gets the UTC timestamp when the email was opened.</summary>
    [JsonPropertyName("timestamp")]
    public DateTimeOffset OpenedAt { get; init; }

    /// <summary>Gets the HTTP <c>User-Agent</c> of the client that opened the email.</summary>
    [JsonPropertyName("userAgent")]
    public string UserAgent { get; init; } = null!;
}

/// <summary>Failure details from a Resend <c>email.failed</c> webhook event.</summary>
public sealed record ResendFailedEvent
{
    /// <summary>Gets the failure reason reported by Resend.</summary>
    [JsonPropertyName("reason")]
    public string Reason { get; init; } = null!;
}

/// <summary>Suppression details from a Resend <c>email.suppressed</c> webhook event.</summary>
public sealed record ResendSuppressedEvent
{
    /// <summary>Gets the suppression message.</summary>
    [JsonPropertyName("message")]
    public string Message { get; init; } = null!;

    /// <summary>Gets the suppression type (for example <c>Suppressed</c> or <c>OnAccountSuppressionList</c>).</summary>
    [JsonPropertyName("type")]
    public string Type { get; init; } = null!;

    /// <summary>Gets the suppression reason (for example <c>previous_bounce</c> or <c>previous_complaint</c>).</summary>
    [JsonPropertyName("reason")]
    public string? Reason { get; init; }

    /// <summary>Gets SMTP diagnostic codes when present.</summary>
    [JsonPropertyName("diagnosticCode")]
    public IReadOnlyList<string>? DiagnosticCode { get; init; }
}
