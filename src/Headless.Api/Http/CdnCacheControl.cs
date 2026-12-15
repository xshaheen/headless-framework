// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Api;

/// <summary>Writes the RFC 9213 <c>CDN-Cache-Control</c> header.</summary>
internal static class CdnCacheControl
{
    public static CacheControlHeaderWriter<ICdnCacheControlMetadata> Writer { get; } =
        new(CdnCacheControlOptions.HeaderName, static metadata => metadata.Options);
}

/// <summary>Carries the <c>CDN-Cache-Control</c> directives an endpoint asks for.</summary>
internal interface ICdnCacheControlMetadata
{
    CdnCacheControlOptions Options { get; }
}

/// <summary>The metadata <c>WithCdnCacheControl()</c> and <c>WithNoCdnCache()</c> add to an endpoint.</summary>
internal sealed class CdnCacheControlMetadata(CdnCacheControlOptions options) : ICdnCacheControlMetadata
{
    public CdnCacheControlOptions Options { get; } = options;
}
