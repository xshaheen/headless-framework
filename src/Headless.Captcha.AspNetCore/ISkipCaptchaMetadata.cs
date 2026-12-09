// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Captcha;

/// <summary>
/// Endpoint metadata that turns CAPTCHA verification off for an endpoint, whatever <c>RequireCaptcha()</c> or
/// <see cref="RequireCaptchaAttribute"/> its route group, controller, or the endpoint itself declares.
/// <see cref="SkipCaptchaAttribute"/> and <c>SkipCaptcha()</c> add it; implement it on your own attribute to get the
/// same effect.
/// </summary>
[PublicAPI]
public interface ISkipCaptchaMetadata;
