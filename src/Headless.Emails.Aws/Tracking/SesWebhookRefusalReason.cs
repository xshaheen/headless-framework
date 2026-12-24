// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Emails.Aws.Tracking;

/// <summary>Why a body was refused.</summary>
[PublicAPI]
public enum SesWebhookRefusalReason
{
    /// <summary>The body is not a complete Amazon SNS message. Raw message delivery on the subscription causes this.</summary>
    MalformedMessage = 0,

    /// <summary>The message names a topic that <see cref="SesWebhookOptions.TopicArns"/> does not list.</summary>
    UnknownTopic = 1,

    /// <summary>
    /// The message's <c>SignatureVersion</c> is not accepted. Version 1 is refused unless
    /// <see cref="SesWebhookOptions.AllowSignatureVersion1"/> is set.
    /// </summary>
    UnsupportedSignatureVersion = 2,

    /// <summary>The certificate URL does not lead to the Amazon SNS endpoint of the topic's region.</summary>
    UntrustedCertificateUrl = 3,

    /// <summary>The subscribe URL does not lead to the Amazon SNS endpoint of the topic's region.</summary>
    UntrustedSubscribeUrl = 4,

    /// <summary>The signature does not match the message.</summary>
    InvalidSignature = 5,
}
