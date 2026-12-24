// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Sms.Twilio;

/// <summary>Controls whether Twilio retains or discards message body content in its logs.</summary>
/// <remarks>
/// Mirrors Twilio's <c>ContentRetention</c> parameter. Setting <see cref="Discard"/> requires the Message Redaction
/// feature on the Twilio account;
/// without it Twilio rejects the message with error <c>30029</c>, reported as
/// <see cref="SmsFailureKind.Configuration"/>.
/// </remarks>
[PublicAPI]
public enum TwilioContentRetention
{
    /// <summary>Retain message body content according to the account's default retention policy.</summary>
    Retain = 0,

    /// <summary>Discard message body content from Twilio's message logs.</summary>
    Discard = 1,
}
