// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Api;

/// <summary>
/// The <c>IApplicationBuilder.Properties</c> keys Headless pipeline steps set, so a later step can check the order the
/// application added them in.
/// </summary>
[PublicAPI]
public static class HeadlessApiPipelineKeys
{
    /// <summary>Set to <see langword="true"/> once <c>UseHeadless()</c> has added the framework's edge middleware.</summary>
    public const string DefaultsApplied = "Headless.Api.Defaults.Applied";

    /// <summary>
    /// Set to <see langword="true"/> once <c>UseCloudflareProxy()</c> has added the Cloudflare proxy middleware, which
    /// takes the place of <c>UseHeadless()</c>'s forwarded-headers step.
    /// </summary>
    public const string CloudflareProxyApplied = "Headless.Cloudflare.Proxy.Applied";
}
