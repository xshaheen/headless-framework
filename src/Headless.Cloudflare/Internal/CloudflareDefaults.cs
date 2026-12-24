// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Cloudflare;

internal static class CloudflareDefaults
{
    internal const string ApiBaseUrl = "https://api.cloudflare.com/client/v4/";

    /// <summary>The named <see cref="HttpClient"/> that fetches the IP ranges.</summary>
    internal const string IpRangesHttpClientName = "Headless.Cloudflare.IpRanges";

    /// <summary>The named options and <see cref="HttpClient"/> of the default (unkeyed) cache purger.</summary>
    internal const string DefaultCachePurgeSlot = "Headless.Cloudflare.CachePurge";

    /// <summary>
    /// The largest response body read from Cloudflare's API. The IP list with the JD Cloud ranges is about 5 KB and a
    /// purge response is under 1 KB, so this only stops an endpoint that streams without end.
    /// </summary>
    internal const long MaxResponseBytes = 512 * 1024;

    /// <summary>Returns the named options and <see cref="HttpClient"/> of the named zone <paramref name="name"/>.</summary>
    internal static string NamedCachePurgeSlot(string name) => DefaultCachePurgeSlot + ":" + name;

    /// <summary>
    /// Returns <paramref name="url"/> as a base address that ends in <c>/</c>: without it, a relative path such as
    /// <c>ips</c> replaces the last segment (<c>v4</c>) instead of going under it.
    /// </summary>
    internal static Uri BaseAddress(string url) =>
        new(url.EndsWith('/', StringComparison.Ordinal) ? url : url + "/", UriKind.Absolute);
}
