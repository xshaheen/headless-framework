// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Headless.Captcha.Internal;

/// <summary>
/// Wraps a Minimal API endpoint's request delegate so the CAPTCHA check runs before the endpoint binds its
/// parameters. An endpoint filter would run after binding, so a malformed body would answer 400 before the check.
/// </summary>
internal static class CaptchaEndpointDelegateWrapper
{
    public static void Apply(EndpointBuilder builder)
    {
        var metadata = builder.Metadata;

        if (builder.RequestDelegate is null || metadata.OfType<CaptchaEndpointWrappedMarker>().Any())
        {
            return;
        }

        if (metadata.OfType<ISkipCaptchaMetadata>().Any())
        {
            return;
        }

        // Every requirement applies: a group's and its endpoint's, or a controller convention's and an attribute's.
        var requirements = metadata.OfType<RequireCaptchaAttribute>().ToArray();

        if (requirements.Length == 0)
        {
            return;
        }

        var next = builder.RequestDelegate;

        builder.RequestDelegate = async context =>
        {
            var rejection = await CaptchaRequestGuard.CheckAsync(context, requirements).ConfigureAwait(false);

            if (rejection is not null)
            {
                await CaptchaProblemDetailsWriter.WriteAsync(context, rejection).ConfigureAwait(false);
                return;
            }

            await next(context).ConfigureAwait(false);
        };

        metadata.Add(CaptchaEndpointWrappedMarker.Instance);
    }
}
