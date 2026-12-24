// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Captcha;

/// <summary>
/// Turns CAPTCHA verification off for the decorated controller or action, even when its controller or a
/// <c>MapControllers().RequireCaptcha()</c> convention requires it. Minimal API endpoints use <c>SkipCaptcha()</c>.
/// </summary>
/// <remarks>
/// The skip wins wherever it is declared, in any order: an action marked <c>[SkipCaptcha]</c> inside a
/// <c>[RequireCaptcha]</c> controller is not verified, and neither is an action marked <c>[RequireCaptcha]</c> inside a
/// <c>[SkipCaptcha]</c> controller.
/// </remarks>
[PublicAPI]
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = true, AllowMultiple = false)]
public sealed class SkipCaptchaAttribute : Attribute, ISkipCaptchaMetadata;
