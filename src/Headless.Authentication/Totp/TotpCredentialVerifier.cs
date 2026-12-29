// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication.Internal;
using Headless.Checks;
using Headless.Encryption;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Authentication;

/// <summary>
/// Verifies an RFC 6238 TOTP code against a subject's encrypted authenticator secret stored in
/// <see cref="ITotpStore"/> and enforces enrollment-bound monotonic time-step usage (RFC 6238 §5.2). Issues no
/// sessions or tokens.
/// </summary>
internal sealed class TotpCredentialVerifier(
    ITotpStore store,
    IFieldEncryptor fieldEncryptor,
    TimeProvider timeProvider,
    IOptionsMonitor<TotpOptions> optionsMonitor
) : ICredentialVerifier<TotpCredential>
{
    internal static readonly Func<IServiceProvider, ICredentialVerifier<TotpCredential>> DefaultFactory = static sp =>
        sp.GetRequiredService<TotpCredentialVerifier>();

    private readonly ITotpStore _store = Argument.IsNotNull(store);
    private readonly IFieldEncryptor _fieldEncryptor = Argument.IsNotNull(fieldEncryptor);
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);
    private readonly IOptionsMonitor<TotpOptions> _optionsMonitor = Argument.IsNotNull(optionsMonitor);

    public async Task<CredentialVerificationResult> VerifyAsync(
        TotpCredential credential,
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

        var authenticator = await _store.GetAsync(subjectId, cancellationToken).ConfigureAwait(false);

        if (
            authenticator is not { IsConfirmed: true }
            || (
                context.TenantId is not null
                && !string.Equals(authenticator.TenantId, context.TenantId, StringComparison.Ordinal)
            )
        )
        {
            return CredentialVerificationResult.Failure(CredentialVerificationFailureReason.InvalidCredentials);
        }

        var options = _optionsMonitor.CurrentValue;
        var frame = EncryptedValue.FromBytes(authenticator.EncryptedSecret.Span);
        var sharedKey = await _fieldEncryptor
            .DecryptStringAsync(frame, TotpService.CreateFieldContext(options, subjectId), cancellationToken)
            .ConfigureAwait(false);

        var now = _timeProvider.GetUtcNow();
        var matchedStep = TotpAlgorithm.Verify(sharedKey, credential.Code, now, options.AllowedDriftSteps);

        if (matchedStep is null)
        {
            return CredentialVerificationResult.Failure(CredentialVerificationFailureReason.InvalidCredentials);
        }

        // Bind step advancement to authenticator.EnrollmentId so a concurrent disable + re-enrollment can never have
        // its step advanced by a code from the previous secret.
        var advanced = await _store
            .TryAdvanceStepAsync(subjectId, authenticator.EnrollmentId, matchedStep.Value, cancellationToken)
            .ConfigureAwait(false);

        if (!advanced)
        {
            var latest = await _store.GetAsync(subjectId, cancellationToken).ConfigureAwait(false);

            if (latest is not { IsConfirmed: true } || latest.EnrollmentId != authenticator.EnrollmentId)
            {
                return CredentialVerificationResult.Failure(CredentialVerificationFailureReason.InvalidCredentials);
            }

            return CredentialVerificationResult.Failure(
                CredentialVerificationFailureReason.ReplayDetected,
                "This TOTP code has already been used or superseded by a newer time step."
            );
        }

        AuthenticationMethodProof[] proofs =
        [
            new AuthenticationMethodProof
            {
                Method = AuthenticationMethodNames.Totp,
                AssuranceLevel = AssuranceLevel.Aal1,
                ProvedAt = now,
                Category = AuthenticationFactorCategory.Possession,
            },
        ];

        return CredentialVerificationResult.Success(
            new VerifiedSubject
            {
                SubjectId = subjectId,
                TenantId = authenticator.TenantId ?? context.TenantId,
                Proofs = proofs,
            }
        );
    }
}
