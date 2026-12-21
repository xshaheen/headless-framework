// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>
/// Provider contract for durable encrypted TOTP authenticators and hashed single-use recovery codes. All clock-based
/// setup expiry checks, monotonic step advancement, and single-use recovery-code consumption execute atomically on the
/// store clock.
/// </summary>
[PublicAPI]
public interface ITotpStore
{
    /// <summary>Reads the authenticator row for <paramref name="subjectId"/>, or <see langword="null"/> if none exists.</summary>
    Task<TotpAuthenticatorStoreRecord?> GetAsync(string subjectId, CancellationToken cancellationToken);

    /// <summary>
    /// Inserts or replaces a pending (unconfirmed) authenticator row on the store clock. Returns <see langword="null"/>
    /// without modifying storage if the subject already has a confirmed authenticator.
    /// </summary>
    Task<TotpAuthenticatorStoreRecord?> UpsertPendingAsync(
        TotpStorePendingRequest request,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Atomically confirms a pending authenticator when it has not expired past <paramref name="setupLifetime"/> on the
    /// store clock, records <paramref name="matchedStep"/> as the newest used step, clears <c>SetupSessionId</c>, and
    /// persists <paramref name="recoveryCodeHashes"/> in one transaction. Returns the confirmed timestamp, or
    /// <see langword="null"/> if not found, already confirmed, or expired.
    /// </summary>
    Task<DateTimeOffset?> TryConfirmAsync(
        string subjectId,
        long matchedStep,
        IReadOnlyList<ReadOnlyMemory<byte>> recoveryCodeHashes,
        TimeSpan setupLifetime,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Atomically advances <c>LastUsedStep</c> to <paramref name="step"/> on a confirmed authenticator when
    /// <c>LastUsedStep</c> is null or strictly less than <paramref name="step"/> (RFC 6238 §5.2 monotonic replay guard).
    /// </summary>
    Task<bool> TryAdvanceStepAsync(string subjectId, long step, CancellationToken cancellationToken);

    /// <summary>
    /// Atomically deletes and consumes one unused recovery code matching <paramref name="codeHash"/> for a confirmed
    /// authenticator.
    /// </summary>
    Task<bool> TryConsumeRecoveryCodeAsync(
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

    /// <summary>Deletes the authenticator row and all recovery codes for <paramref name="subjectId"/>.</summary>
    Task<bool> DisableAsync(string subjectId, CancellationToken cancellationToken);
}
