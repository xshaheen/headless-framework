// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Frozen;

namespace Headless.Emails;

/// <summary>
/// Describes a single email message sent through <see cref="IEmailSender"/>.
/// </summary>
/// <remarks>
/// At least one of <see cref="MessageHtml"/> or <see cref="MessageText"/> must be set. All providers call
/// <see cref="Validate"/> (which calls <see cref="EnsureHasBody"/>) before sending, so a body-less or malformed
/// request is rejected identically regardless of backend (except <c>UseNoop</c>, which discards without validation).
/// </remarks>
public sealed record SendSingleEmailRequest
{
    /// <summary>Gets the sender address displayed in the email From header.</summary>
    public required EmailRequestAddress From { get; init; }

    /// <summary>Gets the recipients of the email message.</summary>
    public required EmailRequestDestination Destination { get; init; }

    /// <summary>Gets the subject line of the email.</summary>
    public required string Subject { get; init; }

    /// <summary>
    /// Gets the HTML body of the email. When both <see cref="MessageHtml"/> and <see cref="MessageText"/> are
    /// provided, clients that support HTML prefer this body.
    /// </summary>
    public string? MessageHtml { get; init; }

    /// <summary>
    /// Gets the plain-text body of the email, used as a fallback when the recipient's client does not
    /// render HTML.
    /// </summary>
    public string? MessageText { get; init; }

    /// <summary>
    /// Gets the reply-to email addresses for the message. Supported by all real providers. Defaults to an empty list.
    /// </summary>
    public IReadOnlyList<EmailRequestAddress> ReplyTo { get; init; } = [];

    /// <summary>
    /// Gets custom RFC 5322 headers to include on the outgoing email (for example <c>List-Unsubscribe</c>,
    /// <c>In-Reply-To</c>, or <c>References</c>). Header names and values must be non-empty and must not contain
    /// CR or LF characters. Supported by all real providers. Defaults to an empty dictionary.
    /// </summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = FrozenDictionary<string, string>.Empty;

    /// <summary>
    /// Gets provider-level metadata tags (name/value pairs) attached to the send for analytics, event correlation,
    /// or webhook filtering. Supported natively by AWS SES, Resend, and Dev; silently ignored by Azure Communication
    /// Services and MailKit SMTP. Tag names and values for AWS SES and Resend may contain only ASCII letters, digits,
    /// underscores, and hyphens (max 256 characters). Defaults to an empty dictionary.
    /// </summary>
    public IReadOnlyDictionary<string, string> Tags { get; init; } = FrozenDictionary<string, string>.Empty;

    /// <summary>
    /// Gets an optional caller-supplied idempotency key so retried jobs or message handlers avoid duplicate sends
    /// on providers that support native request deduplication. Supported natively by Resend (<c>Idempotency-Key</c>
    /// header, 1–256 characters) and captured by Dev; silently ignored by AWS SES, Azure Communication Services,
    /// and MailKit SMTP.
    /// </summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>Gets the attachments (regular and inline CID) to include in the email. Defaults to an empty list.</summary>
    public IReadOnlyList<EmailRequestAttachment> Attachments { get; init; } = [];

    /// <summary>
    /// Validates that at least one of <see cref="MessageHtml"/> or <see cref="MessageText"/> contains content.
    /// All providers invoke this before sending, so a body-less request is rejected identically regardless
    /// of backend.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Both <see cref="MessageHtml"/> and <see cref="MessageText"/> are <see langword="null"/>, empty, or
    /// contain only white space.
    /// </exception>
    public void EnsureHasBody()
    {
        if (string.IsNullOrWhiteSpace(MessageHtml) && string.IsNullOrWhiteSpace(MessageText))
        {
            throw new InvalidOperationException("At least one of MessageHtml or MessageText must be provided.");
        }
    }

    /// <summary>
    /// Validates the request invariants shared across all email providers: body presence, header names and values
    /// (non-empty and free of CR/LF header-injection characters), tag names and values, optional
    /// <see cref="IdempotencyKey"/>, and optional inline attachment <see cref="EmailRequestAttachment.ContentId"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Both <see cref="MessageHtml"/> and <see cref="MessageText"/> are <see langword="null"/>, empty, or
    /// contain only white space.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// A header name contains non-RFC-5322 characters (outside printable US-ASCII <c>0x21..0x7E</c> or <c>:</c>), or a
    /// header value, tag, <see cref="IdempotencyKey"/>, or attachment <see cref="EmailRequestAttachment.ContentId"/>
    /// is empty/whitespace or contains prohibited line-break characters (<c>\r</c>, <c>\n</c>).
    /// </exception>
    public void Validate()
    {
        _Validate(this);
    }

    private static void _Validate(SendSingleEmailRequest request)
    {
        request.EnsureHasBody();

        if (request.Headers is not null)
        {
            foreach (var (name, value) in request.Headers)
            {
                if (string.IsNullOrWhiteSpace(name))
                {
                    throw new ArgumentException("Email header name must not be null or white space.", nameof(request));
                }

                if (!IsValidHeaderName(name))
                {
                    throw new ArgumentException(
                        $"Email header name '{name}' must contain only printable US-ASCII characters (excluding ':').",
                        nameof(request)
                    );
                }

                if (string.IsNullOrWhiteSpace(value))
                {
                    throw new ArgumentException(
                        $"Email header '{name}' value must not be null or white space.",
                        nameof(request)
                    );
                }

                if (_ContainsLineBreak(value))
                {
                    throw new ArgumentException(
                        $"Email header '{name}' value must not contain CR or LF characters.",
                        nameof(request)
                    );
                }
            }
        }

        if (request.Tags is not null)
        {
            foreach (var (name, value) in request.Tags)
            {
                if (string.IsNullOrWhiteSpace(name))
                {
                    throw new ArgumentException("Email tag name must not be null or white space.", nameof(request));
                }

                if (_ContainsLineBreak(name))
                {
                    throw new ArgumentException(
                        "Email tag name must not contain CR or LF characters.",
                        nameof(request)
                    );
                }

                if (string.IsNullOrWhiteSpace(value))
                {
                    throw new ArgumentException(
                        $"Email tag '{name}' value must not be null or white space.",
                        nameof(request)
                    );
                }

                if (_ContainsLineBreak(value))
                {
                    throw new ArgumentException(
                        $"Email tag '{name}' value must not contain CR or LF characters.",
                        nameof(request)
                    );
                }
            }
        }

        if (request.IdempotencyKey is not null)
        {
            ValidateIdempotencyKey(request.IdempotencyKey);
        }

        if (request.Attachments is not null)
        {
            foreach (var attachment in request.Attachments)
            {
                if (attachment is null)
                {
                    throw new ArgumentNullException(
                        nameof(request),
                        "Email attachments must not contain null entries."
                    );
                }

                if (attachment.ContentId is null)
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(attachment.ContentId))
                {
                    throw new ArgumentException(
                        "Attachment ContentId must not be empty or white space when specified.",
                        nameof(request)
                    );
                }

                if (_ContainsLineBreak(attachment.ContentId))
                {
                    throw new ArgumentException(
                        "Attachment ContentId must not contain CR or LF characters.",
                        nameof(request)
                    );
                }

                var trimmed = attachment.ContentId.AsSpan().Trim();
                if (trimmed.Length >= 2 && trimmed[0] == '<' && trimmed[^1] == '>')
                {
                    trimmed = trimmed[1..^1].Trim();
                }

                if (trimmed.IsEmpty)
                {
                    throw new ArgumentException(
                        "Attachment ContentId must not be empty when angle brackets are removed.",
                        nameof(request)
                    );
                }
            }
        }
    }

    internal static bool IsValidHeaderName(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        foreach (var c in name)
        {
            if (c is < '!' or > '~' or ':')
            {
                return false;
            }
        }

        return true;
    }

    internal static void ValidateIdempotencyKey(string idempotencyKey)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new ArgumentException(
                "IdempotencyKey must not be empty or white space when specified.",
                nameof(idempotencyKey)
            );
        }

        if (_ContainsLineBreak(idempotencyKey))
        {
            throw new ArgumentException("IdempotencyKey must not contain CR or LF characters.", nameof(idempotencyKey));
        }
    }

    private static bool _ContainsLineBreak(string value)
    {
        return value.AsSpan().IndexOfAny('\r', '\n') >= 0;
    }
}

/// <summary>
/// Represents an email address and an optional display name.
/// </summary>
/// <param name="EmailAddress">The RFC 5321 email address, for example <c>user@example.com</c>.</param>
/// <param name="DisplayName">
/// The display name shown alongside the address, for example <c>Alice</c>. When <see langword="null"/>,
/// only the bare address is used.
/// </param>
public sealed record EmailRequestAddress(string EmailAddress, string? DisplayName = null)
{
    /// <summary>
    /// Implicitly converts an email address string to an <see cref="EmailRequestAddress"/> with no
    /// display name.
    /// </summary>
    /// <param name="operand">The email address string.</param>
    public static implicit operator EmailRequestAddress(string operand) => new(operand);

    /// <summary>
    /// Converts an email address string to an <see cref="EmailRequestAddress"/> with no display name.
    /// </summary>
    /// <param name="operand">The email address string.</param>
    /// <returns>A new <see cref="EmailRequestAddress"/> instance.</returns>
    public static EmailRequestAddress FromString(string operand)
    {
        return operand;
    }

    /// <summary>
    /// Formats the address as <c>"DisplayName &lt;EmailAddress&gt;"</c> when a display name is set;
    /// otherwise returns the bare <see cref="EmailAddress"/>.
    /// </summary>
    /// <returns>The formatted address string.</returns>
    public override string ToString()
    {
        return DisplayName is null ? EmailAddress : $"{DisplayName} <{EmailAddress}>";
    }
}

/// <summary>
/// Represents recipient addresses for an outgoing email.
/// </summary>
public sealed record EmailRequestDestination
{
    /// <summary>Gets the primary recipient addresses (To line).</summary>
    public required IReadOnlyList<EmailRequestAddress> ToAddresses { get; init; }

    /// <summary>Gets the blind carbon copy recipient addresses. Defaults to an empty list.</summary>
    public IReadOnlyList<EmailRequestAddress> BccAddresses { get; init; } = [];

    /// <summary>Gets the carbon copy recipient addresses. Defaults to an empty list.</summary>
    public IReadOnlyList<EmailRequestAddress> CcAddresses { get; init; } = [];
}

/// <summary>
/// Represents a binary or inline file attachment in an outgoing email.
/// </summary>
public sealed record EmailRequestAttachment
{
    /// <summary>Gets the file name displayed to the recipient, for example <c>invoice.pdf</c> or <c>logo.png</c>.</summary>
    public required string Name { get; init; }

    /// <summary>Gets the raw file content bytes.</summary>
    public required ReadOnlyMemory<byte> File { get; init; }

    /// <summary>
    /// Gets the MIME content type of the attachment, for example <c>application/pdf</c>. When
    /// <see langword="null"/>, providers that require an explicit content type infer it from the
    /// <see cref="Name"/> extension.
    /// </summary>
    public string? ContentType { get; init; }

    /// <summary>
    /// Gets the inline Content-ID (CID) used to embed this attachment in <see cref="SendSingleEmailRequest.MessageHtml"/>
    /// via a <c>cid:</c> reference (for example <c>"logo"</c> referenced as <c>&lt;img src="cid:logo"&gt;</c>).
    /// Supply the bare identifier without enclosing angle brackets. When <see langword="null"/>, the attachment is
    /// sent as a standard file attachment. Supported by all real providers.
    /// </summary>
    public string? ContentId { get; init; }
}
