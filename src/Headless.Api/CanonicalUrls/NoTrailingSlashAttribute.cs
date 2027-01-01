// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Api;

/// <summary>
/// Marker attribute that opts an endpoint out of the trailing slash <see cref="RedirectToCanonicalUrlRule"/> appends.
/// Useful for endpoints that represent file-like resources, where a trailing slash is semantically invalid
/// (e.g. <c>/robots.txt</c> vs <c>/robots.txt/</c>).
/// </summary>
/// <remarks>
/// Call <c>.NoTrailingSlash()</c> on an endpoint or a route group, or put the attribute on the handler.
/// Lowercasing is unaffected by this attribute, and the attribute alone does not refuse a request that arrives with a
/// trailing slash. The rule reads this marker from endpoint metadata, so it only takes effect when the rule is
/// registered after <c>UseRouting()</c> — see <c>UseRedirectToCanonicalUrl()</c>.
/// </remarks>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class NoTrailingSlashAttribute : Attribute;
