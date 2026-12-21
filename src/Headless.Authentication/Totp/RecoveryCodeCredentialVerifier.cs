// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Authentication;

/// <summary>
/// Verifies and atomically consumes a single-use MFA recovery code against <see cref="ITotpStore"/>. Issues no
/// sessions or tokens.
/// </summary>
internal sealed class RecoveryCodeCredentialVerifier(ITotpStore store, TimeProvider timeProvider)
    : ICredentialVerifier<RecoveryCodeCredential>
{
    private readonly ITotpStore _store = Argument.IsNotNull(store);
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);

    public async Task<CredentialVerificationResult> VerifyAsync(
        RecoveryCodeCredential credential,
        CredentialVerificationContext context,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(credential);
        Argument.IsNotNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(credential.SubjectId) || string.IsNullOrWhiteSpace(credential.Code))
        {
            return CredentialVerificationResult.Failure(CredentialVerificationFailureReason.InvalidCredentials);
        }

        var subjectId = credential.SubjectId.Trim();

        if (subjectId.Length > TotpFieldLimits.SubjectIdMaxLength)
        {
            return CredentialVerificationResult.Failure(CredentialVerificationFailureReason.InvalidCredentials);
        }

        var hash = TotpAlgorithm.HashRecoveryCode(subjectId, credential.Code);
        var consumed = await _store
            .TryConsumeRecoveryCodeAsync(subjectId, hash, cancellationToken)
            .ConfigureAwait(false);

        if (!consumed)
        {
            return CredentialVerificationResult.Failure(CredentialVerificationFailureReason.InvalidCredentials);
        }

        var authenticator = await _store.GetAsync(subjectId, cancellationToken).ConfigureAwait(false);
        var now = _timeProvider.GetUtcNow();

        AuthenticationMethodProof[] proofs =
        [
            new AuthenticationMethodProof
            {
                Method = AuthenticationMethodNames.RecoveryCode,
                AssuranceLevel = AssuranceLevel.Aal1,
                ProvedAt = now,
                Category = AuthenticationFactorCategory.Possession,
            },
        ];

        return CredentialVerificationResult.Success(
            new VerifiedSubject
            {
                SubjectId = subjectId,
                TenantId = authenticator?.TenantId ?? context.TenantId,
                Proofs = proofs,
            }
        );
    }
}
