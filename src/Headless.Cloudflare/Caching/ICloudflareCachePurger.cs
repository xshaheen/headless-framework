// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Cloudflare;

/// <summary>Purges cached content from one Cloudflare zone through the <c>purge_cache</c> API.</summary>
/// <remarks>
/// <para>
/// Every method checks its whole input before the first request: an invalid entry throws
/// <see cref="ArgumentException"/> and nothing is purged. Duplicates are dropped, an empty input sends no request,
/// and the rest is sent in requests of at most 30 entries, one after another.
/// </para>
/// <para>
/// A request rejected by Cloudflare throws <see cref="CloudflareApiException"/> and stops the call;
/// <see cref="CloudflareApiException.CompletedBatchCount"/> tells how many requests Cloudflare accepted first.
/// Transport, timeout, or circuit-breaker failures surface from the HTTP client pipeline (for example
/// <see cref="HttpRequestException"/>) and also stop any remaining batches.
/// </para>
/// </remarks>
[PublicAPI]
public interface ICloudflareCachePurger
{
    /// <summary>Purges the cached copies of absolute <c>http</c> or <c>https</c> URLs.</summary>
    /// <param name="urls">The URLs to purge, such as <c>https://www.example.com/app.css</c>.</param>
    /// <param name="cancellationToken">The token to cancel the call between requests.</param>
    /// <returns>A task that completes when Cloudflare accepted every request.</returns>
    /// <exception cref="ArgumentException">An entry is not an absolute <c>http</c> or <c>https</c> URL.</exception>
    /// <exception cref="CloudflareApiException">Cloudflare rejected a request.</exception>
    Task PurgeUrlsAsync(IEnumerable<string> urls, CancellationToken cancellationToken = default);

    /// <summary>
    /// Purges cached copies of URLs whose cache key includes request headers, such as a device type or language
    /// variant.
    /// </summary>
    /// <param name="files">The URLs to purge, each with the request headers its cache key uses.</param>
    /// <param name="cancellationToken">The token to cancel the call between requests.</param>
    /// <returns>A task that completes when Cloudflare accepted every request.</returns>
    /// <exception cref="ArgumentException">An entry's URL is not an absolute <c>http</c> or <c>https</c> URL.</exception>
    /// <exception cref="CloudflareApiException">Cloudflare rejected a request.</exception>
    Task PurgeFilesAsync(IEnumerable<CloudflarePurgeFile> files, CancellationToken cancellationToken = default);

    /// <summary>Purges every cached response that carried one of the cache tags in its <c>Cache-Tag</c> header.</summary>
    /// <param name="tags">The cache tags to purge.</param>
    /// <param name="cancellationToken">The token to cancel the call between requests.</param>
    /// <returns>A task that completes when Cloudflare accepted every request.</returns>
    /// <exception cref="ArgumentException">An entry is blank, holds a comma, or is longer than 1024 characters.</exception>
    /// <exception cref="CloudflareApiException">Cloudflare rejected a request.</exception>
    Task PurgeTagsAsync(IEnumerable<string> tags, CancellationToken cancellationToken = default);

    /// <summary>Purges every cached URL under a host and path prefix.</summary>
    /// <param name="prefixes">
    /// The prefixes to purge, written as host and path without a scheme, such as <c>www.example.com/assets</c>.
    /// </param>
    /// <param name="cancellationToken">The token to cancel the call between requests.</param>
    /// <returns>A task that completes when Cloudflare accepted every request.</returns>
    /// <exception cref="ArgumentException">
    /// An entry is blank, starts with <c>/</c>, or holds a scheme, white space, a query, or a fragment.
    /// </exception>
    /// <exception cref="CloudflareApiException">Cloudflare rejected a request.</exception>
    Task PurgePrefixesAsync(IEnumerable<string> prefixes, CancellationToken cancellationToken = default);

    /// <summary>Purges every cached URL of a host name.</summary>
    /// <param name="hosts">The host names to purge, such as <c>images.example.com</c>.</param>
    /// <param name="cancellationToken">The token to cancel the call between requests.</param>
    /// <returns>A task that completes when Cloudflare accepted every request.</returns>
    /// <exception cref="ArgumentException">An entry is not a DNS host name.</exception>
    /// <exception cref="CloudflareApiException">Cloudflare rejected a request.</exception>
    Task PurgeHostsAsync(IEnumerable<string> hosts, CancellationToken cancellationToken = default);

    /// <summary>Purges everything the zone has cached.</summary>
    /// <remarks>Every visitor then misses the cache until it refills, so the origin takes the full load.</remarks>
    /// <param name="cancellationToken">The token to cancel the call.</param>
    /// <returns>A task that completes when Cloudflare accepted the request.</returns>
    /// <exception cref="CloudflareApiException">Cloudflare rejected the request.</exception>
    Task PurgeEverythingAsync(CancellationToken cancellationToken = default);
}
