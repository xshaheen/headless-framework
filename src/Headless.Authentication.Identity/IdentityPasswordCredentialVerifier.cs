// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using Headless.Checks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace Headless.Authentication.Identity;

/// <summary>
/// Verifies a password credential against ASP.NET Core Identity (<see cref="UserManager{TUser}"/>) with constant-path
/// decoy hashing, lockout, and sign-in eligibility checks. Issues no sessions or tokens.
/// </summary>
internal sealed class IdentityPasswordCredentialVerifier<TUser>(
    UserManager<TUser> userManager,
    IIdentityUserLookup<TUser> userLookup,
    IIdentitySubjectMapper<TUser> subjectMapper,
    TimeProvider timeProvider,
    IOptionsMonitor<IdentityVerifierOptions> optionsMonitor,
    SignInManager<TUser>? signInManager = null,
    string? optionsName = null,
    ITotpStore? totpStore = null
) : ICredentialVerifier<PasswordCredential>
    where TUser : class
{
    private const string _DecoyPassword = "headless-decoy-password-constant-time-padding-9f3c7a";
    private static readonly ConditionalWeakTable<IPasswordHasher<TUser>, string> _DecoyHashes = [];
    private static readonly Lazy<string> _FallbackDecoyHash = new(static () =>
        new PasswordHasher<object>().HashPassword(new object(), _DecoyPassword)
    );
    private static readonly PasswordHasher<object> _FallbackHasher = new();

    private readonly UserManager<TUser> _userManager = Argument.IsNotNull(userManager);
    private readonly IIdentityUserLookup<TUser> _userLookup = Argument.IsNotNull(userLookup);
    private readonly IIdentitySubjectMapper<TUser> _subjectMapper = Argument.IsNotNull(subjectMapper);
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);
    private readonly IOptionsMonitor<IdentityVerifierOptions> _optionsMonitor = Argument.IsNotNull(optionsMonitor);
    private readonly SignInManager<TUser>? _signInManager = signInManager;
    private readonly string _optionsName = string.IsNullOrWhiteSpace(optionsName) ? Options.DefaultName : optionsName;
    private readonly ITotpStore? _totpStore = totpStore;

    public async Task<CredentialVerificationResult> VerifyAsync(
        PasswordCredential credential,
        CredentialVerificationContext context,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(credential);
        Argument.IsNotNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        var hasSubjectId = !string.IsNullOrWhiteSpace(credential.SubjectId);
        var hasIdentifier = !string.IsNullOrWhiteSpace(credential.Identifier);

        if ((!hasSubjectId && !hasIdentifier) || string.IsNullOrEmpty(credential.Password))
        {
            return CredentialVerificationResult.Failure(CredentialVerificationFailureReason.InvalidCredentials);
        }

        var user = hasSubjectId
            ? await _userManager.FindByIdAsync(credential.SubjectId!.Trim()).ConfigureAwait(false)
            : await _userLookup
                .FindByIdentifierAsync(credential.Identifier!.Trim(), context, cancellationToken)
                .ConfigureAwait(false);

        if (user is null)
        {
            _VerifyDecoyPassword(_userManager.PasswordHasher, credential.Password);
            return CredentialVerificationResult.Failure(CredentialVerificationFailureReason.InvalidCredentials);
        }

        var hasPassword = await _userManager.HasPasswordAsync(user).ConfigureAwait(false);

        if (!hasPassword)
        {
            _VerifyDecoyPassword(_userManager.PasswordHasher, credential.Password);
            return CredentialVerificationResult.Failure(CredentialVerificationFailureReason.InvalidCredentials);
        }

        // Verify the password before revealing lockout or sign-in eligibility so wrong passwords never act as a
        // user-existence or lockout oracle.
        var passwordValid = await _userManager.CheckPasswordAsync(user, credential.Password).ConfigureAwait(false);
        var options = _optionsMonitor.Get(_optionsName);

        if (!passwordValid)
        {
            if (
                options.LockoutOnPasswordFailure
                && _userManager.SupportsUserLockout
                && await _userManager.GetLockoutEnabledAsync(user).ConfigureAwait(false)
                && !await _userManager.IsLockedOutAsync(user).ConfigureAwait(false)
            )
            {
                await _userManager.AccessFailedAsync(user).ConfigureAwait(false);
            }

            return CredentialVerificationResult.Failure(CredentialVerificationFailureReason.InvalidCredentials);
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

        if (_signInManager is not null && !await _signInManager.CanSignInAsync(user).ConfigureAwait(false))
        {
            return CredentialVerificationResult.Failure(CredentialVerificationFailureReason.NotAllowed);
        }

        // Preserve failed-attempt counts for accounts with a second factor so knowing the password cannot reset the
        // lockout counter between second-factor guesses; the second factor's success clears it.
        if (
            _userManager.SupportsUserLockout
            && await _userManager.GetAccessFailedCountAsync(user).ConfigureAwait(false) > 0
            && !await _HasSecondFactorAsync(user, cancellationToken).ConfigureAwait(false)
        )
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
                Category = AuthenticationFactorCategory.Knowledge,
            },
        ];

        var subject = await _subjectMapper.MapAsync(user, proofs, context, cancellationToken).ConfigureAwait(false);
        return CredentialVerificationResult.Success(subject);
    }

    private async Task<bool> _HasSecondFactorAsync(TUser user, CancellationToken cancellationToken)
    {
        if (
            _userManager.SupportsUserTwoFactor
            && await _userManager.GetTwoFactorEnabledAsync(user).ConfigureAwait(false)
        )
        {
            return true;
        }

        if (_totpStore is not null)
        {
            var userId = await _userManager.GetUserIdAsync(user).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(userId) || userId.Length > TotpFieldLimits.SubjectIdMaxLength)
            {
                return false;
            }

            var record = await _totpStore.GetAsync(userId, cancellationToken).ConfigureAwait(false);
            return record is { IsConfirmed: true };
        }

        return _userManager.SupportsUserAuthenticatorKey
            && !string.IsNullOrEmpty(await _userManager.GetAuthenticatorKeyAsync(user).ConfigureAwait(false));
    }

    private static void _VerifyDecoyPassword(IPasswordHasher<TUser> hasher, string password)
    {
        try
        {
            var decoyHash = _DecoyHashes.GetValue(hasher, static h => h.HashPassword(default!, _DecoyPassword));
            _ = hasher.VerifyHashedPassword(default!, decoyHash, password);
        }
        catch (ArgumentNullException)
        {
            // Custom password hashers that reject a null user argument still incur a real PBKDF2 verification pass.
            _ = _FallbackHasher.VerifyHashedPassword(new object(), _FallbackDecoyHash.Value, password);
        }
        catch (NullReferenceException)
        {
            _ = _FallbackHasher.VerifyHashedPassword(new object(), _FallbackDecoyHash.Value, password);
        }
    }
}
