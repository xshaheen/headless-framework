// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Humanizer;

namespace Headless.Api.Identity;

// Typed wrappers over the generated catalog. Each one keeps the Error.Params names and values clients
// already read: PascalCase keys, and time spans as invariant "c" text while the description shows them humanized.
public static partial class IdentityErrors
{
    public static partial class Auth
    {
        /// <summary>Returns the error for an invalid username (<c>auth:invalid_username</c>).</summary>
        public static ValidationError InvalidUsername(string userName) =>
            _InvalidUsername(userName).WithParam("UserName", userName);

        /// <summary>Returns the error for an invalid email (<c>auth:invalid_email</c>).</summary>
        public static ValidationError InvalidEmail(string email) => _InvalidEmail(email).WithParam("Email", email);

        /// <summary>Returns the error for an invalid role name (<c>auth:invalid_role</c>).</summary>
        public static ValidationError InvalidRole(string role) => _InvalidRole(role).WithParam("Name", role);

        /// <summary>Returns the error for a role name that already exists (<c>auth:duplicate_role_name</c>).</summary>
        public static ConflictError DuplicateRoleName(string role) => _DuplicateRoleName(role).WithParam("Name", role);

        /// <summary>Returns the error for a user already in the role (<c>auth:already_in_role</c>).</summary>
        public static ConflictError AlreadyInRole(string role) => _AlreadyInRole(role).WithParam("Name", role);

        /// <summary>Returns the error for a user not in the role (<c>auth:not_in_role</c>).</summary>
        public static ConflictError NotInRole(string role) => _NotInRole(role).WithParam("Name", role);

        /// <summary>Returns the error for a password shorter than <paramref name="length"/> (<c>auth:password_too_short</c>).</summary>
        public static ValidationError PasswordTooShort(int length) =>
            _PasswordTooShort(length).WithParam("MinLength", length);

        /// <summary>
        /// Returns the error for a password with fewer than <paramref name="uniqueChars"/> distinct characters
        /// (<c>auth:password_requires_unique_chars</c>).
        /// </summary>
        public static ValidationError PasswordRequiresUniqueChars(int uniqueChars) =>
            _PasswordRequiresUniqueChars(uniqueChars).WithParam("UniqueChars", uniqueChars);

        /// <summary>
        /// Returns the error for too many forgot-password requests in <paramref name="period"/>
        /// (<c>auth:request_forget_password_attempts_exceeded</c>).
        /// </summary>
        public static RateLimitedError RequestForgetPasswordAttemptsExceeded(TimeSpan period, int maxAttempts) =>
            _RequestForgetPasswordAttemptsExceeded(
                    period.Humanize(),
                    retryAfter: period,
                    formatCulture: CultureInfo.InvariantCulture
                )
                .WithParam("Period", period.ToString("c", CultureInfo.InvariantCulture))
                .WithParam("MaxAttempts", maxAttempts.ToString(CultureInfo.InvariantCulture));

        /// <summary>
        /// Returns the error for a forgot-password request inside its cooldown
        /// (<c>auth:request_forget_password_cooldown</c>).
        /// </summary>
        public static RateLimitedError RequestForgetPasswordCooldown(
            TimeSpan timeUntilNextRequest,
            TimeSpan timeToCooldown
        ) =>
            _RequestForgetPasswordCooldown(
                    timeToCooldown.Humanize(),
                    timeUntilNextRequest.Humanize(),
                    retryAfter: timeUntilNextRequest,
                    formatCulture: CultureInfo.InvariantCulture
                )
                .WithParam("TimeUntilNextRequest", timeUntilNextRequest.ToString("c", CultureInfo.InvariantCulture))
                .WithParam("TimeToCooldown", timeToCooldown.ToString("c", CultureInfo.InvariantCulture));

        /// <summary>
        /// Returns the error for a verify-email request inside its cooldown (<c>auth:request_verify_email_cooldown</c>).
        /// </summary>
        public static RateLimitedError RequestVerifyEmailCooldown(
            TimeSpan timeUntilNextRequest,
            TimeSpan timeToCooldown
        ) =>
            _RequestVerifyEmailCooldown(
                    timeToCooldown.Humanize(),
                    timeUntilNextRequest.Humanize(),
                    retryAfter: timeUntilNextRequest,
                    formatCulture: CultureInfo.InvariantCulture
                )
                .WithParam("TimeUntilNextRequest", timeUntilNextRequest.ToString("c", CultureInfo.InvariantCulture))
                .WithParam("TimeToCooldown", timeToCooldown.ToString("c", CultureInfo.InvariantCulture));

        /// <summary>
        /// Returns the error for too many verify-email requests in <paramref name="period"/>
        /// (<c>auth:request_verify_email_attempts_exceeded</c>).
        /// </summary>
        public static RateLimitedError RequestVerifyEmailAttemptsExceeded(TimeSpan period, int maxAttempts) =>
            _RequestVerifyEmailAttemptsExceeded(
                    maxAttempts,
                    period.Humanize(),
                    retryAfter: period,
                    formatCulture: CultureInfo.InvariantCulture
                )
                .WithParam("Period", period.ToString("c", CultureInfo.InvariantCulture))
                .WithParam("MaxAttempts", maxAttempts);
    }

    public static partial class User
    {
        /// <summary>Returns the error for a username that is already taken (<c>user:duplicate_username</c>).</summary>
        public static ConflictError DuplicateUsername(string userName) =>
            _DuplicateUsername(userName).WithParam("UserName", userName);

        /// <summary>Returns the error for an email that is already taken (<c>user:duplicate_email</c>).</summary>
        public static ConflictError DuplicateEmail(string email) => _DuplicateEmail(email).WithParam("Email", email);
    }
}
