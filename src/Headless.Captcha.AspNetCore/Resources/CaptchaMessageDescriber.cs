// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Captcha.Resources;

/// <summary>
/// Creates the CAPTCHA filters' error descriptors. Each call resolves the description under
/// <see cref="System.Globalization.CultureInfo.CurrentUICulture"/>, so call it per response.
/// </summary>
internal static class CaptchaMessageDescriber
{
    public static ErrorDescriptor CaptchaRequired()
    {
        return new(code: CaptchaErrorCodes.CaptchaRequired, description: Messages.g_captcha_required);
    }

    public static ErrorDescriptor InvalidCaptcha()
    {
        return new(code: CaptchaErrorCodes.InvalidCaptcha, description: Messages.g_invalid_captcha);
    }

    public static ErrorDescriptor CaptchaUnavailable()
    {
        return new(code: CaptchaErrorCodes.CaptchaUnavailable, description: Messages.g_captcha_unavailable);
    }
}
