// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Cloudflare;

/// <summary>A URL to purge together with the request headers its cache key uses.</summary>
[PublicAPI]
public sealed record CloudflarePurgeFile
{
    /// <summary>Gets the absolute <c>http</c> or <c>https</c> URL to purge.</summary>
    public required string Url { get; init; }

    /// <summary>
    /// Gets the request headers that select the cached variant to purge, such as <c>CF-Device-Type: mobile</c> or
    /// <c>Accept-Language: ar</c>, or <see langword="null"/> to purge the variant cached without them.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Headers { get; init; }
}
