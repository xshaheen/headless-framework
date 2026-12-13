// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Captcha.Internal;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Headless.Captcha;

/// <summary>
/// Verifies a CAPTCHA token before the decorated MVC controller or action binds its model, and refuses the request
/// with a localized <c>ProblemDetails</c> when the token is missing (<c>400</c>
/// <see cref="CaptchaErrors.Codes.CaptchaRequired"/>), fails (<c>400</c> <see cref="CaptchaErrors.Codes.InvalidCaptcha"/>),
/// or cannot be checked because the provider is down (<c>503</c> <see cref="CaptchaErrors.Codes.CaptchaUnavailable"/>).
/// </summary>
/// <remarks>
/// <para>
/// It runs as a resource filter, so it refuses a request before MVC reads the body. Minimal API endpoints and route
/// groups use <c>RequireCaptcha()</c> instead: this attribute on a Minimal API handler is not enforced.
/// </para>
/// <para>
/// The token is read from <see cref="CaptchaAspNetCoreOptions.HeaderName"/> first, then from the
/// <see cref="CaptchaAspNetCoreOptions.FormFieldNames"/> of a form body. Every requirement on an action applies: the
/// controller's, the action's, and a <c>MapControllers().RequireCaptcha()</c> convention's, each with its own
/// <see cref="ExpectedAction"/>, while each provider still sees the token once. <see cref="SkipCaptchaAttribute"/>
/// anywhere on the action or controller turns the check off.
/// </para>
/// </remarks>
[PublicAPI]
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = true, AllowMultiple = false)]
public sealed class RequireCaptchaAttribute : Attribute, IFilterFactory
{
    /// <summary>
    /// The action the token must carry, compared with <see cref="CaptchaVerifyResult.Action"/> case-sensitively. A token
    /// for another action is refused with <see cref="CaptchaErrors.Codes.InvalidCaptcha"/>. Defaults to
    /// <see langword="null"/>: the action is not checked here.
    /// </summary>
    public string? ExpectedAction { get; set; }

    /// <summary>
    /// The named provider to verify against, resolved through <see cref="ICaptchaProvider.GetVerifier"/>. Defaults to
    /// <see langword="null"/>: <see cref="CaptchaAspNetCoreOptions.DefaultProviderName"/>, or the default
    /// <see cref="ICaptchaVerifier"/> when that is unset too.
    /// </summary>
    public string? ProviderName { get; set; }

    /// <inheritdoc />
    bool IFilterFactory.IsReusable => true;

    /// <inheritdoc />
    IFilterMetadata IFilterFactory.CreateInstance(IServiceProvider serviceProvider)
    {
        return CaptchaResourceFilter.Instance;
    }
}
