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
    SignInManager<TUser>? signInManager = null,
    string? optionsName = null
) : ICredentialVerifier<TotpCredential>
    where TUser : class
{
    private readonly UserManager<TUser> _userManager = Argument.IsNotNull(userManager);
    private readonly IIdentitySubjectMapper<TUser> _subjectMapper = Argument.IsNotNull(subjectMapper);
    private readonly ITotpReplayGuard _replayGuard = Argument.IsNotNull(replayGuard);
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);
    private readonly IOptionsMonitor<IdentityVerifierOptions> _optionsMonitor = Argument.IsNotNull(optionsMonitor);
    private readonly SignInManager<TUser>? _signInManager = signInManager;
    private readonly string _optionsName = string.IsNullOrWhiteSpace(optionsName) ? Options.DefaultName : optionsName;

    public Task<CredentialVerificationResult> VerifyAsync(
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
            return Task.FromResult(
                CredentialVerificationResult.Failure(CredentialVerificationFailureReason.InvalidCredentials)
            );
        }

        return IdentitySecondFactorHelper.VerifyAsync(
            credential.SubjectId,
            (user, resolvedUserId) => _VerifyTotpCoreAsync(user, resolvedUserId, credential.Code, cancellationToken),
            _userManager,
            _subjectMapper,
            _timeProvider,
            _signInManager,
            context,
            cancellationToken
        );
    }

    private async Task<CredentialVerificationResult> _VerifyTotpCoreAsync(
        TUser user,
        string resolvedUserId,
        string code,
        CancellationToken cancellationToken
    )
    {
        var normalizedCode = TotpAlgorithm.NormalizeCode(code);

        // Refuse non-digit variants before Identity sees them because AuthenticatorTokenProvider parses with
        // NumberStyles.Integer (accepting signs and whitespace that would otherwise bypass replay canonicalization).
        if (normalizedCode.Length == 0 || !_IsAllAsciiDigits(normalizedCode))
        {
            return CredentialVerificationResult.Failure(CredentialVerificationFailureReason.InvalidCredentials);
        }

        var valid = await _userManager
            .VerifyTwoFactorTokenAsync(user, _userManager.Options.Tokens.AuthenticatorTokenProvider, normalizedCode)
            .ConfigureAwait(false);

        if (!valid)
        {
            return CredentialVerificationResult.Failure(CredentialVerificationFailureReason.InvalidCredentials);
        }

        var options = _optionsMonitor.Get(_optionsName);

        if (options.EnableTotpReplayProtection)
        {
            var canonicalCode = _CanonicalizeReplayCode(normalizedCode);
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

        return CredentialVerificationResult.Success(
            new VerifiedSubject { SubjectId = resolvedUserId, Proofs = proofs }
        );
    }

    private static bool _IsAllAsciiDigits(string value)
    {
        foreach (var ch in value)
        {
            if (!char.IsAsciiDigit(ch))
            {
                return false;
            }
        }

        return true;
    }

    private static string _CanonicalizeReplayCode(string digits)
    {
        if (int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var numericCode))
        {
            return numericCode.ToString("D6", CultureInfo.InvariantCulture);
        }

        var trimmed = digits.TrimStart('0');
        return trimmed.Length == 0 ? "0" : trimmed;
    }
}
