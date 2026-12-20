// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Well-known purpose strings that bind a challenge to a single flow.</summary>
[PublicAPI]
public static class ChallengePurpose
{
    public const string SignInOtp = "sign_in_otp";
    public const string SignInMagicLink = "sign_in_magic_link";
    public const string Invitation = "invitation";
    public const string EmailVerification = "email_verification";
    public const string PhoneVerification = "phone_verification";
    public const string PasswordReset = "password_reset";
    public const string StepUpOtp = "step_up_otp";
    public const string TotpReplay = "totp_replay";
}
