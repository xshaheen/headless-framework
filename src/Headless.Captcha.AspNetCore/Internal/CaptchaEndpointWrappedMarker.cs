// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Captcha.Internal;

/// <summary>Marks an endpoint whose delegate already runs the CAPTCHA check, so a group and an endpoint wrap once.</summary>
internal sealed class CaptchaEndpointWrappedMarker
{
    public static readonly CaptchaEndpointWrappedMarker Instance = new();

    private CaptchaEndpointWrappedMarker() { }
}
