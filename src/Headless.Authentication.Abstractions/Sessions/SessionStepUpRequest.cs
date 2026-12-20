// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;

namespace Headless.Authentication;

/// <summary>Request to record newly proved authentication factors on an existing active session (step-up).</summary>
[PublicAPI]
public sealed record SessionStepUpRequest
{
    /// <summary>Identifier of the active session chain to promote.</summary>
    public required Guid SessionId { get; init; }

    /// <summary>Newly proved factor proofs to merge into the session (updating proof timestamps per method).</summary>
    public required IReadOnlyList<AuthenticationMethodProof> Proofs { get; init; }

    /// <summary>Optional extra claims passed to claims enrichment for the newly minted access token.</summary>
    public IReadOnlyList<Claim> AdditionalClaims { get; init; } = [];
}
