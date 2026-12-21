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

    /// <summary>
    /// Computes the effective <see cref="AssuranceLevel"/> from a set of factor proofs, ignoring
    /// <see cref="AuthenticationFactorCategory.Metadata"/> entries and elevating to <see cref="AssuranceLevel.Aal2"/>
    /// only when at least two independent authentication factors are proved.
    /// </summary>
    public static AssuranceLevel ComputeAssuranceLevel(IReadOnlyList<AuthenticationMethodProof> proofs)
    {
        if (proofs.Count == 0)
        {
            return AssuranceLevel.None;
        }

        var highest = AssuranceLevel.None;
        HashSet<AuthenticationFactorCategory>? distinctCategories = null;
        HashSet<string>? distinctCustomMethods = null;

        foreach (var proof in proofs)
        {
            var category = ResolveFactorCategory(proof);

            if (category == AuthenticationFactorCategory.Metadata)
            {
                continue;
            }

            if (proof.AssuranceLevel > highest)
            {
                highest = proof.AssuranceLevel;
            }

            if (
                category
                is AuthenticationFactorCategory.Knowledge
                    or AuthenticationFactorCategory.Possession
                    or AuthenticationFactorCategory.Inherence
            )
            {
                (distinctCategories ??= []).Add(category);
            }
            else if (category == AuthenticationFactorCategory.None)
            {
                (distinctCustomMethods ??= new HashSet<string>(StringComparer.Ordinal)).Add(proof.Method);
            }
        }

        // Two or more independent authentication factor categories satisfy AAL2 even if each alone is AAL1.
        var independentFactorCount = (distinctCategories?.Count ?? 0) + (distinctCustomMethods?.Count ?? 0);

        if (highest < AssuranceLevel.Aal2 && independentFactorCount >= 2)
        {
            highest = AssuranceLevel.Aal2;
        }

        return highest;
    }

    /// <summary>Resolves the effective <see cref="AuthenticationFactorCategory"/> for a proof.</summary>
    public static AuthenticationFactorCategory ResolveFactorCategory(AuthenticationMethodProof proof)
    {
        if (proof.Category != AuthenticationFactorCategory.None)
        {
            return proof.Category;
        }

        return proof.Method switch
        {
            AuthenticationMethodNames.Password => AuthenticationFactorCategory.Knowledge,
            AuthenticationMethodNames.OneTimePasscode
            or AuthenticationMethodNames.Totp
            or AuthenticationMethodNames.RecoveryCode
            or AuthenticationMethodNames.MagicLink
            or AuthenticationMethodNames.Sms
            or AuthenticationMethodNames.Email
            or AuthenticationMethodNames.Fido => AuthenticationFactorCategory.Possession,
            AuthenticationMethodNames.HardwareKey
            or AuthenticationMethodNames.SoftwareKey
            or AuthenticationMethodNames.MultiFactor => AuthenticationFactorCategory.Metadata,
            _ => AuthenticationFactorCategory.None,
        };
    }
}
