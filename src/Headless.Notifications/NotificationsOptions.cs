// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;
using Headless.Fencing;
using Headless.Hosting;
using Headless.Reliability;

namespace Headless.Notifications;

/// <summary>Configuration options for the Headless notification dispatch layer.</summary>
[ConfigurationSchema(SectionPath)]
public sealed class NotificationsOptions
{
    /// <summary>
    /// The canonical configuration section path for notification options (<c>Headless:Notifications</c>).
    /// </summary>
    public const string SectionPath = "Headless:Notifications";

    /// <summary>
    /// Gets or sets how long a worker holds an active send lease across a single provider call before the
    /// abandonment sweep marks the in-flight attempt <see cref="NotificationSendStatus.Unknown"/>.
    /// Defaults to 2 minutes.
    /// </summary>
    public TimeSpan SendLeaseDuration { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Gets or sets how long an unclaimed <see cref="NotificationSendStatus.Pending"/> or
    /// <see cref="NotificationSendStatus.Retrying"/> row may stay due before the sweep marks it
    /// <see cref="NotificationSendStatus.Failed"/>, measured from <see cref="NotificationSendRecord.DueAt"/>, so a send
    /// planned for a later day is not touched before then. Defaults to 1 hour. It must exceed the longest delay before
    /// a retry that <see cref="MaxAttempts"/> allows, and a wait a provider asks for counts for at most half of it.
    /// </summary>
    public TimeSpan AbandonmentTimeout { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Gets or sets the maximum total send attempts per ledger row before a retryable failure transitions to
    /// <see cref="NotificationSendStatus.Failed"/>. Defaults to 5.
    /// </summary>
    public int MaxAttempts { get; set; } = 5;

    /// <summary>
    /// Gets or sets whether <see cref="INotificationChannelPolicy"/> runs again before each send attempt, so a send
    /// whose reason has gone since dispatch ends as <see cref="NotificationSendStatus.Denied"/>, and one that became
    /// untimely is postponed. The policy then sees one candidate channel and no metadata. Defaults to
    /// <see langword="false"/>.
    /// </summary>
    public bool RecheckPolicyBeforeSend { get; set; }

    /// <summary>
    /// Gets or sets whether a failed send stores the provider's own error text, or a thrown exception's message, as its
    /// <see cref="NotificationSendRecord.FailureError"/> and passes it to <see cref="INotificationSendObserver"/>. That
    /// text can repeat the address or phone number the provider rejected. When <see langword="false"/>, the ledger keeps
    /// a fixed summary and the provider's code. Defaults to <see langword="false"/>.
    /// </summary>
    public bool StoreProviderErrorText { get; set; }

    /// <summary>
    /// Gets or sets the maximum number of rows ended per phase of one abandonment sweep pass. Defaults to 100.
    /// </summary>
    public int SweepBatchSize { get; set; } = 100;

    /// <summary>
    /// Gets or sets whether each newly enqueued send generates a unique opaque callback token stored in
    /// <c>callback_token</c>. Defaults to <see langword="true"/>.
    /// </summary>
    public bool GenerateCallbackTokens { get; set; } = true;

    /// <summary>
    /// Gets or sets an optional absolute callback endpoint base URL (for example
    /// <c>https://api.example.com/webhooks/notifications</c>). When set together with
    /// <see cref="GenerateCallbackTokens"/>, <see cref="NotificationRenderContext.CallbackUrl"/> is populated by
    /// appending <see cref="CallbackTokenQueryParameter"/>.
    /// </summary>
    public string? CallbackBaseUrl { get; set; }

    /// <summary>
    /// Gets or sets the query parameter that carries the callback token, both in the link built from
    /// <see cref="CallbackBaseUrl"/> and in the callbacks <see cref="INotificationCallbackProcessor"/> receives.
    /// Defaults to <c>token</c>.
    /// </summary>
    public string CallbackTokenQueryParameter { get; set; } = "token";

    /// <summary>
    /// Gets or sets an optional lease holder tag recorded on claimed sends. When <see langword="null"/>, defaults
    /// to a host/process identifier.
    /// </summary>
    public string? LeaseHolder { get; set; }

    /// <summary>
    /// Gets or sets an optional fallback BCP-47 locale tag (for example <c>en-US</c> or <c>ar-EG</c>) used when
    /// neither the request, recipient, <c>IRecipientLocaleResolver</c>, nor ambient culture provides a locale.
    /// </summary>
    public string? DefaultLocale { get; set; }

    /// <summary>
    /// Gets the opt-in retention policy for terminal send-ledger rows (<see cref="NotificationSendStatus.Sent"/>,
    /// <see cref="NotificationSendStatus.Failed"/>, <see cref="NotificationSendStatus.Unknown"/>,
    /// <see cref="NotificationSendStatus.Denied"/>, and <see cref="NotificationSendStatus.Cancelled"/>). Defaults to
    /// <see cref="RetentionPolicyOptions.Window"/> = <see langword="null"/> (disabled; ledger rows are kept
    /// indefinitely). Once terminal rows are purged, their natural keys can be dispatched again and late provider
    /// webhooks return <see cref="NotificationCallbackOutcome.NotFound"/>.
    /// </summary>
    public RetentionPolicyOptions Retention { get; } = new();
}

/// <summary>Validates <see cref="NotificationsOptions"/> at host startup.</summary>
internal sealed class NotificationsOptionsValidator : AbstractValidator<NotificationsOptions>
{
    private static readonly FailurePolicyDefinition _DispatchPolicy =
        FailurePolicyDefinition.Create<NotificationDispatchFailurePolicy>();

    public NotificationsOptionsValidator()
    {
        RuleFor(x => x.SendLeaseDuration).GreaterThan(TimeSpan.Zero).LessThanOrEqualTo(TimeSpan.FromHours(1));

        RuleFor(x => x.AbandonmentTimeout)
            .GreaterThan(TimeSpan.Zero)
            .LessThanOrEqualTo(TimeSpan.FromDays(30))
            .GreaterThan(x => x.SendLeaseDuration)
            .WithMessage("AbandonmentTimeout must be greater than SendLeaseDuration.");

        RuleFor(x => x.AbandonmentTimeout)
            .Must(static (options, timeout) => timeout > _MaxDelayedRetryDelay(options.MaxAttempts))
            .When(x => x.MaxAttempts is >= 2 and <= 20)
            .WithMessage(static x =>
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"AbandonmentTimeout must exceed the maximum delayed retry backoff ({_MaxDelayedRetryDelay(x.MaxAttempts)}) for MaxAttempts = {x.MaxAttempts}."
                )
            );

        RuleFor(x => x.MaxAttempts).InclusiveBetween(1, 20);

        RuleFor(x => x.SweepBatchSize).InclusiveBetween(1, 1000);

        // Checked without CallbackBaseUrl too: the callback processor reads the token under this name either way.
        RuleFor(x => x.CallbackTokenQueryParameter).NotEmpty().MaximumLength(64);

        RuleFor(x => x.CallbackBaseUrl)
            .Must(static url =>
                Uri.TryCreate(url, UriKind.Absolute, out var uri)
                && (
                    string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                )
                && string.IsNullOrEmpty(uri.UserInfo)
                && string.IsNullOrEmpty(uri.Fragment)
            )
            .When(x => x.CallbackBaseUrl is not null)
            .WithMessage("CallbackBaseUrl must be an absolute HTTP or HTTPS URI without user info or a fragment.");

        RuleFor(x => x.LeaseHolder)
            .NotEmpty()
            .MaximumLength(FencingFieldLimits.HolderMaxLength)
            .Must(static holder =>
                NotificationRequestResolver.IsValidPortableKey(holder, FencingFieldLimits.HolderMaxLength)
            )
            .When(x => x.LeaseHolder is not null)
            .WithMessage(
                "LeaseHolder must be a non-empty portable key without NUL, unpaired surrogates, or surrounding whitespace."
            );

        RuleFor(x => x.DefaultLocale)
            .MaximumLength(NotificationFieldLimits.LocaleMaxLength)
            .Must(static locale => CultureHelper.IsValidCultureCode(locale))
            .When(x => x.DefaultLocale is not null)
            .WithMessage("DefaultLocale must be a valid BCP-47 culture code.");

        RuleFor(x => x.Retention).NotNull().SetValidator(new RetentionPolicyOptionsValidator());
    }

    private static TimeSpan _MaxDelayedRetryDelay(int maxAttempts)
    {
        // A provider's wait skips the immediate retry, so every attempt after the first can be a delayed one.
        var delayedRetries = maxAttempts - 1;
        if (delayedRetries <= 0)
        {
            return TimeSpan.Zero;
        }

        var baseDelay = _DispatchPolicy.GetDelayedRetryBaseDelay(delayedRetries);
        var jitteredTicks = (long)Math.Ceiling(baseDelay.Ticks * (1.0 + FailurePolicyDefinition.JitterFraction));
        return TimeSpan.FromTicks(Math.Min(jitteredTicks, _DispatchPolicy.DelayedMaxDelay.Ticks));
    }
}

/// <summary>Storage options shared by relational notification ledger providers.</summary>
public sealed class NotificationsStorageOptions
{
    /// <summary>Gets or sets the relational schema name holding the send ledger table. Defaults to <see cref="HeadlessStorageDefaults.Schema"/>.</summary>
    public string Schema { get; set; } = HeadlessStorageDefaults.Schema;
}
