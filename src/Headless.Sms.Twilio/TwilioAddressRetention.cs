// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Sms.Twilio;

/// <summary>Controls whether Twilio retains or obfuscates phone numbers in its logs.</summary>
/// <remarks>
/// Mirrors Twilio's <c>AddressRetention</c> parameter. Setting <see cref="Obfuscate"/> requires the Message Redaction
/// feature on the Twilio account;
/// without it Twilio rejects the message with error <c>30030</c>, reported as
/// <see cref="SmsFailureKind.Configuration"/>.
/// </remarks>
[PublicAPI]
public enum TwilioAddressRetention
{
    /// <summary>Retain recipient and sender phone numbers according to the account's default retention policy.</summary>
    Retain = 0,

    /// <summary>Obfuscate phone numbers in Twilio's message logs.</summary>
    Obfuscate = 1,
}
