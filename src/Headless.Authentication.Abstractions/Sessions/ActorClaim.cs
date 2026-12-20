// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>
/// RFC 8693 <c>act</c> (actor) claim representing the acting party in a delegated or impersonated session. Nested
/// chains are capped at <see cref="SessionFieldLimits.MaxActorChainDepth"/>.
/// </summary>
[PublicAPI]
public sealed record ActorClaim
{
    /// <summary>Subject identifier of the acting party (<c>sub</c> inside <c>act</c>).</summary>
    public required string SubjectId { get; init; }

    /// <summary>Session chain identifier of the acting party (<c>sid</c> inside <c>act</c>).</summary>
    public required Guid SessionId { get; init; }

    /// <summary>Optional tenant identifier of the acting party.</summary>
    public string? TenantId { get; init; }

    /// <summary>Optional outer actor when delegation is chained.</summary>
    public ActorClaim? Actor { get; init; }

    /// <summary>Depth of this actor chain (1 for a single actor).</summary>
    public int Depth
    {
        get
        {
            var depth = 0;
            var current = this;

            while (current is not null)
            {
                depth++;
                current = current.Actor;
            }

            return depth;
        }
    }
}
