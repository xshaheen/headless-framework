// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace Headless.Authentication.Identity;

/// <summary>
/// Verifies an RFC 6238 TOTP authenticator code via <see cref="UserManager{TUser}"/> with replay protection inside
/// the validity window. Issues no sessions or tokens.
/// </summary>
internal sealed class IdentityTotpCredentialVerifier<TUser>(
    UserManager<TUser> userManager,
    IIdentitySubjectMapper<TUser> subjectMapper,
    ITotpReplayGuard replayGuard,
    TimeProvider timeProvider,
    IOptionsMonitor<IdentityVerifierOptions> optionsMonitor,
    string? optionsName = null
) : ICredentialVerifier<TotpCredential>
    where TUser : class
{
    private readonly UserManager<TUser> _userManager = Argument.IsNotNull(userManager);
    private readonly IIdentitySubjectMapper<TUser> _subjectMapper = Argument.IsNotNull(subjectMapper);
    private readonly ITotpReplayGuard _replayGuard = Argument.IsNotNull(replayGuard);
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);
    private readonly IOptionsMonitor<IdentityVerifierOptions> _optionsMonitor = Argument.IsNotNull(optionsMonitor);
    private readonly string _optionsName = string.IsNullOrWhiteSpace(optionsName) ? Options.DefaultName : optionsName;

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

        var user = await _userManager.FindByIdAsync(credential.SubjectId).ConfigureAwait(false);

        if (user is null)
        {
            return CredentialVerificationResult.Failure(CredentialVerificationFailureReason.InvalidCredentials);
        }

        if (_userManager.SupportsUserLockout && await _userManager.IsLockedOutAsync(user).ConfigureAwait(false))
        {
            return CredentialVerificationResult.Failure(CredentialVerificationFailureReason.LockedOut);
        }

        var normalizedCode = credential
            .Code.Replace(" ", "", StringComparison.Ordinal)
            .Replace("-", "", StringComparison.Ordinal);

        var valid = await _userManager
            .VerifyTwoFactorTokenAsync(user, _userManager.Options.Tokens.AuthenticatorTokenProvider, normalizedCode)
            .ConfigureAwait(false);

        if (!valid)
        {
            if (
                _userManager.SupportsUserLockout
                && await _userManager.GetLockoutEnabledAsync(user).ConfigureAwait(false)
            )
            {
                await _userManager.AccessFailedAsync(user).ConfigureAwait(false);

                if (await _userManager.IsLockedOutAsync(user).ConfigureAwait(false))
                {
                    return CredentialVerificationResult.Failure(CredentialVerificationFailureReason.LockedOut);
                }
            }

            return CredentialVerificationResult.Failure(CredentialVerificationFailureReason.InvalidCredentials);
        }

        var options = _optionsMonitor.Get(_optionsName);

        if (options.EnableTotpReplayProtection)
        {
            var resolvedUserId = await _userManager.GetUserIdAsync(user).ConfigureAwait(false);
            var canonicalCode = int.TryParse(
                normalizedCode,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var numericCode
            )
                ? numericCode.ToString("D6", CultureInfo.InvariantCulture)
                : normalizedCode;
            var replaySubject = string.IsNullOrEmpty(_optionsName)
                ? resolvedUserId
                : $"{_optionsName}:{resolvedUserId}";

            var acquired = await _replayGuard
                .TryAcquireAsync(replaySubject, canonicalCode, options.TotpReplayWindow, cancellationToken)
                .ConfigureAwait(false);

            if (!acquired)
            {
                return CredentialVerificationResult.Failure(
                    CredentialVerificationFailureReason.ReplayDetected,
                    "This TOTP code has already been used inside the current validity window."
                );
            }
        }

        // TOTP on its own proves one possession factor (AAL1); combining it with a knowledge or inherence factor on
        // the session elevates the session's assurance level to AAL2 and emits "mfa".
        var now = _timeProvider.GetUtcNow();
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

        var subject = await _subjectMapper.MapAsync(user, proofs, context, cancellationToken).ConfigureAwait(false);
        return CredentialVerificationResult.Success(subject);
    }
}
