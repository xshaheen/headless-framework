// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Cloudflare;

/// <summary>The span tags <c>UseCloudflareProxy()</c> and <c>AddCloudflareInstrumentation()</c> write.</summary>
[PublicAPI]
public static class CloudflareTelemetry
{
    /// <summary>The Cloudflare Ray ID of a verified request, without its data-center suffix.</summary>
    public const string RayIdTag = "headless.cloudflare.ray_id";

    /// <summary>The IATA code of the Cloudflare data center that served a verified request, such as <c>CDG</c>.</summary>
    public const string ColoTag = "headless.cloudflare.colo";
}
