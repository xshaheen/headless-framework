// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Captcha;

/// <summary>
/// Stable machine-readable error codes the CAPTCHA filters write to the <c>error.code</c> of their
/// <c>ProblemDetails</c> responses. Branch on these constants, never on the description, which is localized.
/// </summary>
[PublicAPI]
public static class CaptchaErrorCodes
{
    /// <summary>The request carried no CAPTCHA token in the configured header or form fields. Maps to 400.</summary>
    [ErrorCodeStatus(400)]
    public const string CaptchaRequired = "g:captcha_required";

    /// <summary>
    /// The token failed verification, did not match the expected action, was longer than the configured limit, or
    /// arrived in a form body that could not be read. Maps to 400.
    /// </summary>
    [ErrorCodeStatus(400)]
    public const string InvalidCaptcha = "g:invalid_captcha";

    /// <summary>The CAPTCHA provider could not answer, so the request was refused. Maps to 503.</summary>
    [ErrorCodeStatus(503)]
    public const string CaptchaUnavailable = "g:captcha_unavailable";
}
