// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>
/// Impersonation metadata recorded on a session. Binds to the administrator's session chain
/// (<see cref="ImpersonatorSessionId"/>), not to any single refresh generation of that chain.
/// </summary>
[PublicAPI]
public sealed record SessionImpersonation
{
    /// <summary>The administrator's session chain identifier.</summary>
    public required Guid ImpersonatorSessionId { get; init; }

    /// <summary>The administrator's subject identifier.</summary>
    public required string ImpersonatorSubjectId { get; init; }

    /// <summary>Audit reason supplied when impersonation began.</summary>
    public required string Reason { get; init; }

    /// <summary>RFC 8693 actor chain emitted in the <c>act</c> JWT claim.</summary>
    public required ActorClaim ActorChain { get; init; }
}
