// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Emails.Aws.Tracking;

/// <summary>What <see cref="SesWebhookVerifier.VerifyAsync"/> decided about a posted body.</summary>
[PublicAPI]
public enum SesWebhookStatus
{
    /// <summary>The body is not an authentic message of a configured topic. Answer 4xx.</summary>
    Refused = 0,

    /// <summary>
    /// The signing certificate could not be read, so authenticity is unknown. Answer 5xx so Amazon SNS delivers the
    /// message again.
    /// </summary>
    CertificateUnavailable = 1,

    /// <summary>The message is authentic and comes from a configured topic.</summary>
    Verified = 2,
}
