// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace Headless.Authentication.Identity;

/// <summary>
/// Verifies a password credential against ASP.NET Core Identity (<see cref="UserManager{TUser}"/>) with lockout and
/// sign-in eligibility checks. Issues no sessions or tokens.
/// </summary>
internal sealed class IdentityPasswordCredentialVerifier<TUser>(
    UserManager<TUser> userManager,
    IIdentityUserLookup<TUser> userLookup,
    IIdentitySubjectMapper<TUser> subjectMapper,
    TimeProvider timeProvider,
    IOptions<IdentityVerifierOptions> optionsAccessor,
    SignInManager<TUser>? signInManager = null
) : ICredentialVerifier<PasswordCredential>
    where TUser : class
{
    private readonly UserManager<TUser> _userManager = Argument.IsNotNull(userManager);
    private readonly IIdentityUserLookup<TUser> _userLookup = Argument.IsNotNull(userLookup);
    private readonly IIdentitySubjectMapper<TUser> _subjectMapper = Argument.IsNotNull(subjectMapper);
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);
    private readonly IdentityVerifierOptions _options = Argument.IsNotNull(optionsAccessor).Value;
    private readonly SignInManager<TUser>? _signInManager = signInManager;

    public async Task<CredentialVerificationResult> VerifyAsync(
        PasswordCredential credential,
        CredentialVerificationContext context,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(credential);
        Argument.IsNotNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(credential.Identifier) || string.IsNullOrEmpty(credential.Password))
        {
            return CredentialVerificationResult.Failure(CredentialVerificationFailureReason.InvalidCredentials);
        }

        var user = await _userLookup
            .FindByIdentifierAsync(credential.Identifier, context, cancellationToken)
            .ConfigureAwait(false);

        if (user is null)
        {
            return CredentialVerificationResult.Failure(CredentialVerificationFailureReason.InvalidCredentials);
        }

        if (_signInManager is not null && !await _signInManager.CanSignInAsync(user).ConfigureAwait(false))
        {
            return CredentialVerificationResult.Failure(CredentialVerificationFailureReason.NotAllowed);
        }

        if (_userManager.SupportsUserLockout && await _userManager.IsLockedOutAsync(user).ConfigureAwait(false))
        {
            var lockoutEnd = await _userManager.GetLockoutEndDateAsync(user).ConfigureAwait(false);
            var retryAfter = lockoutEnd.HasValue ? lockoutEnd.Value - _timeProvider.GetUtcNow() : (TimeSpan?)null;

            if (retryAfter is { } r && r < TimeSpan.Zero)
            {
                retryAfter = TimeSpan.Zero;
            }

            return CredentialVerificationResult.Failure(
                CredentialVerificationFailureReason.LockedOut,
                retryAfter: retryAfter
            );
        }

        var passwordValid = await _userManager.CheckPasswordAsync(user, credential.Password).ConfigureAwait(false);

        if (!passwordValid)
        {
            if (
                _options.LockoutOnPasswordFailure
                && _userManager.SupportsUserLockout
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

        if (_userManager.SupportsUserLockout)
        {
            await _userManager.ResetAccessFailedCountAsync(user).ConfigureAwait(false);
        }

        var now = _timeProvider.GetUtcNow();
        AuthenticationMethodProof[] proofs =
        [
            new AuthenticationMethodProof
            {
                Method = AuthenticationMethodNames.Password,
                AssuranceLevel = AssuranceLevel.Aal1,
                ProvedAt = now,
            },
        ];

        var subject = await _subjectMapper.MapAsync(user, proofs, context, cancellationToken).ConfigureAwait(false);
        return CredentialVerificationResult.Success(subject);
    }
}
