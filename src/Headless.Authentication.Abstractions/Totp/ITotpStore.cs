// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>
/// Provider contract for durable encrypted TOTP authenticators and hashed single-use recovery codes. All clock-based
/// setup expiry checks, enrollment-bound confirmation, monotonic step advancement, and single-use recovery-code
/// consumption execute atomically on the store clock.
/// </summary>
public interface ITotpStore
{
    /// <summary>Reads the authenticator row for <paramref name="subjectId"/>, or <see langword="null"/> if none exists.</summary>
    Task<TotpAuthenticatorStoreRecord?> GetAsync(string subjectId, CancellationToken cancellationToken);

    /// <summary>
    /// Atomically inserts a new pending authenticator, reuses an existing unexpired pending authenticator created by
    /// the same <see cref="TotpStorePendingRequest.SetupSessionId"/> and <see cref="TotpStorePendingRequest.TenantId"/>,
    /// replaces an expired, different-session, or different-tenant pending authenticator, or reports
    /// <see cref="TotpPendingUpsertStatus.AlreadyConfirmed"/> without mutating storage.
    /// </summary>
    Task<TotpPendingUpsertResult> BeginOrReusePendingAsync(
        TotpStorePendingRequest request,
        TimeSpan setupLifetime,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Atomically confirms the exact pending enrollment <paramref name="enrollmentId"/> when it has not expired past
    /// <paramref name="setupLifetime"/> on the store clock, records <paramref name="matchedStep"/> as the newest used
    /// step, clears <c>SetupSessionId</c>, and persists <paramref name="recoveryCodeHashes"/> in one transaction.
    /// Returns the confirmed timestamp, or <see langword="null"/> if not found, superseded, already confirmed, or expired.
    /// </summary>
    Task<DateTimeOffset?> TryConfirmAsync(
        string subjectId,
        Guid enrollmentId,
        long matchedStep,
        IReadOnlyList<ReadOnlyMemory<byte>> recoveryCodeHashes,
        TimeSpan setupLifetime,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Atomically advances <c>LastUsedStep</c> to <paramref name="step"/> on the exact confirmed enrollment
    /// <paramref name="enrollmentId"/> when <c>LastUsedStep</c> is null or strictly less than <paramref name="step"/>
    /// (RFC 6238 §5.2 monotonic replay guard).
    /// </summary>
    Task<bool> TryAdvanceStepAsync(string subjectId, Guid enrollmentId, long step, CancellationToken cancellationToken);

    /// <summary>
    /// Atomically verifies a confirmed authenticator and deletes one unused recovery code matching
    /// <paramref name="codeHash"/> inside one transaction, returning the confirmed enrollment's identity and tenant
    /// (or <see langword="null"/> if no confirmed enrollment or matching code existed).
    /// </summary>
    Task<TotpRecoveryCodeConsumeResult?> TryConsumeRecoveryCodeAsync(
        string subjectId,
        ReadOnlyMemory<byte> codeHash,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Atomically replaces all recovery codes for a confirmed authenticator inside one transaction. Returns
    /// <see langword="false"/> if no confirmed authenticator exists for <paramref name="subjectId"/>.
    /// </summary>
    Task<bool> ReplaceRecoveryCodesAsync(
        string subjectId,
        IReadOnlyList<ReadOnlyMemory<byte>> codeHashes,
        CancellationToken cancellationToken
    );

    /// <summary>Counts unused recovery codes currently stored for <paramref name="subjectId"/>.</summary>
    Task<int> CountRecoveryCodesAsync(string subjectId, CancellationToken cancellationToken);

    /// <summary>Deletes the authenticator row (and cascades deletion of all recovery codes) for <paramref name="subjectId"/>.</summary>
    Task<bool> DisableAsync(string subjectId, CancellationToken cancellationToken);
}
