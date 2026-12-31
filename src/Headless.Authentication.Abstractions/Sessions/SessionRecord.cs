// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Public read-only view of a persisted session chain. Never exposes the per-session HMAC salt.</summary>
public sealed record SessionRecord
{
    /// <summary>Unique identifier of the session chain (maps to JWT <c>sid</c>).</summary>
    public required Guid SessionId { get; init; }

    /// <summary>Optional tenant identifier bound to this session.</summary>
    public string? TenantId { get; init; }

    /// <summary>
    /// Optional JWT trust-domain realm bound to this session at creation (<see langword="null"/> for the default
    /// realm). Refresh, step-up, and scope updates enforce exact realm matching so credentials cannot cross realms.
    /// </summary>
    public string? Realm { get; init; }

    /// <summary>Subject identifier that owns this session (maps to JWT <c>sub</c> and <c>user_id</c>).</summary>
    public required string SubjectId { get; init; }

    /// <summary>Optional account type used for lifetime and policy decisions.</summary>
    public string? AccountType { get; init; }

    /// <summary>Optional account identifier persisted across rotations and emitted as <c>account_id</c>.</summary>
    public string? AccountId { get; init; }

    /// <summary>Lifetime class chosen at creation and preserved across all rotations.</summary>
    public required SessionLifetimeClass LifetimeClass { get; init; }

    /// <summary>Whether refresh tokens for this session may rotate. Defaults to <see langword="true"/> for normal sessions and <see langword="false"/> for impersonation unless opted in.</summary>
    public bool AllowRefresh { get; init; } = true;

    /// <summary>Current monotonic rotation generation (starts at 1).</summary>
    public required long Generation { get; init; }

    /// <summary>Store-clock instant when the session chain was created.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Store-clock instant of the most recent rotation, or <see langword="null"/> if never rotated.</summary>
    public DateTimeOffset? RotatedAt { get; init; }

    /// <summary>Store-clock idle expiration deadline, slidable up to <see cref="AbsoluteExpiresAt"/>.</summary>
    public required DateTimeOffset IdleExpiresAt { get; init; }

    /// <summary>Store-clock absolute expiration deadline fixed at creation and never extended.</summary>
    public required DateTimeOffset AbsoluteExpiresAt { get; init; }

    /// <summary>
    /// Optional offset (<c>appNow - storeNow</c>) observed when this record was read or written by a store with an
    /// independent clock (such as PostgreSQL or SQL Server). See <see cref="ToHostClock"/>.
    /// </summary>
    internal TimeSpan? StoreClockOffset { get; init; }

    /// <summary>
    /// Projects a store-clock instant of this record onto the host <see cref="TimeProvider"/>, so a deadline can be
    /// compared with the host's current time under clock skew. Pass the property's current value: a caller's
    /// <c>with { AbsoluteExpiresAt = ... }</c> edit is then honored.
    /// </summary>
    internal DateTimeOffset ToHostClock(DateTimeOffset storeInstant)
    {
        return StoreClockOffset is { } offset ? storeInstant.SafeAdd(offset) : storeInstant;
    }

    /// <summary>Store-clock instant when the session was revoked, or <see langword="null"/> when not revoked.</summary>
    public DateTimeOffset? RevokedAt { get; init; }

    /// <summary>Reason the session was revoked, when <see cref="RevokedAt"/> is non-null.</summary>
    public SessionRevocationReason? RevocationReason { get; init; }

    /// <summary>Optional application-specific revocation code or audit detail.</summary>
    public string? RevocationDetail { get; init; }

    /// <summary>Optional subject identifier of the actor who revoked the session.</summary>
    public string? RevokedBySubjectId { get; init; }

    /// <summary>Authentication factor proofs and their proof timestamps, carried across rotation for step-up.</summary>
    public required IReadOnlyList<AuthenticationMethodProof> FactorProofs { get; init; }

    /// <summary>Impersonation binding when this session was started by an administrator acting as the subject.</summary>
    public SessionImpersonation? Impersonation { get; init; }

    /// <summary>Optional device metadata captured at sign-in or last refresh.</summary>
    public SessionDeviceMetadata? DeviceMetadata { get; init; }

    /// <summary>Optional application-owned session metadata (e.g., workspace id, security stamp) preserved across rotations.</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }

    /// <summary>Gets whether the session has been revoked.</summary>
    public bool IsRevoked => RevokedAt is not null;

    /// <summary>Highest assurance level achieved by <see cref="FactorProofs"/>.</summary>
    public AssuranceLevel AssuranceLevel => VerifiedSubject.ComputeAssuranceLevel(FactorProofs);

    /// <summary>Most recent proof timestamp across all factors, or <see langword="null"/> if none.</summary>
    public DateTimeOffset? LatestAuthenticationAt
    {
        get
        {
            DateTimeOffset? latest = null;

            foreach (var proof in FactorProofs)
            {
                if (latest is null || proof.ProvedAt > latest.Value)
                {
                    latest = proof.ProvedAt;
                }
            }

            return latest;
        }
    }

    /// <summary>Returns the most recent proof timestamp for a specific <c>amr</c> method, or <see langword="null"/>.</summary>
    public DateTimeOffset? GetFactorProvedAt(string method)
    {
        DateTimeOffset? latest = null;

        foreach (var proof in FactorProofs)
        {
            if (
                string.Equals(proof.Method, method, StringComparison.Ordinal)
                && (latest is null || proof.ProvedAt > latest.Value)
            )
            {
                latest = proof.ProvedAt;
            }
        }

        return latest;
    }
}
