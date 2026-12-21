// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>
/// Standard RFC 8176 and framework authentication method reference (<c>amr</c>) identifiers.
/// </summary>
[PublicAPI]
public static class AuthenticationMethodNames
{
    /// <summary>Password authentication (<c>pwd</c>).</summary>
    public const string Password = "pwd";

    /// <summary>One-time passcode delivered out-of-band (<c>otp</c>).</summary>
    public const string OneTimePasscode = "otp";

    /// <summary>Time-based one-time password authenticator app (<c>totp</c>).</summary>
    public const string Totp = "totp";

    /// <summary>Single-use MFA recovery code (<c>recovery_code</c>).</summary>
    public const string RecoveryCode = "recovery_code";

    /// <summary>Magic-link single-use token delivered out-of-band (<c>link</c>).</summary>
    public const string MagicLink = "link";

    /// <summary>Hardware-secured proof-of-possession key (<c>hwk</c>).</summary>
    public const string HardwareKey = "hwk";

    /// <summary>Software-secured proof-of-possession key (<c>swk</c>).</summary>
    public const string SoftwareKey = "swk";

    /// <summary>FIDO2 / WebAuthn passkey authentication (<c>fido</c>).</summary>
    public const string Fido = "fido";

    /// <summary>Multiple-channel / multi-factor authentication (<c>mfa</c>).</summary>
    public const string MultiFactor = "mfa";

    /// <summary>SMS confirmation (<c>sms</c>).</summary>
    public const string Sms = "sms";

    /// <summary>Email confirmation (<c>email</c>).</summary>
    public const string Email = "email";

    /// <summary>External identity provider (<c>ext</c>).</summary>
    public const string External = "ext";
}
