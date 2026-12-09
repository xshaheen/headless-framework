// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Captcha.Internal;

internal readonly record struct CaptchaToken(CaptchaTokenStatus Status, string? Value)
{
    public static CaptchaToken Missing => new(CaptchaTokenStatus.Missing, Value: null);

    public static CaptchaToken Unreadable => new(CaptchaTokenStatus.Unreadable, Value: null);

    public static CaptchaToken Found(string value) => new(CaptchaTokenStatus.Found, value);
}
