// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;

namespace Headless.Authentication.Identity;

/// <summary>
/// Verifies a WebAuthn / FIDO2 passkey assertion through <see cref="IPasskeyHandler{TUser}"/> or
/// <see cref="SignInManager{TUser}"/>, persists updated signature counters, and emits assurance proofs. Issues no
/// sessions or tokens.
/// </summary>
internal sealed class IdentityPasskeyCredentialVerifier<TUser>(
    UserManager<TUser> userManager,
    IIdentitySubjectMapper<TUser> subjectMapper,
    TimeProvider timeProvider,
    IPasskeyHandler<TUser>? passkeyHandler = null,
    SignInManager<TUser>? signInManager = null,
    IHttpContextAccessor? httpContextAccessor = null
) : ICredentialVerifier<PasskeyCredential>
    where TUser : class
{
    private readonly UserManager<TUser> _userManager = Argument.IsNotNull(userManager);
    private readonly IIdentitySubjectMapper<TUser> _subjectMapper = Argument.IsNotNull(subjectMapper);
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);
    private readonly IPasskeyHandler<TUser>? _passkeyHandler = passkeyHandler;
    private readonly SignInManager<TUser>? _signInManager = signInManager;
    private readonly IHttpContextAccessor? _httpContextAccessor = httpContextAccessor;

    public async Task<CredentialVerificationResult> VerifyAsync(
        PasskeyCredential credential,
        CredentialVerificationContext context,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(credential);
        Argument.IsNotNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(credential.CredentialJson))
        {
            return CredentialVerificationResult.Failure(CredentialVerificationFailureReason.InvalidCredentials);
        }

        PasskeyAssertionResult<TUser> assertionResult;

        if (credential.AssertionState is not null && _passkeyHandler is not null)
        {
            var httpContext = _httpContextAccessor?.HttpContext ?? new DefaultHttpContext();
            assertionResult = await _passkeyHandler
                .PerformAssertionAsync(
                    new PasskeyAssertionContext
                    {
                        HttpContext = httpContext,
                        CredentialJson = credential.CredentialJson,
                        AssertionState = credential.AssertionState,
                    }
                )
                .ConfigureAwait(false);
        }
        else if (_signInManager is not null)
        {
            assertionResult = await _signInManager
                .PerformPasskeyAssertionAsync(credential.CredentialJson)
                .ConfigureAwait(false);
        }
        else
        {
            return CredentialVerificationResult.Failure(
                CredentialVerificationFailureReason.Unavailable,
                "Passkey verification requires IPasskeyHandler<TUser> (with AssertionState) or SignInManager<TUser>."
            );
        }

        if (!assertionResult.Succeeded || assertionResult.User is null || assertionResult.Passkey is null)
        {
            return CredentialVerificationResult.Failure(
                CredentialVerificationFailureReason.InvalidCredentials,
                assertionResult.Failure?.Message
            );
        }

        var user = assertionResult.User;

        if (_signInManager is not null && !await _signInManager.CanSignInAsync(user).ConfigureAwait(false))
        {
            return CredentialVerificationResult.Failure(CredentialVerificationFailureReason.NotAllowed);
        }

        if (_userManager.SupportsUserLockout && await _userManager.IsLockedOutAsync(user).ConfigureAwait(false))
        {
            var retryAfter = await IdentitySecondFactorHelper
                .GetRetryAfterAsync(_userManager, user, _timeProvider)
                .ConfigureAwait(false);
            return CredentialVerificationResult.Failure(
                CredentialVerificationFailureReason.LockedOut,
                retryAfter: retryAfter
            );
        }

        // Persist updated passkey sign count / metadata.
        var updateResult = await _userManager
            .AddOrUpdatePasskeyAsync(user, assertionResult.Passkey)
            .ConfigureAwait(false);

        if (!updateResult.Succeeded)
        {
            return CredentialVerificationResult.Failure(
                CredentialVerificationFailureReason.Unavailable,
                "Failed to persist updated passkey assertion state."
            );
        }

        // User-verified passkeys satisfy AAL2 (multi-factor); hardware-attestation AAL3 requires explicit attestation
        // trust policy beyond IsBackupEligible. Key-storage descriptors (hwk/swk) are metadata and never count as a
        // second factor.
        var passkey = assertionResult.Passkey;
        var now = _timeProvider.GetUtcNow();
        var assurance = passkey.IsUserVerified ? AssuranceLevel.Aal2 : AssuranceLevel.Aal1;

        AuthenticationMethodProof[] proofs =
        [
            new AuthenticationMethodProof
            {
                Method = AuthenticationMethodNames.Fido,
                AssuranceLevel = assurance,
                ProvedAt = now,
                Category = passkey.IsUserVerified
                    ? AuthenticationFactorCategory.MultiFactor
                    : AuthenticationFactorCategory.Possession,
            },
            new AuthenticationMethodProof
            {
                Method = passkey.IsBackupEligible
                    ? AuthenticationMethodNames.SoftwareKey
                    : AuthenticationMethodNames.HardwareKey,
                AssuranceLevel = AssuranceLevel.None,
                ProvedAt = now,
                Category = AuthenticationFactorCategory.Metadata,
            },
        ];

        var subject = await _subjectMapper.MapAsync(user, proofs, context, cancellationToken).ConfigureAwait(false);
        return CredentialVerificationResult.Success(subject);
    }
}
