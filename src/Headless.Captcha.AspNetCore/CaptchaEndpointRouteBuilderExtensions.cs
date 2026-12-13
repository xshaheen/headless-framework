// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Captcha.Internal;
using Headless.Checks;
using Microsoft.AspNetCore.Builder;

namespace Headless.Captcha;

/// <summary>Adds CAPTCHA verification to Minimal API endpoints, route groups, and controller conventions.</summary>
[PublicAPI]
public static class CaptchaEndpointRouteBuilderExtensions
{
    extension<TBuilder>(TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        /// <summary>
        /// Verifies a CAPTCHA token before the endpoint binds its parameters, and refuses the request with a localized
        /// <c>ProblemDetails</c> when the token is missing (<c>400</c> <see cref="CaptchaErrors.Codes.CaptchaRequired"/>),
        /// fails (<c>400</c> <see cref="CaptchaErrors.Codes.InvalidCaptcha"/>), or cannot be checked because the provider
        /// is down (<c>503</c> <see cref="CaptchaErrors.Codes.CaptchaUnavailable"/>).
        /// </summary>
        /// <param name="action">
        /// The action the token must carry, compared with <see cref="CaptchaVerifyResult.Action"/> case-sensitively.
        /// <see langword="null"/> leaves the action unchecked.
        /// </param>
        /// <param name="providerName">
        /// The named provider to verify against. <see langword="null"/> uses
        /// <see cref="CaptchaAspNetCoreOptions.DefaultProviderName"/>, or the default <see cref="ICaptchaVerifier"/>.
        /// </param>
        /// <returns>The same builder for chaining.</returns>
        /// <remarks>
        /// On a route group it covers every endpoint in the group. Every requirement on an endpoint applies: inside a
        /// <c>RequireCaptcha()</c> group, an endpoint's <c>RequireCaptcha("login")</c> adds the action check, and each
        /// provider still sees the token once. <c>SkipCaptcha()</c> on the endpoint or the group turns the check off in
        /// any order. On <c>MapControllers()</c> it applies to every action, together with any
        /// <see cref="RequireCaptchaAttribute"/>.
        /// </remarks>
        public TBuilder RequireCaptcha(string? action = null, string? providerName = null)
        {
            Argument.IsNotNull(builder);

            builder.WithMetadata(new RequireCaptchaAttribute { ExpectedAction = action, ProviderName = providerName });
            builder.Finally(CaptchaEndpointDelegateWrapper.Apply);

            return builder;
        }

        /// <summary>
        /// Turns CAPTCHA verification off for the endpoint or every endpoint in the group, whatever
        /// <c>RequireCaptcha</c> its group or the endpoint declares.
        /// </summary>
        /// <returns>The same builder for chaining.</returns>
        public TBuilder SkipCaptcha()
        {
            Argument.IsNotNull(builder);

            builder.WithMetadata(new SkipCaptchaAttribute());

            return builder;
        }
    }
}
