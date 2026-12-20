// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;

namespace Headless.Authentication;

#pragma warning disable MA0048 // Topic file: enrichment context paired with IClaimsEnricher.

/// <summary>Context passed to <see cref="IClaimsEnricher"/> when building an access token's claim set.</summary>
[PublicAPI]
public sealed record ClaimsEnrichmentContext
{
    public required SessionRecord Session { get; init; }
    public VerifiedSubject? Subject { get; init; }
    public bool IsRefresh { get; init; }
    public required IReadOnlyList<Claim> AdditionalClaims { get; init; }
}

/// <summary>
/// Application hook that adds domain-specific claims to issued access tokens. Enrichers cannot drop or overwrite
/// framework-owned reserved claims (<c>sub</c>, <c>sid</c>, <c>jti</c>, <c>iss</c>, <c>iat</c>, <c>nbf</c>,
/// <c>exp</c>, <c>act</c>, <c>amr</c>, <c>acr</c>, <c>auth_time</c>).
/// </summary>
[PublicAPI]
public interface IClaimsEnricher
{
    /// <summary>Appends custom claims for the session to <paramref name="claims"/>.</summary>
    Task EnrichAsync(ClaimsEnrichmentContext context, IList<Claim> claims, CancellationToken cancellationToken);
}
