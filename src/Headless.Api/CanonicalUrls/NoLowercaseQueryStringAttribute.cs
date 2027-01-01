// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Api;

/// <summary>
/// Marker attribute that opts an endpoint out of automatic query-string lowercasing applied by
/// <see cref="RedirectToCanonicalUrlRule"/>. The rule then preserves the original casing of query string
/// parameters instead of redirecting to a lowercase equivalent.
/// </summary>
/// <remarks>
/// Call <c>.NoLowercaseQueryString()</c> on an endpoint or a route group, or put the attribute on the handler.
/// Useful for endpoints whose query strings contain case-sensitive tokens (e.g. OAuth state parameters,
/// signed URLs, or legacy integration identifiers). Path lowercasing is unaffected by this attribute.
/// The rule reads this marker from endpoint metadata, so it only takes effect when the rule is registered
/// after <c>UseRouting()</c> — see <c>UseRedirectToCanonicalUrl()</c>. Before routing the rule cannot see the
/// marker and therefore performs no canonicalization at all rather than redirecting past the opt-out.
/// </remarks>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class NoLowercaseQueryStringAttribute : Attribute;
