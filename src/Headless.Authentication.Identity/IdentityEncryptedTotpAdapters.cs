// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.AspNetCore.Identity;

namespace Headless.Authentication.Identity;

#pragma warning disable MA0048 // Topic file: paired Identity adapters for encrypted TOTP and single-use recovery codes.

/// <summary>
/// Wraps Headless's encrypted <see cref="TotpCredentialVerifier"/> with ASP.NET Core Identity user lookup,
/// lockout/eligibility checks, failed-attempt accounting, and <see cref="IIdentitySubjectMapper{TUser}"/> mapping.
/// </summary>
internal sealed class IdentityEncryptedTotpCredentialVerifier<TUser>(
    TotpCredentialVerifier innerVerifier,
    UserManager<TUser> userManager,
    IIdentitySubjectMapper<TUser> subjectMapper,
    TimeProvider timeProvider,
    SignInManager<TUser>? signInManager = null
) : ICredentialVerifier<TotpCredential>
    where TUser : class
{
    private readonly TotpCredentialVerifier _innerVerifier = Argument.IsNotNull(innerVerifier);
    private readonly UserManager<TUser> _userManager = Argument.IsNotNull(userManager);
    private readonly IIdentitySubjectMapper<TUser> _subjectMapper = Argument.IsNotNull(subjectMapper);
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);
    private readonly SignInManager<TUser>? _signInManager = signInManager;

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
            (_, resolvedUserId) =>
                _innerVerifier.VerifyAsync(
                    new TotpCredential { SubjectId = resolvedUserId, Code = credential.Code },
                    context,
                    cancellationToken
                ),
            _userManager,
            _subjectMapper,
            _timeProvider,
            _signInManager,
            context,
            cancellationToken
        );
    }
}

/// <summary>
/// Wraps Headless's atomic <see cref="RecoveryCodeCredentialVerifier"/> with ASP.NET Core Identity user lookup,
/// lockout/eligibility checks, failed-attempt accounting, and <see cref="IIdentitySubjectMapper{TUser}"/> mapping.
/// </summary>
internal sealed class IdentityRecoveryCodeCredentialVerifier<TUser>(
    RecoveryCodeCredentialVerifier innerVerifier,
    UserManager<TUser> userManager,
    IIdentitySubjectMapper<TUser> subjectMapper,
    TimeProvider timeProvider,
    SignInManager<TUser>? signInManager = null
) : ICredentialVerifier<RecoveryCodeCredential>
    where TUser : class
{
    private readonly RecoveryCodeCredentialVerifier _innerVerifier = Argument.IsNotNull(innerVerifier);
    private readonly UserManager<TUser> _userManager = Argument.IsNotNull(userManager);
    private readonly IIdentitySubjectMapper<TUser> _subjectMapper = Argument.IsNotNull(subjectMapper);
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);
    private readonly SignInManager<TUser>? _signInManager = signInManager;

    public Task<CredentialVerificationResult> VerifyAsync(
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
            return Task.FromResult(
                CredentialVerificationResult.Failure(CredentialVerificationFailureReason.InvalidCredentials)
            );
        }

        return IdentitySecondFactorHelper.VerifyAsync(
            credential.SubjectId,
            (_, resolvedUserId) =>
                _innerVerifier.VerifyAsync(
                    new RecoveryCodeCredential { SubjectId = resolvedUserId, Code = credential.Code },
                    context,
                    cancellationToken
                ),
            _userManager,
            _subjectMapper,
            _timeProvider,
            _signInManager,
            context,
            cancellationToken
        );
    }
}

internal static class IdentitySecondFactorHelper
{
    public static async Task<CredentialVerificationResult> VerifyAsync<TUser>(
        string subjectId,
        Func<TUser, string, Task<CredentialVerificationResult>> verifyCore,
        UserManager<TUser> userManager,
        IIdentitySubjectMapper<TUser> subjectMapper,
        TimeProvider timeProvider,
        SignInManager<TUser>? signInManager,
        CredentialVerificationContext context,
        CancellationToken cancellationToken
    )
        where TUser : class
    {
        var user = await userManager.FindByIdAsync(subjectId.Trim()).ConfigureAwait(false);

        if (user is null)
        {
            return CredentialVerificationResult.Failure(CredentialVerificationFailureReason.InvalidCredentials);
        }

        if (userManager.SupportsUserLockout && await userManager.IsLockedOutAsync(user).ConfigureAwait(false))
        {
            var retryAfter = await GetRetryAfterAsync(userManager, user, timeProvider).ConfigureAwait(false);
            return CredentialVerificationResult.Failure(
                CredentialVerificationFailureReason.LockedOut,
                retryAfter: retryAfter
            );
        }

        if (signInManager is not null && !await signInManager.CanSignInAsync(user).ConfigureAwait(false))
        {
            return CredentialVerificationResult.Failure(CredentialVerificationFailureReason.NotAllowed);
        }

        var resolvedUserId = await userManager.GetUserIdAsync(user).ConfigureAwait(false);
        var coreResult = await verifyCore(user, resolvedUserId).ConfigureAwait(false);

        if (!coreResult.Succeeded || coreResult.Subject is null)
        {
            if (
                coreResult.FailureReason == CredentialVerificationFailureReason.InvalidCredentials
                && userManager.SupportsUserLockout
                && await userManager.GetLockoutEnabledAsync(user).ConfigureAwait(false)
            )
            {
                await userManager.AccessFailedAsync(user).ConfigureAwait(false);

                if (await userManager.IsLockedOutAsync(user).ConfigureAwait(false))
                {
                    var retryAfter = await GetRetryAfterAsync(userManager, user, timeProvider).ConfigureAwait(false);
                    return CredentialVerificationResult.Failure(
                        CredentialVerificationFailureReason.LockedOut,
                        retryAfter: retryAfter
                    );
                }
            }

            return coreResult;
        }

        if (
            userManager.SupportsUserLockout
            && await userManager.GetAccessFailedCountAsync(user).ConfigureAwait(false) > 0
        )
        {
            await userManager.ResetAccessFailedCountAsync(user).ConfigureAwait(false);
        }

        var mapped = await subjectMapper
            .MapAsync(user, coreResult.Subject.Proofs, context, cancellationToken)
            .ConfigureAwait(false);

        return CredentialVerificationResult.Success(mapped);
    }

    internal static async Task<TimeSpan?> GetRetryAfterAsync<TUser>(
        UserManager<TUser> userManager,
        TUser user,
        TimeProvider timeProvider
    )
        where TUser : class
    {
        var lockoutEnd = await userManager.GetLockoutEndDateAsync(user).ConfigureAwait(false);

        if (!lockoutEnd.HasValue)
        {
            return null;
        }

        var retryAfter = lockoutEnd.Value - timeProvider.GetUtcNow();
        return retryAfter < TimeSpan.Zero ? TimeSpan.Zero : retryAfter;
    }
}
