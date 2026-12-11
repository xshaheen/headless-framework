// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Api.Identity.Resources;

/// <summary>
/// Compile-time constants for identity-related <c>errors[].code</c> values in ProblemDetails responses.
/// All codes follow the <c>prefix:snake_case</c> shape (<c>auth:</c> for auth/role/password errors,
/// <c>user:</c> for user-entity errors).
/// </summary>
/// <remarks>
/// The framework answers with 409 when an application returns or throws these as a conflict, which is how
/// <see cref="IdentityResultExtensions.ToResult"/> failures surface unless the application maps them to another status.
/// The request-limit codes (the <c>*_attempts_exceeded</c> and <c>*_cooldown</c> codes) are the exception: they travel
/// in a <see cref="TooManyRequestsException"/>, which the framework answers with 429 and a <c>Retry-After</c> header.
/// </remarks>
[PublicAPI]
public static class IdentityErrorCodes
{
    /// <summary>Authentication, token, role, and sign-in failure codes.</summary>
    public static class Auth
    {
        [ErrorCodeStatus(409)]
        public const string AlreadyInRole = "auth:already_in_role";

        [ErrorCodeStatus(409)]
        public const string DuplicateRoleName = "auth:duplicate_role_name";

        [ErrorCodeStatus(409)]
        public const string InvalidLoginIdentifier = "auth:invalid_login_identifier";

        [ErrorCodeStatus(409)]
        public const string InvalidToken = "auth:invalid_token";

        [ErrorCodeStatus(409)]
        public const string InvalidUserName = "auth:invalid_username";

        [ErrorCodeStatus(409)]
        public const string InvalidEmail = "auth:invalid_email";

        [ErrorCodeStatus(409)]
        public const string InvalidRole = "auth:invalid_role";

        [ErrorCodeStatus(409)]
        public const string NotInRole = "auth:not_in_role";

        [ErrorCodeStatus(409)]
        public const string RecoveryCodeRedemptionFailed = "auth:recovery_code_redemption_failed";

        [ErrorCodeStatus(409)]
        public const string UserAlreadyHasPassword = "auth:user_already_has_password";

        [ErrorCodeStatus(409)]
        public const string PasswordMismatch = "auth:password_mismatch";

        [ErrorCodeStatus(409)]
        public const string UserLockedOut = "auth:user_locked_out";

        [ErrorCodeStatus(409)]
        public const string LoginRequiresConfirmation = "auth:login_requires_confirmation";

        [ErrorCodeStatus(409)]
        public const string LoginRequiresTwoFactor = "auth:login_requires_two_factor";

        [ErrorCodeStatus(409)]
        public const string LoginFailed = "auth:login_failed";
    }

    /// <summary>User-entity level error codes (duplicates, block/unblock, identifiers).</summary>
    public static class Users
    {
        [ErrorCodeStatus(409)]
        public const string DuplicateUserName = "auth:duplicate_username";

        [ErrorCodeStatus(409)]
        public const string DuplicateEmail = "auth:duplicate_email";

        [ErrorCodeStatus(409)]
        public const string AlreadyBlocked = "user:already_blocked";

        [ErrorCodeStatus(409)]
        public const string AlreadyUnblocked = "user:already_unblocked";

        [ErrorCodeStatus(409)]
        public const string DuplicatedNationalId = "user:duplicated_national_id";

        [ErrorCodeStatus(409)]
        public const string DuplicatedPhoneNumber = "user:duplicated_phone_number";
    }

    /// <summary>Password strength and history violation codes.</summary>
    public static class Passwords
    {
        [ErrorCodeStatus(409)]
        public const string PasswordTooShort = "auth:password_too_short";

        [ErrorCodeStatus(409)]
        public const string PasswordRequiresUniqueChars = "auth:password_requires_unique_chars";

        [ErrorCodeStatus(409)]
        public const string PasswordRequiresNonAlphanumeric = "auth:password_requires_non_alphanumeric";

        [ErrorCodeStatus(409)]
        public const string PasswordRequiresDigit = "auth:password_requires_digit";

        [ErrorCodeStatus(409)]
        public const string PasswordRequiresLower = "auth:password_requires_lower";

        [ErrorCodeStatus(409)]
        public const string PasswordRequiresUpper = "auth:password_requires_upper";

        [ErrorCodeStatus(409)]
        public const string RemovePasswordRequiresAlternateLogin = "auth:remove_password_requires_alternate_login";

        [ErrorCodeStatus(409)]
        public const string UsedBeforePassword = "auth:used_before_password";

        [ErrorCodeStatus(429)]
        public const string RequestForgetPasswordAttemptsExceeded = "user:request_forget_password_attempts_exceeded";

        [ErrorCodeStatus(429)]
        public const string RequestForgetPasswordCooldown = "user:request_forget_password_cooldown";
    }

    /// <summary>Email confirmation and verification error codes.</summary>
    public static class Emails
    {
        [ErrorCodeStatus(409)]
        public const string EmailAlreadyConfirmed = "auth:email_already_confirmed";

        [ErrorCodeStatus(409)]
        public const string EmailAlreadyLinked = "auth:email_already_linked";

        [ErrorCodeStatus(409)]
        public const string ExpiredToken = "auth:expired_token";

        [ErrorCodeStatus(429)]
        public const string RequestVerifyEmailCooldown = "user:request_verify_email_cooldown";

        [ErrorCodeStatus(429)]
        public const string RequestVerifyEmailAttemptsExceeded = "user:request_verify_email_attempts_exceeded";

        [ErrorCodeStatus(409)]
        public const string EmailAlreadyLinkedToOtherUser = "user:email_already_linked_to_other_user";
    }

    /// <summary>Phone number linking error codes.</summary>
    public static class PhoneNumbers
    {
        [ErrorCodeStatus(409)]
        public const string PhoneNumberAlreadyLinked = "user:phone_number_already_linked";

        [ErrorCodeStatus(409)]
        public const string PhoneNumberAlreadyLinkedToOtherUser = "user:phone_number_already_linked_to_other_user";
    }

    /// <summary>External (OAuth/OIDC) login linking and validation error codes.</summary>
    public static class ExternalLogins
    {
        [ErrorCodeStatus(409)]
        public const string LoginNotFound = "auth:login_not_found";

        [ErrorCodeStatus(409)]
        public const string InvalidLoginToken = "auth:invalid_login_token";

        [ErrorCodeStatus(409)]
        public const string LoginTokenValidationFailed = "auth:login_token_validation_failed";

        [ErrorCodeStatus(409)]
        public const string LoginAlreadyLinked = "auth:login_already_linked";

        [ErrorCodeStatus(409)]
        public const string UserRequiresAlternateLoginOrPassword = "auth:user_requires_alternate_login_or_password";
    }

    /// <summary>Lockout management error codes.</summary>
    public static class Lockouts
    {
        [ErrorCodeStatus(409)]
        public const string LockoutNotEnabled = "auth:lockout_not_enabled";

        [ErrorCodeStatus(409)]
        public const string AlreadyUnlocked = "user:already_unlocked";
    }
}
