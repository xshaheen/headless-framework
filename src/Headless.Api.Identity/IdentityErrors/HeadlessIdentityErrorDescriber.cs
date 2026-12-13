// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api.Resources;
using Microsoft.AspNetCore.Identity;

namespace Headless.Api.Identity;

/// <summary>
/// <see cref="IdentityErrorDescriber"/> that returns <see cref="ParamsIdentityError"/> instances
/// whose <see cref="IdentityError.Code"/> values match the <see cref="IdentityErrors.Codes"/> constants
/// and whose descriptions come from localized <see cref="IdentityErrors"/> catalog methods.
/// Register this type via <c>builder.AddErrorDescriber&lt;HeadlessIdentityErrorDescriber&gt;()</c>.
/// </summary>
[PublicAPI]
public sealed class HeadlessIdentityErrorDescriber : IdentityErrorDescriber
{
    /// <inheritdoc/>
    public override IdentityError DefaultError()
    {
        return GeneralErrors.UnknownError().ToIdentityError();
    }

    /// <inheritdoc/>
    public override IdentityError ConcurrencyFailure()
    {
        return GeneralErrors.ConcurrencyFailure().ToIdentityError();
    }

    /// <inheritdoc/>
    public override IdentityError InvalidToken()
    {
        return IdentityErrors.Auth.InvalidToken().ToIdentityError();
    }

    /// <inheritdoc/>
    public override IdentityError RecoveryCodeRedemptionFailed()
    {
        return IdentityErrors.Auth.RecoveryCodeRedemptionFailed().ToIdentityError();
    }

    /// <inheritdoc/>
    public override IdentityError InvalidUserName(string? userName)
    {
        return IdentityErrors.Auth.InvalidUsername(userName ?? "").ToIdentityError();
    }

    /// <inheritdoc/>
    public override IdentityError InvalidEmail(string? email)
    {
        return IdentityErrors.Auth.InvalidEmail(email ?? "").ToIdentityError();
    }

    /// <inheritdoc/>
    public override IdentityError InvalidRoleName(string? role)
    {
        return IdentityErrors.Auth.InvalidRole(role ?? "").ToIdentityError();
    }

    /// <inheritdoc/>
    public override IdentityError DuplicateRoleName(string role)
    {
        return IdentityErrors.Auth.DuplicateRoleName(role).ToIdentityError();
    }

    /// <inheritdoc/>
    public override IdentityError UserAlreadyHasPassword()
    {
        return IdentityErrors.Auth.UserAlreadyHasPassword().ToIdentityError();
    }

    /// <inheritdoc/>
    public override IdentityError UserAlreadyInRole(string role)
    {
        return IdentityErrors.Auth.AlreadyInRole(role).ToIdentityError();
    }

    /// <inheritdoc/>
    public override IdentityError UserNotInRole(string role)
    {
        return IdentityErrors.Auth.NotInRole(role).ToIdentityError();
    }

    /// <inheritdoc/>
    public override IdentityError PasswordMismatch()
    {
        return IdentityErrors.Auth.PasswordMismatch().ToIdentityError();
    }

    /// <inheritdoc/>
    public override IdentityError DuplicateUserName(string? userName)
    {
        return IdentityErrors.User.DuplicateUsername(userName ?? "").ToIdentityError();
    }

    /// <inheritdoc/>
    public override IdentityError DuplicateEmail(string email)
    {
        return IdentityErrors.User.DuplicateEmail(email).ToIdentityError();
    }

    /// <inheritdoc/>
    public override IdentityError UserLockoutNotEnabled()
    {
        return IdentityErrors.Auth.LockoutNotEnabled().ToIdentityError();
    }

    /// <inheritdoc/>
    public override IdentityError LoginAlreadyAssociated()
    {
        return IdentityErrors.Auth.LoginAlreadyLinked().ToIdentityError();
    }

    /// <inheritdoc/>
    public override IdentityError PasswordTooShort(int length)
    {
        return IdentityErrors.Auth.PasswordTooShort(length).ToIdentityError();
    }

    /// <inheritdoc/>
    public override IdentityError PasswordRequiresUniqueChars(int uniqueChars)
    {
        return IdentityErrors.Auth.PasswordRequiresUniqueChars(uniqueChars).ToIdentityError();
    }

    /// <inheritdoc/>
    public override IdentityError PasswordRequiresNonAlphanumeric()
    {
        return IdentityErrors.Auth.PasswordRequiresNonAlphanumeric().ToIdentityError();
    }

    /// <inheritdoc/>
    public override IdentityError PasswordRequiresDigit()
    {
        return IdentityErrors.Auth.PasswordRequiresDigit().ToIdentityError();
    }

    /// <inheritdoc/>
    public override IdentityError PasswordRequiresLower()
    {
        return IdentityErrors.Auth.PasswordRequiresLower().ToIdentityError();
    }

    /// <inheritdoc/>
    public override IdentityError PasswordRequiresUpper()
    {
        return IdentityErrors.Auth.PasswordRequiresUpper().ToIdentityError();
    }
}
