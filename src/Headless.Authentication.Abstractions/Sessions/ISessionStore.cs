// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

#pragma warning disable MA0048 // Topic file: store request/outcome envelopes paired with ISessionStore.

/// <summary>Store-level creation payload for a new session chain.</summary>
[PublicAPI]
public sealed record SessionStoreCreateRequest
{
    public required Guid SessionId { get; init; }
    public string? TenantId { get; init; }
    public required string SubjectId { get; init; }
    public string? AccountType { get; init; }
    public required SessionLifetimeClass LifetimeClass { get; init; }
    public required ReadOnlyMemory<byte> SessionSalt { get; init; }
    public required string KeyId { get; init; }
    public required TimeSpan IdleLifetime { get; init; }
    public required TimeSpan AbsoluteLifetime { get; init; }
    public required IReadOnlyList<AuthenticationMethodProof> FactorProofs { get; init; }
    public SessionImpersonation? Impersonation { get; init; }
    public SessionDeviceMetadata? DeviceMetadata { get; init; }
}

/// <summary>Store-level CAS rotation payload evaluated on the store clock.</summary>
[PublicAPI]
public sealed record SessionStoreRotateRequest
{
    public required Guid SessionId { get; init; }
    public required long PresentedGeneration { get; init; }
    public required TimeSpan IdleLifetime { get; init; }
    public required TimeSpan GraceWindow { get; init; }
    public required SessionGracePolicy GracePolicy { get; init; }
    public SessionDeviceMetadata? DeviceMetadata { get; init; }
}

/// <summary>Outcome of a store-level CAS rotation.</summary>
[PublicAPI]
public sealed record SessionStoreRotateResult
{
    public required bool Succeeded { get; init; }
    public SessionRefreshFailureReason? FailureReason { get; init; }
    public bool ReusedWithinGrace { get; init; }
    public SessionStoreRecord? Record { get; init; }
}

/// <summary>
/// Provider contract for durable single-row session chains. Implementations perform CAS generation rotation,
/// database-clock expiry and grace-window checks, and reuse revocation atomically.
/// </summary>
[PublicAPI]
public interface ISessionStore
{
    /// <summary>Persists a new session chain row and computes its idle and absolute deadlines on the store clock.</summary>
    Task<SessionStoreRecord> CreateAsync(SessionStoreCreateRequest request, CancellationToken cancellationToken);

    /// <summary>Reads a session row (including salt and key id) by identifier without requiring an ambient tenant.</summary>
    Task<SessionStoreRecord?> GetAsync(Guid sessionId, CancellationToken cancellationToken);

    /// <summary>
    /// Atomically rotates the session generation on CAS match, applies the grace policy for a generation-1 replay
    /// within the grace window, or revokes the entire chain on reuse outside the grace window, all judged on the store
    /// clock.
    /// </summary>
    Task<SessionStoreRotateResult> RotateAsync(SessionStoreRotateRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Checks whether a session is currently active (not revoked and within idle and absolute deadlines on the store
    /// clock). For an impersonation session, also requires its bound parent administrator chain to be active.
    /// </summary>
    Task<bool> IsActiveAsync(Guid sessionId, CancellationToken cancellationToken);

    /// <summary>Merges newly proved factor timestamps into an active session row and returns the updated record.</summary>
    Task<SessionRecord?> RecordFactorProofsAsync(
        Guid sessionId,
        IReadOnlyList<AuthenticationMethodProof> proofs,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Revokes a session chain and cascades revocation to any active impersonation sessions bound to it.
    /// </summary>
    Task<bool> RevokeAsync(Guid sessionId, SessionRevocationReason reason, CancellationToken cancellationToken);

    /// <summary>
    /// Revokes all active sessions for a subject (and optional tenant), optionally preserving one session identifier,
    /// and cascades revocation to bound impersonation sessions.
    /// </summary>
    Task<int> RevokeAllForSubjectAsync(
        string subjectId,
        string? tenantId,
        SessionRevocationReason reason,
        Guid? exceptSessionId,
        CancellationToken cancellationToken
    );

    /// <summary>Lists active sessions for a subject (and optional tenant), newest first.</summary>
    Task<IReadOnlyList<SessionRecord>> ListActiveForSubjectAsync(
        string subjectId,
        string? tenantId,
        CancellationToken cancellationToken
    );

    /// <summary>Deletes expired or revoked sessions past retention in a bounded batch using the store clock.</summary>
    Task<int> PurgeExpiredAsync(TimeSpan revokedRetention, int batchSize, CancellationToken cancellationToken);
}
