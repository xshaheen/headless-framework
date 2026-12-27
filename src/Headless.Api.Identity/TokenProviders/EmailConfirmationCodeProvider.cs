// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace Headless.Api.Identity;

/// <summary>
/// Generates and validates 6-digit TOTP codes for email confirmation with configurable
/// timestep, variance, and hash algorithm. The modifier is bound to the user's email address
/// rather than the user ID, so the code is invalidated if the email changes.
/// </summary>
/// <typeparam name="TUser">The user type managed by ASP.NET Core Identity.</typeparam>
public sealed class EmailConfirmationCodeProvider<TUser>(
    TotpRfc6238Generator generator,
    IOptions<EmailConfirmationCodeProviderOptions> optionsAccessor
) : TotpTokenProvider<TUser>(generator, optionsAccessor.Value)
    where TUser : class
{
    private readonly EmailConfirmationCodeProviderOptions _emailOptions = optionsAccessor.Value;

    /// <summary>
    /// Validates an email confirmation code. Returns <see langword="false"/> for a user without an email address,
    /// because no code can have been issued to them.
    /// </summary>
    /// <param name="purpose">The purpose the code was generated for.</param>
    /// <param name="token">The 6-digit code to validate.</param>
    /// <param name="manager">The <see cref="UserManager{TUser}"/> used to retrieve the user's email and security token.</param>
    /// <param name="user">The user whose code is being validated.</param>
    /// <returns>
    /// <see langword="true"/> if the code is valid within the configured timestep variance; <see langword="false"/>
    /// if the code is invalid, expired, or non-numeric, or the user's email is <see langword="null"/> or white space.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="manager"/> is <see langword="null"/>.</exception>
    public override async Task<bool> ValidateAsync(string purpose, string token, UserManager<TUser> manager, TUser user)
    {
        Argument.IsNotNull(manager);

        var email = await manager.GetEmailAsync(user).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(email))
        {
            return false;
        }

        return await base.ValidateAsync(purpose, token, manager, user).ConfigureAwait(false);
    }

    /// <summary>
    /// Builds the TOTP modifier using the user's email address instead of the user ID.
    /// Format: <c>{Name}:{purpose}:{email}</c>.
    /// </summary>
    /// <param name="purpose">The intended purpose (e.g. <c>"EmailConfirmation"</c>).</param>
    /// <param name="manager">The <see cref="UserManager{TUser}"/> used to retrieve the user's email.</param>
    /// <param name="user">The user for whom the modifier is built.</param>
    /// <returns>A string that uniquely identifies the user-purpose combination via the user's email.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="purpose"/>, <paramref name="manager"/>, or <paramref name="user"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">The user does not have an email address set.</exception>
    protected override async Task<string> GetUserModifierAsync(string purpose, UserManager<TUser> manager, TUser user)
    {
        Argument.IsNotNull(purpose);
        Argument.IsNotNull(manager);
        Argument.IsNotNull(user);

        var email = await manager.GetEmailAsync(user).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(email))
        {
            throw new InvalidOperationException("The user does not have an email.");
        }

        return $"{_emailOptions.Name}:{purpose}:{email}";
    }
}
