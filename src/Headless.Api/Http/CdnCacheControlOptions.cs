// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Api;

/// <summary>
/// The directives of an RFC 9213 <c>CDN-Cache-Control</c> response header: how long a CDN, and only a CDN, keeps a
/// response. Browsers ignore the header and keep following <c>Cache-Control</c>.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="NoStore"/> wins over every other directive, then <see cref="Private"/>; either one is written on every
/// response. The cache lifetimes are written only when the response is safe to share: a <c>GET</c> or <c>HEAD</c>
/// request answered with a 2xx status, no <c>Set-Cookie</c> header, no <c>Cache-Control: no-store</c> or
/// <c>Cache-Control: private</c> set by the endpoint, and an anonymous user unless <see cref="AllowAuthenticated"/> is set. A
/// <c>GET</c> or <c>HEAD</c> 2xx response that fails one of the other checks gets <c>no-store</c> instead.
/// </para>
/// <para>Lifetimes are written in whole seconds; a fraction of a second is dropped.</para>
/// </remarks>
[PublicAPI]
public sealed class CdnCacheControlOptions
{
    /// <summary>The name of the response header: <c>CDN-Cache-Control</c>.</summary>
    public const string HeaderName = "CDN-Cache-Control";

    /// <summary>How long the CDN serves the response before it revalidates it: <c>max-age</c>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public TimeSpan? MaxAge
    {
        get;
        init => field = Argument.IsPositiveOrZero(value);
    }

    /// <summary>
    /// How long after <see cref="MaxAge"/> the CDN may still serve the stale response while it revalidates it in the
    /// background: <c>stale-while-revalidate</c>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public TimeSpan? StaleWhileRevalidate
    {
        get;
        init => field = Argument.IsPositiveOrZero(value);
    }

    /// <summary>
    /// How long after <see cref="MaxAge"/> the CDN may serve the stale response when the origin fails:
    /// <c>stale-if-error</c>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public TimeSpan? StaleIfError
    {
        get;
        init => field = Argument.IsPositiveOrZero(value);
    }

    /// <summary>Whether the CDN must revalidate a stale response before serving it: <c>must-revalidate</c>.</summary>
    public bool MustRevalidate { get; init; }

    /// <summary>Whether the CDN must not store the response at all: <c>no-store</c>. Wins over every other directive.</summary>
    public bool NoStore { get; init; }

    /// <summary>Whether the CDN must not store the response because it is meant for one user: the private directive.</summary>
    public bool Private { get; init; }

    /// <summary>
    /// Whether to write the cache lifetimes for a signed-in user too. Defaults to <see langword="false"/>: a CDN keys
    /// its cache by URL, not by user, so a shared copy of one user's response reaches every other user. Set it only
    /// when the response is the same for every caller.
    /// </summary>
    public bool AllowAuthenticated { get; init; }

    internal static CdnCacheControlOptions NoStoreOptions { get; } = new() { NoStore = true };

    /// <summary>Builds the options a cache attribute's whole-second arguments describe; zero leaves a stale window out.</summary>
    internal static CdnCacheControlOptions FromSeconds(
        int maxAgeSeconds,
        int staleWhileRevalidateSeconds,
        int staleIfErrorSeconds,
        bool mustRevalidate,
        bool allowAuthenticated
    ) =>
        new()
        {
            MaxAge = TimeSpan.FromSeconds(maxAgeSeconds),
            StaleWhileRevalidate =
                staleWhileRevalidateSeconds > 0 ? TimeSpan.FromSeconds(staleWhileRevalidateSeconds) : null,
            StaleIfError = staleIfErrorSeconds > 0 ? TimeSpan.FromSeconds(staleIfErrorSeconds) : null,
            MustRevalidate = mustRevalidate,
            AllowAuthenticated = allowAuthenticated,
        };

    /// <summary>Whether the options carry a directive that holds on every response.</summary>
    internal bool IsRestrictive => NoStore || Private;

    /// <summary>
    /// Formats the directives as a header value, such as <c>max-age=300, stale-while-revalidate=60</c>, or
    /// <see langword="null"/> when the options set no directive.
    /// </summary>
    internal string? ToHeaderValue()
    {
        if (NoStore)
        {
            return EdgeCacheDirectives.NoStore;
        }

        if (Private)
        {
            return EdgeCacheDirectives.Private;
        }

        List<string> directives = [];

        if (MaxAge is { } maxAge)
        {
            directives.Add(_Seconds("max-age=", maxAge));
        }

        if (StaleWhileRevalidate is { } staleWhileRevalidate)
        {
            directives.Add(_Seconds("stale-while-revalidate=", staleWhileRevalidate));
        }

        if (StaleIfError is { } staleIfError)
        {
            directives.Add(_Seconds("stale-if-error=", staleIfError));
        }

        if (MustRevalidate)
        {
            directives.Add("must-revalidate");
        }

        return directives.Count == 0 ? null : string.Join(", ", directives);
    }

    private static string _Seconds(string directive, TimeSpan value) =>
        directive + (value.Ticks / TimeSpan.TicksPerSecond).ToString(CultureInfo.InvariantCulture);
}
