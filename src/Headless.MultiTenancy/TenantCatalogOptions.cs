// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.MultiTenancy;

/// <summary>Options controlling tenant catalog caching, identifier shape, and diagnostics.</summary>
[ConfigurationSchema(SectionPath, ExclusionPaths = [nameof(IdentifierPattern)])]
public sealed class TenantCatalogOptions
{
    /// <summary>The canonical configuration section path for tenant catalog options (<c>Headless:MultiTenancy:Catalog</c>).</summary>
    public const string SectionPath = "Headless:MultiTenancy:Catalog";

    /// <summary>
    /// How long a resolved identifier→id mapping and an id→<see cref="TenantInfo"/> entry stay cached
    /// before the catalog service re-reads the store. Bounds staleness: a disable or metadata change
    /// propagates within this window. Default: 5 minutes.
    /// </summary>
    public TimeSpan CacheExpiration { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long an unknown identifier is cached as a negative entry, so repeated probes of the same
    /// unknown identifier do not reach the store. A newly created tenant becomes resolvable within this
    /// window. <see cref="TimeSpan.Zero"/> disables negative caching. Default: 30 seconds.
    /// </summary>
    /// <remarks>
    /// Disabling negative caching also opts identifier resolution out of the cache's read-through single-flight:
    /// a factory-backed read always persists what the factory produced, and a zero duration is a write plus an
    /// immediate eviction rather than a skipped write, so the "unknown identifiers never enter the cache" rule
    /// can only be kept by reading and writing separately. Concurrent lookups of one identifier can then each
    /// reach the store while its entry is cold.
    /// </remarks>
    public TimeSpan UnknownIdentifierCacheExpiration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Identifiers that end resolution with no store call and no tenant (for example <c>www</c>,
    /// <c>api</c>). Compared case-insensitively against the already-normalized (trimmed, lowercased)
    /// identifier — casing in this list does not matter.
    /// </summary>
    public IList<string> IgnoredIdentifiers { get; set; } = [];

    /// <summary>
    /// The maximum accepted length, in characters, of a normalized identifier. Default: 63 (the DNS-label limit).
    /// Must lie in 1..<see cref="MaxIdentifierLengthLimit"/>; startup rejects any other value.
    /// </summary>
    /// <remarks>
    /// Raise it to <see cref="MaxIdentifierLengthLimit"/> only for whole-host (custom-domain) identifiers. The bound
    /// runs before <see cref="IdentifierPattern"/> on unauthenticated input, so it also caps how much text a custom
    /// pattern can be asked to backtrack over.
    /// </remarks>
    public int MaxIdentifierLength { get; set; } = 63;

    /// <summary>
    /// The largest value <see cref="MaxIdentifierLength"/> accepts: 253, the DNS hostname limit, which is the
    /// longest identifier any built-in source can produce (a whole-host template captures at most a full hostname).
    /// </summary>
    public const int MaxIdentifierLengthLimit = 253;

    /// <summary>
    /// The shape a normalized identifier must match before any cache or store lookup. Default:
    /// <see cref="RegexPatterns.Slug"/> — lowercase letters, digits, and single hyphens between
    /// segments (DNS-label form), matched after normalization.
    /// A custom pattern must carry a match timeout: this regex runs on unauthenticated pre-auth input,
    /// so <see cref="Regex.InfiniteMatchTimeout"/> is rejected at startup (see the validator).
    /// </summary>
    public Regex IdentifierPattern { get; set; } = RegexPatterns.Slug;

    /// <summary>
    /// When <see langword="true"/>, resolution failures surface granular <c>g:</c> error codes and
    /// HTTP statuses (unknown 404, disabled 403, mismatch 403) instead of the secure-by-default
    /// generic rejection (<c>g:tenant_resolution_failed</c>, 404) shared by unknown, disabled, and
    /// claim-mismatch outcomes. Intended for development and trusted environments only.
    /// Default: <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// The default collapse buys exactly one guarantee: the three rejection outcomes are mutually
    /// indistinguishable, so a caller that is refused cannot tell whether the identifier is unknown,
    /// belongs to a disabled tenant, or conflicts with its own tenant claim. It does not hide the
    /// existence of an <em>enabled</em> tenant — that request proceeds to the endpoint and returns the
    /// application's own status, which already differs from the 404 an unknown identifier receives.
    /// Enabling this option gives up the rejection-indistinguishability guarantee only.
    /// <para>
    /// Indistinguishable means byte-identical, not timing-identical: a recently resolved disabled tenant answers
    /// from the cache, while an unknown identifier outside its negative-cache window costs a store round trip.
    /// The catalog does not equalize response timing; rate limiting caps how many samples a caller can take.
    /// </para>
    /// </remarks>
    public bool DetailedResolutionErrors { get; set; }
}

/// <summary>Validator for <see cref="TenantCatalogOptions"/>.</summary>
internal sealed class TenantCatalogOptionsValidator : AbstractValidator<TenantCatalogOptions>
{
    public TenantCatalogOptionsValidator()
    {
        RuleFor(x => x.CacheExpiration).GreaterThan(TimeSpan.Zero);
        RuleFor(x => x.UnknownIdentifierCacheExpiration).GreaterThanOrEqualTo(TimeSpan.Zero);
        RuleFor(x => x.MaxIdentifierLength).InclusiveBetween(1, TenantCatalogOptions.MaxIdentifierLengthLimit);
        RuleFor(x => x.IdentifierPattern).NotNull();
        RuleFor(x => x.IdentifierPattern).Must(_HaveMatchTimeout).WithMessage(_InfiniteMatchTimeoutMessage);
        RuleFor(x => x.IgnoredIdentifiers).NotNull();
        RuleForEach(x => x.IgnoredIdentifiers).NotEmpty();
    }

    private const string _InfiniteMatchTimeoutMessage =
        "IdentifierPattern must specify a match timeout: it is evaluated on unauthenticated pre-auth input, "
        + "so a backtracking pattern with Regex.InfiniteMatchTimeout is a denial-of-service surface. "
        + "Use [GeneratedRegex] with matchTimeoutMilliseconds, or pass a matchTimeout to the Regex constructor.";

    // The framework default (RegexPatterns.Slug) is a [GeneratedRegex] carrying matchTimeoutMilliseconds,
    // but a consumer-supplied `new Regex(pattern)` defaults to Regex.InfiniteMatchTimeout — a catastrophic
    // backtracking pattern would then pin a thread on caller input instead of throwing
    // RegexMatchTimeoutException. Null is left to the NotNull rule so both failures report distinctly.
    private static bool _HaveMatchTimeout(Regex? pattern)
    {
        return pattern is null || pattern.MatchTimeout != Regex.InfiniteMatchTimeout;
    }
}
