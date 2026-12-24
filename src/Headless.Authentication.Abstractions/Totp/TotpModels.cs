// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

#pragma warning disable MA0048 // Topic file: TOTP setup, confirmation, status, and store envelopes.

/// <summary>Request to start or resume a pending TOTP authenticator enrollment for a subject.</summary>
[PublicAPI]
public sealed record TotpSetupRequest
{
    /// <summary>Subject identifier enrolling the authenticator.</summary>
    public required string SubjectId { get; init; }

    /// <summary>Human-readable account label shown in authenticator apps (e.g., email or username).</summary>
    public required string AccountLabel { get; init; }

    /// <summary>Optional issuer name override for the <c>otpauth://</c> URI; defaults to <c>TotpOptions.Issuer</c>.</summary>
    public string? Issuer { get; init; }

    /// <summary>Optional tenant identifier recorded on the authenticator row.</summary>
    public string? TenantId { get; init; }

    /// <summary>
    /// Optional session identifier initiating the setup. When the same session repeats <c>BeginSetupAsync</c> while a
    /// pending secret is still valid, the existing pending secret is returned rather than rotated; another session
    /// always receives a fresh secret so it cannot read a key being scanned elsewhere.
    /// </summary>
    public Guid? SessionId { get; init; }
}

/// <summary>Enrollment payload returned once to display a QR code or manual key to the user.</summary>
[PublicAPI]
public sealed record TotpSetupResult
{
    /// <summary>Unpadded RFC 4648 Base32 shared secret for manual entry into an authenticator app.</summary>
    public required string SharedKey { get; init; }

    /// <summary>Standard <c>otpauth://totp/...</c> provisioning URI for QR code rendering.</summary>
    public required string ProvisioningUri { get; init; }

    /// <summary>Store-clock instant when the pending setup expires if unconfirmed.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>Whether an existing pending setup owned by the same session was resumed.</summary>
    public bool ReusedPendingSetup { get; init; }
}

/// <summary>Reason confirming a pending TOTP authenticator setup failed.</summary>
[PublicAPI]
public enum TotpConfirmFailureReason
{
    /// <summary>No failure.</summary>
    None = 0,

    /// <summary>No pending authenticator setup exists for the subject.</summary>
    NotFound = 1,

    /// <summary>The pending authenticator setup expired before confirmation.</summary>
    SetupExpired = 2,

    /// <summary>The presented TOTP code did not match the pending secret.</summary>
    InvalidCode = 3,

    /// <summary>The subject already has a confirmed authenticator; disable it before enrolling a new one.</summary>
    AlreadyConfirmed = 4,
}

/// <summary>Outcome of confirming a pending TOTP authenticator setup.</summary>
[PublicAPI]
public sealed record TotpConfirmResult
{
    public required bool Succeeded { get; init; }
    public TotpConfirmFailureReason FailureReason { get; init; }

    /// <summary>
    /// Plaintext single-use recovery codes generated on confirmation (shown once; only their hashes are persisted).
    /// Empty when confirmation failed.
    /// </summary>
    public IReadOnlyList<string> RecoveryCodes { get; init; } = [];

    /// <summary>Store-clock instant when the authenticator was confirmed, when <see cref="Succeeded"/> is <see langword="true"/>.</summary>
    public DateTimeOffset? ConfirmedAt { get; init; }

    public static TotpConfirmResult Success(IReadOnlyList<string> recoveryCodes, DateTimeOffset confirmedAt) =>
        new()
        {
            Succeeded = true,
            FailureReason = TotpConfirmFailureReason.None,
            RecoveryCodes = recoveryCodes,
            ConfirmedAt = confirmedAt,
        };

    public static TotpConfirmResult Failure(TotpConfirmFailureReason reason) =>
        new() { Succeeded = false, FailureReason = reason };
}

/// <summary>Public enrollment status of a subject's TOTP authenticator and recovery codes.</summary>
[PublicAPI]
public sealed record TotpStatus
{
    /// <summary>Whether the subject has a confirmed authenticator enabled.</summary>
    public required bool IsEnrolled { get; init; }

    /// <summary>Whether the subject has an active (unexpired) pending setup awaiting confirmation.</summary>
    public required bool HasPendingSetup { get; init; }

    /// <summary>Store-clock instant when the authenticator was confirmed, if enrolled.</summary>
    public DateTimeOffset? ConfirmedAt { get; init; }

    /// <summary>Store-clock instant when an active pending setup expires, if any.</summary>
    public DateTimeOffset? PendingSetupExpiresAt { get; init; }

    /// <summary>Number of unused recovery codes remaining for the subject.</summary>
    public required int RemainingRecoveryCodes { get; init; }
}

/// <summary>Store-level authenticator row including the encrypted secret frame (never exposed on public status).</summary>
[PublicAPI]
public sealed record TotpAuthenticatorStoreRecord
{
    public required string SubjectId { get; init; }
    public string? TenantId { get; init; }

    /// <summary>
    /// Immutable identifier of this specific enrollment secret, regenerated on every replacement so confirmation and
    /// step advancement can never target a superseded or re-enrolled secret.
    /// </summary>
    public required Guid EnrollmentId { get; init; }
    public required ReadOnlyMemory<byte> EncryptedSecret { get; init; }
    public required DateTimeOffset SetupAt { get; init; }
    public DateTimeOffset? ConfirmedAt { get; init; }
    public Guid? SetupSessionId { get; init; }
    public long? LastUsedStep { get; init; }

    /// <summary>Store-clock instant observed when this record was read or written, used for setup-expiry checks.</summary>
    public DateTimeOffset StoreNow { get; init; }

    public bool IsConfirmed => ConfirmedAt.HasValue;
}

/// <summary>Store-level request to insert or replace a pending (unconfirmed) authenticator row.</summary>
[PublicAPI]
public sealed record TotpStorePendingRequest
{
    public required string SubjectId { get; init; }
    public string? TenantId { get; init; }
    public required Guid EnrollmentId { get; init; }
    public required ReadOnlyMemory<byte> EncryptedSecret { get; init; }
    public Guid? SetupSessionId { get; init; }
}

/// <summary>Outcome of atomically beginning or resuming a pending TOTP setup.</summary>
[PublicAPI]
public enum TotpPendingUpsertStatus
{
    /// <summary>The subject already has a confirmed authenticator; nothing was modified.</summary>
    AlreadyConfirmed = 0,

    /// <summary>A new or replaced pending setup row was persisted.</summary>
    Created = 1,

    /// <summary>An existing unexpired pending setup created by the same session was returned unchanged.</summary>
    Reused = 2,
}

/// <summary>Atomic result of <see cref="ITotpStore.BeginOrReusePendingAsync"/>.</summary>
[PublicAPI]
public sealed record TotpPendingUpsertResult
{
    public required TotpPendingUpsertStatus Status { get; init; }
    public TotpAuthenticatorStoreRecord? Record { get; init; }
}

/// <summary>Atomic result of consuming one single-use recovery code against a confirmed enrollment.</summary>
[PublicAPI]
public sealed record TotpRecoveryCodeConsumeResult
{
    public required string SubjectId { get; init; }
    public string? TenantId { get; init; }
    public required Guid EnrollmentId { get; init; }
}
