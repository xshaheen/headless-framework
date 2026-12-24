// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Checks;
using Microsoft.AspNetCore.Http;

namespace Headless.Cloudflare;

/// <summary>
/// Writes the <c>Cloudflare-CDN-Cache-Control</c> and <c>Cache-Tag</c> response headers from what the request set,
/// else from the endpoint's metadata, once per response.
/// </summary>
internal static class CloudflareEdgeCache
{
    /// <summary>Cloudflare drops a <c>Cache-Tag</c> header longer than 16 KB.</summary>
    public const int MaxCacheTagHeaderLength = 16 * 1024;

    /// <summary>Marks an endpoint whose request delegate already registers the headers.</summary>
    public static readonly object EndpointMarker = new();

    public static void Register(HttpContext context) => _GetOrAddState(context);

    public static void SetOptions(HttpContext context, CdnCacheControlOptions options)
    {
        _EnsureNotStarted(context);
        _GetOrAddState(context).Options = options;
    }

    public static void AddTags(HttpContext context, IEnumerable<string> tags)
    {
        _EnsureNotStarted(context);
        var validated = ValidateTags(tags);
        var state = _GetOrAddState(context);
        var combined = new CacheTagSet(state.Tags);
        combined.AddRange(validated);

        if (combined.HeaderLength > MaxCacheTagHeaderLength)
        {
            throw new ArgumentException(
                $"The request's cache tags would exceed Cloudflare's {MaxCacheTagHeaderLength}-byte Cache-Tag limit.",
                nameof(tags)
            );
        }

        state.Tags.AddRange(validated);
    }

    /// <summary>Checks each tag Cloudflare accepts: printable ASCII with no space or comma.</summary>
    /// <exception cref="ArgumentException">A tag is empty or holds a control character, whitespace, a comma, or non-ASCII text.</exception>
    public static string[] ValidateTags(IEnumerable<string> tags)
    {
        Argument.IsNotNull(tags);
        var result = tags.ToArray();

        foreach (var tag in result)
        {
            if (string.IsNullOrEmpty(tag))
            {
                throw new ArgumentException("A cache tag must not be null or empty.", nameof(tags));
            }

            foreach (var c in tag)
            {
                // Kestrel refuses a non-ASCII response header value, and a comma or space would split the tag.
                if (c is <= ' ' or > '~' or ',')
                {
                    throw new ArgumentException(
                        $"The cache tag '{LogSanitizer.Sanitize(tag, 64)}' holds a control character, whitespace, a "
                            + "comma, or non-ASCII text.",
                        nameof(tags)
                    );
                }
            }
        }

        return result;
    }

    private static void _EnsureNotStarted(HttpContext context)
    {
        if (context.Response.HasStarted)
        {
            throw new InvalidOperationException(
                "The Cloudflare cache headers cannot be set after the response has started."
            );
        }
    }

    private static State _GetOrAddState(HttpContext context)
    {
        if (context.Features.Get<State>() is { } existing)
        {
            return existing;
        }

        var state = new State(context);
        context.Features.Set(state);
        context.Response.OnStarting(static state => ((State)state).Apply(), state);

        return state;
    }

    private sealed class State(HttpContext context)
    {
        public CdnCacheControlOptions? Options { get; set; }

        public CacheTagSet Tags { get; } = new([]);

        public Task Apply()
        {
            var headers = context.Response.Headers;
            var options = Options
                ?? EdgeCacheDirectives.ResolveInnermost<ICloudflareCacheControlMetadata>(context)?.Options;
            var tags = _ResolveTags();

            if (tags.HeaderLength > MaxCacheTagHeaderLength)
            {
                // Cloudflare would drop the oversized header and cache the response with no tags, so a tag purge
                // could never evict it: refuse to cache instead.
                headers[CloudflareHeaders.CloudflareCdnCacheControl] = EdgeCacheDirectives.NoStore;

                return Task.CompletedTask;
            }

            var hasOptions = options?.ToHeaderValue() is not null;
            var cacheability = hasOptions
                ? EdgeCacheDirectives.Write(context, CloudflareHeaders.CloudflareCdnCacheControl, options!)
                : EdgeCacheDirectives.Evaluate(context, options?.AllowAuthenticated ?? false);

            if (tags.Count > 0)
            {
                if (cacheability is EdgeCacheability.Shareable)
                {
                    headers[CloudflareHeaders.CacheTag] = tags.ToHeaderValue();
                }
                else if (cacheability is EdgeCacheability.Personal && !hasOptions)
                {
                    // A tags-only endpoint relies on a Cloudflare Cache Rule for TTL; writing no-store stops that rule
                    // from sharing a personal response.
                    headers[CloudflareHeaders.CloudflareCdnCacheControl] = EdgeCacheDirectives.NoStore;
                }
            }

            return Task.CompletedTask;
        }

        private CacheTagSet _ResolveTags()
        {
            var tags = new CacheTagSet([]);

            // Tags add up across levels: a group's, a controller's, an action's, and the request's own.
            if (context.GetEndpoint()?.Metadata.GetOrderedMetadata<ICloudflareCacheTagsMetadata>() is { } metadata)
            {
                foreach (var item in metadata)
                {
                    tags.AddRange(item.Tags);
                }
            }

            tags.AddRange(Tags);

            return tags;
        }
    }
}

/// <summary>An ordered set of cache tags that ignores a tag's case when it repeats.</summary>
internal sealed class CacheTagSet : IEnumerable<string>
{
    private readonly List<string> _tags = [];
    private readonly HashSet<string> _seen = [with(StringComparer.OrdinalIgnoreCase)];

    public CacheTagSet(IEnumerable<string> tags) => AddRange(tags);

    public int Count => _tags.Count;

    /// <summary>The length of the comma-separated header value.</summary>
    public int HeaderLength { get; private set; }

    public void AddRange(IEnumerable<string> tags)
    {
        foreach (var tag in tags)
        {
            if (_seen.Add(tag))
            {
                HeaderLength += _tags.Count == 0 ? tag.Length : tag.Length + 1;
                _tags.Add(tag);
            }
        }
    }

    public string ToHeaderValue() => string.Join(',', _tags);

    public IEnumerator<string> GetEnumerator() => _tags.GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>Carries the <c>Cloudflare-CDN-Cache-Control</c> directives an endpoint asks for.</summary>
internal interface ICloudflareCacheControlMetadata
{
    CdnCacheControlOptions Options { get; }
}

/// <summary>Carries the cache tags an endpoint adds to <c>Cache-Tag</c>.</summary>
internal interface ICloudflareCacheTagsMetadata
{
    IReadOnlyList<string> Tags { get; }
}

internal sealed class CloudflareCacheControlMetadata(CdnCacheControlOptions options) : ICloudflareCacheControlMetadata
{
    public CdnCacheControlOptions Options { get; } = options;
}

internal sealed class CloudflareCacheTagsMetadata(string[] tags) : ICloudflareCacheTagsMetadata
{
    public IReadOnlyList<string> Tags { get; } = tags;
}
