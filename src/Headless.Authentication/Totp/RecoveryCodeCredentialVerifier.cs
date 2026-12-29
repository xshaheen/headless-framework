// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication.Internal;
using Headless.Checks;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Authentication;

/// <summary>
/// Verifies and atomically consumes a single-use MFA recovery code against <see cref="ITotpStore"/>, returning the
/// confirmed enrollment's tenant atomically with consumption. Issues no sessions or tokens.
/// </summary>
internal sealed class RecoveryCodeCredentialVerifier(ITotpStore store, TimeProvider timeProvider)
    : ICredentialVerifier<RecoveryCodeCredential>
{
    internal static readonly Func<IServiceProvider, ICredentialVerifier<RecoveryCodeCredential>> DefaultFactory =
        static sp => sp.GetRequiredService<RecoveryCodeCredentialVerifier>();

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

        if (!PortableField.IsValid(subjectId, TotpFieldLimits.SubjectIdMaxLength))
        {
            return CredentialVerificationResult.Failure(CredentialVerificationFailureReason.InvalidCredentials);
        }

        // Enforce tenant isolation before consuming a single-use recovery code so a mismatched tenant never burns
        // another tenant's code. Confirmed authenticator TenantId is immutable until re-enrollment replaces all codes.
        if (context.TenantId is not null)
        {
            var authenticator = await _store.GetAsync(subjectId, cancellationToken).ConfigureAwait(false);

            if (
                authenticator is not { IsConfirmed: true }
                || !string.Equals(authenticator.TenantId, context.TenantId, StringComparison.Ordinal)
            )
            {
                return CredentialVerificationResult.Failure(CredentialVerificationFailureReason.InvalidCredentials);
            }
        }

        var hash = TotpAlgorithm.HashRecoveryCode(subjectId, credential.Code);
        var consumed = await _store
            .TryConsumeRecoveryCodeAsync(subjectId, hash, cancellationToken)
            .ConfigureAwait(false);

        if (
            consumed is null
            || (
                context.TenantId is not null
                && !string.Equals(consumed.TenantId, context.TenantId, StringComparison.Ordinal)
            )
        )
        {
            return CredentialVerificationResult.Failure(CredentialVerificationFailureReason.InvalidCredentials);
        }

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
                SubjectId = consumed.SubjectId,
                TenantId = consumed.TenantId ?? context.TenantId,
                Proofs = proofs,
            }
        );
    }
}
