// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Sms.Twilio;

/// <summary>Options for the Twilio SMS provider.</summary>
/// <remarks>
/// <para>
/// Twilio sends to one recipient per API call; bulk sends are not supported.
/// </para>
/// <para>
/// Authenticate either with <see cref="Sid"/> and <see cref="AuthToken"/>, or with a scoped Twilio API key
/// (<see cref="ApiKeySid"/> and <see cref="ApiKeySecret"/>) alongside <see cref="Sid"/> as the Account SID.
/// When <see cref="ApiKeySid"/> is set, REST requests authenticate with the API key while <see cref="AuthToken"/>
/// remains optional (still required only if validating incoming webhooks via <see cref="ITwilioWebhookValidator"/>).
/// </para>
/// <para>
/// Set either <see cref="From"/> (an E.164 phone number or alphanumeric sender ID) or
/// <see cref="MessagingServiceSid"/>; when both are set, <see cref="MessagingServiceSid"/> takes precedence and
/// <see cref="From"/> is omitted from the request.
/// </para>
/// </remarks>
[PublicAPI]
[ConfigurationSchema(SectionPath, AllowNamedSections = true)]
public sealed class TwilioSmsOptions
{
    /// <summary>
    /// The canonical configuration section path for Twilio SMS options (<c>Headless:Sms:Twilio</c>).
    /// Default registrations bind this section; named registrations bind <c>Headless:Sms:Twilio:{name}</c>.
    /// </summary>
    public const string SectionPath = "Headless:Sms:Twilio";

    internal static readonly TimeSpan MinValidityPeriod = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan MaxValidityPeriod = TimeSpan.FromSeconds(36_000);

    /// <summary>The Twilio Account SID (<c>AC...</c>). Found in the Twilio Console dashboard.</summary>
    public required string Sid { get; set; }

    /// <summary>
    /// The Twilio Auth Token. Required unless <see cref="ApiKeySid"/> and <see cref="ApiKeySecret"/> are configured;
    /// also used by <see cref="ITwilioWebhookValidator"/> to verify <c>X-Twilio-Signature</c> headers.
    /// </summary>
    public string? AuthToken { get; set; }

    /// <summary>
    /// Optional Twilio API Key SID (<c>SK</c> followed by 32 hex digits). When set together with
    /// <see cref="ApiKeySecret"/>, REST requests authenticate using the API key instead of <see cref="AuthToken"/>.
    /// </summary>
    public string? ApiKeySid { get; set; }

    /// <summary>
    /// Optional Twilio API Key secret paired with <see cref="ApiKeySid"/>.
    /// </summary>
    public string? ApiKeySecret { get; set; }

    /// <summary>
    /// The sender: an E.164 phone number (for example <c>+12025551234</c>) or an alphanumeric sender ID of 1–11
    /// ASCII letters, digits, and internal spaces containing at least one letter (for example <c>MyApp</c>). Required
    /// when <see cref="MessagingServiceSid"/> is not set; omitted when <see cref="MessagingServiceSid"/> is set.
    /// </summary>
    public string? From { get; set; }

    /// <summary>
    /// Optional Twilio Messaging Service SID (<c>MG</c> followed by 32 hex digits). When set, Twilio selects the
    /// sender from the service's sender pool and <see cref="From"/> is not sent.
    /// </summary>
    public string? MessagingServiceSid { get; set; }

    /// <summary>
    /// Optional Twilio region (for example <c>us1</c>, <c>ie1</c>). Controls which Twilio infrastructure
    /// region handles the request. <see langword="null"/> uses the default region.
    /// </summary>
    public string? Region { get; set; }

    /// <summary>
    /// Optional Twilio Edge location (for example <c>ashburn</c>, <c>dublin</c>). Combined with
    /// <see cref="Region"/> to select a specific point of presence. <see langword="null"/> uses the
    /// default edge.
    /// </summary>
    public string? Edge { get; set; }

    /// <summary>
    /// Optional absolute <c>https://</c> URL (without user info or fragment) to which Twilio posts message delivery
    /// status callbacks.
    /// </summary>
    public string? StatusCallbackUrl { get; set; }

    /// <summary>
    /// Optional query parameter name appended to <see cref="StatusCallbackUrl"/> with
    /// <see cref="SendSingleSmsRequest.MessageId"/> when both are non-empty (for example <c>send</c>).
    /// Requires <see cref="StatusCallbackUrl"/> to be set.
    /// </summary>
    public string? StatusCallbackMessageIdQueryParameter { get; set; }

    /// <summary>
    /// Optional Twilio content retention policy. When <see langword="null"/>, the parameter is omitted and the
    /// account default applies.
    /// </summary>
    /// <remarks>
    /// Set <see cref="TwilioContentRetention.Discard"/> when message bodies carry personal data (one-time codes,
    /// names, case details), so Twilio does not keep them in its message logs. Twilio rejects a message carrying this
    /// parameter, with error <c>30029</c>, when the account is not enabled for Message Redaction (a Twilio Editions
    /// feature), which is why it stays unset by default. The sender reports that rejection as
    /// <see cref="SmsFailureKind.Configuration"/>.
    /// </remarks>
    public TwilioContentRetention? ContentRetention { get; set; }

    /// <summary>
    /// Optional Twilio address retention policy. When <see langword="null"/>, the parameter is omitted and the
    /// account default applies.
    /// </summary>
    /// <remarks>
    /// Set <see cref="TwilioAddressRetention.Obfuscate"/> so Twilio does not keep recipients' phone numbers in its
    /// message logs. Twilio rejects a message carrying this parameter, with error <c>30030</c>, when the account is not
    /// enabled for Message Redaction (a Twilio Editions feature), which is why it stays unset by default. The sender
    /// reports that rejection as <see cref="SmsFailureKind.Configuration"/>.
    /// </remarks>
    public TwilioAddressRetention? AddressRetention { get; set; }

    /// <summary>
    /// Optional maximum duration a message may remain queued in Twilio before being dropped (whole seconds between
    /// 1 second and 10 hours / 36,000 seconds). Useful for time-sensitive messages such as one-time codes.
    /// </summary>
    public TimeSpan? ValidityPeriod { get; set; }

    /// <summary>
    /// Optional flag asking Twilio to replace Unicode lookalike characters with GSM-7 equivalents to avoid
    /// unintended UCS-2 segment splitting.
    /// </summary>
    public bool? SmartEncoded { get; set; }

    /// <summary>
    /// Optional flag asking Twilio to shorten URLs in the message body. Requires <see cref="MessagingServiceSid"/>
    /// with Link Shortening configured when <see langword="true"/>.
    /// </summary>
    public bool? ShortenUrls { get; set; }
}

[UsedImplicitly]
internal sealed partial class TwilioSmsOptionsValidator : AbstractValidator<TwilioSmsOptions>
{
    public TwilioSmsOptionsValidator()
    {
        RuleFor(x => x.Sid).NotEmpty();

        RuleFor(x => x.AuthToken)
            .NotEmpty()
            .When(x => string.IsNullOrEmpty(x.ApiKeySid) && string.IsNullOrEmpty(x.ApiKeySecret))
            .WithMessage("Set either AuthToken or both ApiKeySid and ApiKeySecret.");

        RuleFor(x => x.ApiKeySid)
            .NotEmpty()
            .When(x => !string.IsNullOrEmpty(x.ApiKeySecret))
            .WithMessage("ApiKeySid must be set when ApiKeySecret is specified.");

        RuleFor(x => x.ApiKeySid)
            .Matches(ApiKeySidRegex)
            .When(x => !string.IsNullOrEmpty(x.ApiKeySid))
            .WithMessage("ApiKeySid must start with 'SK' followed by 32 hex characters.");

        RuleFor(x => x.ApiKeySecret)
            .NotEmpty()
            .When(x => !string.IsNullOrEmpty(x.ApiKeySid))
            .WithMessage("ApiKeySecret must be set when ApiKeySid is specified.");

        RuleFor(x => x.MessagingServiceSid)
            .Matches(MessagingServiceSidRegex)
            .When(x => !string.IsNullOrEmpty(x.MessagingServiceSid))
            .WithMessage("MessagingServiceSid must start with 'MG' followed by 32 hex characters.");

        RuleFor(x => x.From)
            .NotEmpty()
            .When(x => string.IsNullOrEmpty(x.MessagingServiceSid))
            .WithMessage("Set either From or MessagingServiceSid.");

        RuleFor(x => x.From)
            .Must(from => E164NumberRegex.IsMatch(from!) || AlphanumericSenderRegex.IsMatch(from!))
            .When(x => !string.IsNullOrEmpty(x.From))
            .WithMessage(
                "From must be an E.164 phone number or an alphanumeric sender ID of 1–11 ASCII letters, digits, and internal spaces containing at least one letter."
            );

        RuleFor(x => x.Region).NotEmpty().When(x => x.Region is not null);
        RuleFor(x => x.Edge).NotEmpty().When(x => x.Edge is not null);

        RuleFor(x => x.StatusCallbackUrl)
            .HttpsOnlyUrl()
            .Must(url =>
                Uri.TryCreate(url, UriKind.Absolute, out var uri)
                && string.IsNullOrEmpty(uri.UserInfo)
                && string.IsNullOrEmpty(uri.Fragment)
            )
            .When(x => x.StatusCallbackUrl is not null)
            .WithMessage("StatusCallbackUrl must be an absolute https URL without user info or a fragment.");

        RuleFor(x => x.StatusCallbackMessageIdQueryParameter)
            .NotEmpty()
            .When(x => x.StatusCallbackMessageIdQueryParameter is not null);

        RuleFor(x => x.StatusCallbackMessageIdQueryParameter)
            .Must((options, _) => !string.IsNullOrWhiteSpace(options.StatusCallbackUrl))
            .When(x => !string.IsNullOrWhiteSpace(x.StatusCallbackMessageIdQueryParameter))
            .WithMessage("StatusCallbackUrl must be set when StatusCallbackMessageIdQueryParameter is specified.");

        RuleFor(x => x.ContentRetention).IsInEnum().When(x => x.ContentRetention.HasValue);
        RuleFor(x => x.AddressRetention).IsInEnum().When(x => x.AddressRetention.HasValue);

        RuleFor(x => x.ValidityPeriod)
            .Must(v =>
                v is { } period
                && period >= TwilioSmsOptions.MinValidityPeriod
                && period <= TwilioSmsOptions.MaxValidityPeriod
                && period.Ticks % TimeSpan.TicksPerSecond == 0
            )
            .When(x => x.ValidityPeriod.HasValue)
            .WithMessage("ValidityPeriod must be a whole number of seconds between 1 second and 10 hours (36,000 s).");

        RuleFor(x => x.ShortenUrls)
            .Must((options, _) => !string.IsNullOrWhiteSpace(options.MessagingServiceSid))
            .When(x => x.ShortenUrls == true)
            .WithMessage("MessagingServiceSid must be set when ShortenUrls is enabled.");
    }

    [GeneratedRegex(
        "^SK[0-9a-fA-F]{32}$",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: RegexPatterns.MatchTimeoutMilliseconds
    )]
    private static partial Regex ApiKeySidRegex { get; }

    [GeneratedRegex(
        "^MG[0-9a-fA-F]{32}$",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: RegexPatterns.MatchTimeoutMilliseconds
    )]
    private static partial Regex MessagingServiceSidRegex { get; }

    [GeneratedRegex(
        @"^\+[1-9][0-9]{7,14}$",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: RegexPatterns.MatchTimeoutMilliseconds
    )]
    private static partial Regex E164NumberRegex { get; }

    // At least one ASCII letter; 1–11 characters of ASCII letters, digits, and internal spaces.
    [GeneratedRegex(
        "^(?=.*[A-Za-z])[A-Za-z0-9](?:[A-Za-z0-9 ]{0,9}[A-Za-z0-9])?$",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: RegexPatterns.MatchTimeoutMilliseconds
    )]
    private static partial Regex AlphanumericSenderRegex { get; }
}
