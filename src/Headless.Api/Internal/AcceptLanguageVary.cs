// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Builder;
using Microsoft.Net.Http.Headers;

namespace Headless.Api;

/// <summary>Makes every response of an endpoint vary by the request's <c>Accept-Language</c> header.</summary>
internal static class AcceptLanguageVary
{
    /// <summary>Wraps <paramref name="endpoint"/>'s request delegate so each response lists <c>Accept-Language</c> in <c>Vary</c>.</summary>
    public static void Apply(EndpointBuilder endpoint)
    {
        // The convention on a group and on the endpoint, and the endpoint's [VaryByAcceptLanguage], may all mark one
        // endpoint; it is wrapped once.
        if (
            endpoint.Metadata.Contains(AppliedMarker.Instance)
            || EnvironmentRestriction.IsUnavailable(endpoint)
            || endpoint.RequestDelegate is not { } next
        )
        {
            return;
        }

        endpoint.Metadata.Add(AppliedMarker.Instance);
        endpoint.RequestDelegate = context =>
        {
            // Up front for response and output caching, which read Vary on the first body write, before any
            // OnStarting callback; again on starting for a handler that assigned Vary outright.
            ResponseVary.Append(context.Response, HeaderNames.AcceptLanguage);
            ResponseVary.AppendOnStarting(context.Response, HeaderNames.AcceptLanguage);
            return next(context);
        };
    }

    private sealed class AppliedMarker
    {
        public static readonly AppliedMarker Instance = new();
    }
}
