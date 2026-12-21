// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.Checks;
using Headless.Encryption;
using Headless.Sql;
using Microsoft.Extensions.Options;

namespace Headless.Authentication;

internal sealed class TotpService(
    ITotpStore store,
    IFieldEncryptor fieldEncryptor,
    TimeProvider timeProvider,
    IOptionsMonitor<TotpOptions> optionsMonitor
) : ITotpService
{
    private readonly ITotpStore _store = Argument.IsNotNull(store);
    private readonly IFieldEncryptor _fieldEncryptor = Argument.IsNotNull(fieldEncryptor);
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);
    private readonly IOptionsMonitor<TotpOptions> _optionsMonitor = Argument.IsNotNull(optionsMonitor);

    public async Task<TotpSetupResult> BeginSetupAsync(
        TotpSetupRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        _ValidateSubjectId(request.SubjectId);
        Argument.IsNotNullOrWhiteSpace(request.AccountLabel);
        _ValidateTenantId(request.TenantId);

        var options = _optionsMonitor.CurrentValue;
        var issuer = string.IsNullOrWhiteSpace(request.Issuer) ? options.Issuer : request.Issuer.Trim();

        if (issuer.Contains(':', StringComparison.Ordinal))
        {
            throw new ArgumentException("The TOTP issuer must not contain ':'.", nameof(request));
        }

        var setupLifetime = SqlPortable.Truncate(options.SetupLifetime);
        var existing = await _store.GetAsync(request.SubjectId, cancellationToken).ConfigureAwait(false);

        if (existing is { IsConfirmed: true })
        {
            throw new InvalidOperationException(
                "A confirmed TOTP authenticator already exists for this subject. Disable it before enrolling a new one."
            );
        }

        // Reuse an unexpired pending secret only for the same session (e.g., page reload while scanning QR);
        // another session gets a fresh secret so it cannot observe the key the owner is scanning.
        if (
            existing is not null
            && request.SessionId is { } sessionId
            && existing.SetupSessionId == sessionId
            && existing.SetupAt + setupLifetime > existing.StoreNow
        )
        {
            var decrypted = await _DecryptSecretAsync(
                    existing.EncryptedSecret,
                    request.SubjectId,
                    options,
                    cancellationToken
                )
                .ConfigureAwait(false);

            return new TotpSetupResult
            {
                SharedKey = decrypted,
                ProvisioningUri = TotpAlgorithm.BuildProvisioningUri(issuer, request.AccountLabel, decrypted),
                ExpiresAt = existing.SetupAt + setupLifetime,
                ReusedPendingSetup = true,
            };
        }

        var sharedKey = TotpAlgorithm.NewSharedKey();
        var encrypted = await _EncryptSecretAsync(sharedKey, request.SubjectId, options, cancellationToken)
            .ConfigureAwait(false);

        var stored = await _store
            .UpsertPendingAsync(
                new TotpStorePendingRequest
                {
                    SubjectId = request.SubjectId,
                    TenantId = request.TenantId,
                    EncryptedSecret = encrypted,
                    SetupSessionId = request.SessionId,
                },
                cancellationToken
            )
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                "A confirmed TOTP authenticator already exists for this subject. Disable it before enrolling a new one."
            );

        return new TotpSetupResult
        {
            SharedKey = sharedKey,
            ProvisioningUri = TotpAlgorithm.BuildProvisioningUri(issuer, request.AccountLabel, sharedKey),
            ExpiresAt = stored.SetupAt + setupLifetime,
            ReusedPendingSetup = false,
        };
    }

    public async Task<TotpConfirmResult> ConfirmSetupAsync(
        string subjectId,
        string code,
        CancellationToken cancellationToken = default
    )
    {
        _ValidateSubjectId(subjectId);

        if (string.IsNullOrWhiteSpace(code))
        {
            return TotpConfirmResult.Failure(TotpConfirmFailureReason.InvalidCode);
        }

        var options = _optionsMonitor.CurrentValue;
        var setupLifetime = SqlPortable.Truncate(options.SetupLifetime);
        var existing = await _store.GetAsync(subjectId, cancellationToken).ConfigureAwait(false);

        if (existing is null)
        {
            return TotpConfirmResult.Failure(TotpConfirmFailureReason.NotFound);
        }

        if (existing.IsConfirmed)
        {
            return TotpConfirmResult.Failure(TotpConfirmFailureReason.AlreadyConfirmed);
        }

        if (existing.SetupAt + setupLifetime <= existing.StoreNow)
        {
            return TotpConfirmResult.Failure(TotpConfirmFailureReason.SetupExpired);
        }

        var now = _timeProvider.GetUtcNow();

        var sharedKey = await _DecryptSecretAsync(existing.EncryptedSecret, subjectId, options, cancellationToken)
            .ConfigureAwait(false);
        var matchedStep = TotpAlgorithm.Verify(sharedKey, code, now, options.AllowedDriftSteps);

        if (matchedStep is null)
        {
            return TotpConfirmResult.Failure(TotpConfirmFailureReason.InvalidCode);
        }

        var recoveryCodes = TotpAlgorithm.GenerateRecoveryCodes(
            options.RecoveryCodeCount,
            options.RecoveryCodeLength,
            options.RecoveryCodeGroupLength
        );
        var hashes = _HashRecoveryCodes(subjectId, recoveryCodes);

        var confirmedAt = await _store
            .TryConfirmAsync(subjectId, matchedStep.Value, hashes, setupLifetime, cancellationToken)
            .ConfigureAwait(false);

        if (confirmedAt is null)
        {
            var latest = await _store.GetAsync(subjectId, cancellationToken).ConfigureAwait(false);

            if (latest is null)
            {
                return TotpConfirmResult.Failure(TotpConfirmFailureReason.NotFound);
            }

            if (latest.IsConfirmed)
            {
                return TotpConfirmResult.Failure(TotpConfirmFailureReason.AlreadyConfirmed);
            }

            return TotpConfirmResult.Failure(TotpConfirmFailureReason.SetupExpired);
        }

        return TotpConfirmResult.Success(recoveryCodes, confirmedAt.Value);
    }

    public async Task<IReadOnlyList<string>?> RegenerateRecoveryCodesAsync(
        string subjectId,
        CancellationToken cancellationToken = default
    )
    {
        _ValidateSubjectId(subjectId);

        var options = _optionsMonitor.CurrentValue;
        var recoveryCodes = TotpAlgorithm.GenerateRecoveryCodes(
            options.RecoveryCodeCount,
            options.RecoveryCodeLength,
            options.RecoveryCodeGroupLength
        );
        var hashes = _HashRecoveryCodes(subjectId, recoveryCodes);

        var replaced = await _store
            .ReplaceRecoveryCodesAsync(subjectId, hashes, cancellationToken)
            .ConfigureAwait(false);

        return replaced ? recoveryCodes : null;
    }

    public Task<bool> DisableAsync(string subjectId, CancellationToken cancellationToken = default)
    {
        _ValidateSubjectId(subjectId);

        return _store.DisableAsync(subjectId, cancellationToken);
    }

    public async Task<TotpStatus> GetStatusAsync(string subjectId, CancellationToken cancellationToken = default)
    {
        _ValidateSubjectId(subjectId);

        var options = _optionsMonitor.CurrentValue;
        var setupLifetime = SqlPortable.Truncate(options.SetupLifetime);
        var existing = await _store.GetAsync(subjectId, cancellationToken).ConfigureAwait(false);

        if (existing is null)
        {
            return new TotpStatus
            {
                IsEnrolled = false,
                HasPendingSetup = false,
                RemainingRecoveryCodes = 0,
            };
        }

        var pendingExpiresAt = existing.IsConfirmed ? (DateTimeOffset?)null : existing.SetupAt + setupLifetime;
        var hasPendingSetup = !existing.IsConfirmed && pendingExpiresAt > existing.StoreNow;
        var remaining = existing.IsConfirmed
            ? await _store.CountRecoveryCodesAsync(subjectId, cancellationToken).ConfigureAwait(false)
            : 0;

        return new TotpStatus
        {
            IsEnrolled = existing.IsConfirmed,
            HasPendingSetup = hasPendingSetup,
            ConfirmedAt = existing.ConfirmedAt,
            PendingSetupExpiresAt = hasPendingSetup ? pendingExpiresAt : null,
            RemainingRecoveryCodes = remaining,
        };
    }

    internal static FieldContext CreateFieldContext(TotpOptions options, string subjectId) =>
        new(options.EncryptionPurpose) { Scope = options.EncryptionScope, Binding = Encoding.UTF8.GetBytes(subjectId) };

    private async Task<ReadOnlyMemory<byte>> _EncryptSecretAsync(
        string sharedKey,
        string subjectId,
        TotpOptions options,
        CancellationToken cancellationToken
    )
    {
        var encrypted = await _fieldEncryptor
            .EncryptAsync(sharedKey, CreateFieldContext(options, subjectId), cancellationToken)
            .ConfigureAwait(false);

        return encrypted.ToArray();
    }

    private Task<string> _DecryptSecretAsync(
        ReadOnlyMemory<byte> encryptedSecret,
        string subjectId,
        TotpOptions options,
        CancellationToken cancellationToken
    )
    {
        var frame = EncryptedValue.FromBytes(encryptedSecret.Span);
        return _fieldEncryptor
            .DecryptStringAsync(frame, CreateFieldContext(options, subjectId), cancellationToken)
            .AsTask();
    }

    private static ReadOnlyMemory<byte>[] _HashRecoveryCodes(string subjectId, IReadOnlyList<string> codes)
    {
        var hashes = new ReadOnlyMemory<byte>[codes.Count];

        for (var i = 0; i < codes.Count; i++)
        {
            hashes[i] = TotpAlgorithm.HashRecoveryCode(subjectId, codes[i]);
        }

        return hashes;
    }

    private static void _ValidateSubjectId(string subjectId)
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);
        Argument.IsPortableKey(subjectId);
        Argument.IsLessThanOrEqualTo(subjectId.Length, TotpFieldLimits.SubjectIdMaxLength);
    }

    private static void _ValidateTenantId(string? tenantId)
    {
        if (tenantId is null)
        {
            return;
        }

        Argument.IsNotNullOrWhiteSpace(tenantId);
        Argument.IsPortableKey(tenantId);
        Argument.IsLessThanOrEqualTo(tenantId.Length, TotpFieldLimits.TenantIdMaxLength);
    }
}
