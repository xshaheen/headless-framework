// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;

namespace Headless.Authentication;

/// <summary>
/// Authenticated subject produced by a credential verifier and fed into the single session-minting path or an external
/// token issuer (such as OpenIddict).
/// </summary>
[PublicAPI]
public sealed record VerifiedSubject
{
    /// <summary>Unique subject identifier (maps to <c>sub</c> and <c>user_id</c>).</summary>
    public required string SubjectId { get; init; }

    /// <summary>Tenant identifier for this subject, or <see langword="null"/> for host/non-tenant subjects.</summary>
    public string? TenantId { get; init; }

    /// <summary>Optional account type (e.g., <c>user</c>, <c>admin</c>, <c>service</c>).</summary>
    public string? AccountType { get; init; }

    /// <summary>Optional account identifier.</summary>
    public string? AccountId { get; init; }

    /// <summary>Optional username/display name.</summary>
    public string? UserName { get; init; }

    /// <summary>Optional email address.</summary>
    public string? Email { get; init; }

    /// <summary>Roles assigned to the subject.</summary>
    public IReadOnlyList<string> Roles { get; init; } = [];

    /// <summary>Optional security stamp captured at verification time.</summary>
    public string? SecurityStamp { get; init; }

    /// <summary>Factors proved during this verification, with timestamps for step-up evaluation.</summary>
    public required IReadOnlyList<AuthenticationMethodProof> Proofs { get; init; }

    /// <summary>Optional additional claims supplied by the verifier.</summary>
    public IReadOnlyList<Claim> AdditionalClaims { get; init; } = [];

    /// <summary>Highest assurance level achieved by <see cref="Proofs"/>.</summary>
    public AssuranceLevel AssuranceLevel => ComputeAssuranceLevel(Proofs);

    /// <summary>Computes the effective <see cref="AssuranceLevel"/> from a set of factor proofs.</summary>
    public static AssuranceLevel ComputeAssuranceLevel(IReadOnlyList<AuthenticationMethodProof> proofs)
    {
        if (proofs.Count == 0)
        {
            return AssuranceLevel.None;
        }

        var highest = AssuranceLevel.None;
        HashSet<string>? distinctMethods = null;

        foreach (var proof in proofs)
        {
            if (proof.AssuranceLevel > highest)
            {
                highest = proof.AssuranceLevel;
            }

            (distinctMethods ??= new HashSet<string>(StringComparer.Ordinal)).Add(proof.Method);
        }

        // Two or more distinct authentication factors satisfy AAL2 even if each alone is AAL1.
        if (highest < AssuranceLevel.Aal2 && distinctMethods is { Count: >= 2 })
        {
            var nonMetaCount = 0;

            foreach (var method in distinctMethods)
            {
                if (!string.Equals(method, AuthenticationMethodNames.MultiFactor, StringComparison.Ordinal))
                {
                    nonMetaCount++;
                }
            }

            if (nonMetaCount >= 2)
            {
                highest = AssuranceLevel.Aal2;
            }
        }

        return highest;
    }
}
