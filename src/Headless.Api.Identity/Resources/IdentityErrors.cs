// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Humanizer;

namespace Headless.Api.Identity;

// Wrappers over the generated catalog for the request limits: clients read the time spans as params while the
// description shows them humanized.
public static partial class IdentityErrors
{
    public static partial class Auth
    {
        /// <summary>
        /// Returns the error for too many forgot-password requests in <paramref name="period"/>
        /// (<c>auth:request_forget_password_attempts_exceeded</c>).
        /// </summary>
        public static RateLimitedError RequestForgetPasswordAttemptsExceeded(TimeSpan period, int maxAttempts) =>
            _RequestForgetPasswordAttemptsExceeded(
                period.Humanize(),
                period,
                maxAttempts,
                retryAfter: period,
                formatCulture: CultureInfo.InvariantCulture
            );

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
                timeUntilNextRequest,
                timeToCooldown,
                retryAfter: timeUntilNextRequest,
                formatCulture: CultureInfo.InvariantCulture
            );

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
                timeUntilNextRequest,
                timeToCooldown,
                retryAfter: timeUntilNextRequest,
                formatCulture: CultureInfo.InvariantCulture
            );

        /// <summary>
        /// Returns the error for too many verify-email requests in <paramref name="period"/>
        /// (<c>auth:request_verify_email_attempts_exceeded</c>).
        /// </summary>
        public static RateLimitedError RequestVerifyEmailAttemptsExceeded(TimeSpan period, int maxAttempts) =>
            _RequestVerifyEmailAttemptsExceeded(
                maxAttempts,
                period.Humanize(),
                period,
                retryAfter: period,
                formatCulture: CultureInfo.InvariantCulture
            );
    }
}
