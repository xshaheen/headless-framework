// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Emails.Aws.Tracking;

/// <summary>The outcome of <see cref="SesWebhookVerifier.VerifyAsync"/>.</summary>
[PublicAPI]
public sealed class SesWebhookVerificationResult
{
    internal static readonly SesWebhookVerificationResult CertificateUnavailable = new()
    {
        Status = SesWebhookStatus.CertificateUnavailable,
    };

    private SesWebhookVerificationResult() { }

    /// <summary>Gets what was decided about the body.</summary>
    public SesWebhookStatus Status { get; private init; }

    /// <summary>
    /// Gets why the body was refused, or <see langword="null"/> when <see cref="Status"/> is not
    /// <see cref="SesWebhookStatus.Refused"/>. Log it; do not send it to the caller.
    /// </summary>
    public SesWebhookRefusalReason? RefusalReason { get; private init; }

    /// <summary>Gets the authentic message, or <see langword="null"/> unless <see cref="IsVerified"/>.</summary>
    public SesWebhookMessage? Message { get; private init; }

    /// <summary>Gets whether the message is authentic and comes from a configured topic.</summary>
    [MemberNotNullWhen(true, nameof(Message))]
    public bool IsVerified => Message is not null;

    internal static SesWebhookVerificationResult Refused(SesWebhookRefusalReason reason)
    {
        return new() { Status = SesWebhookStatus.Refused, RefusalReason = reason };
    }

    internal static SesWebhookVerificationResult Verified(SesWebhookMessage message)
    {
        return new() { Status = SesWebhookStatus.Verified, Message = message };
    }
}
