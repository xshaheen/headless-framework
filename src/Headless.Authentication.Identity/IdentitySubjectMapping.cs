// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace Headless.Authentication.Identity;

#pragma warning disable MA0048 // Topic file: lookup and mapper contracts paired with their defaults.

/// <summary>Resolves an ASP.NET Core Identity user from a login identifier (username, email, or custom key).</summary>
[PublicAPI]
public interface IIdentityUserLookup<TUser>
    where TUser : class
{
    Task<TUser?> FindByIdentifierAsync(
        string identifier,
        CredentialVerificationContext context,
        CancellationToken cancellationToken
    );
}

/// <summary>Maps a verified ASP.NET Core Identity user and factor proofs to a <see cref="VerifiedSubject"/>.</summary>
[PublicAPI]
public interface IIdentitySubjectMapper<in TUser>
    where TUser : class
{
    Task<VerifiedSubject> MapAsync(
        TUser user,
        IReadOnlyList<AuthenticationMethodProof> proofs,
        CredentialVerificationContext context,
        CancellationToken cancellationToken
    );
}

internal sealed class DefaultIdentityUserLookup<TUser>(
    UserManager<TUser> userManager,
    IOptionsMonitor<IdentityVerifierOptions> optionsMonitor,
    string? optionsName = null
) : IIdentityUserLookup<TUser>
    where TUser : class
{
    private readonly UserManager<TUser> _userManager = Argument.IsNotNull(userManager);
    private readonly IOptionsMonitor<IdentityVerifierOptions> _optionsMonitor = Argument.IsNotNull(optionsMonitor);
    private readonly string _optionsName = string.IsNullOrWhiteSpace(optionsName) ? Options.DefaultName : optionsName;

    public async Task<TUser?> FindByIdentifierAsync(
        string identifier,
        CredentialVerificationContext context,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var user = await _userManager.FindByNameAsync(identifier).ConfigureAwait(false);
        var options = _optionsMonitor.Get(_optionsName);

        if (user is null && options.AllowEmailLookup && _userManager.SupportsUserEmail)
        {
            user = await _userManager.FindByEmailAsync(identifier).ConfigureAwait(false);
        }

        return user;
    }
}

internal sealed class DefaultIdentitySubjectMapper<TUser>(UserManager<TUser> userManager)
    : IIdentitySubjectMapper<TUser>
    where TUser : class
{
    private readonly UserManager<TUser> _userManager = Argument.IsNotNull(userManager);

    public async Task<VerifiedSubject> MapAsync(
        TUser user,
        IReadOnlyList<AuthenticationMethodProof> proofs,
        CredentialVerificationContext context,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var userId = await _userManager.GetUserIdAsync(user).ConfigureAwait(false);
        var userName = await _userManager.GetUserNameAsync(user).ConfigureAwait(false);
        var email = _userManager.SupportsUserEmail
            ? await _userManager.GetEmailAsync(user).ConfigureAwait(false)
            : null;
        IReadOnlyList<string> roles = _userManager.SupportsUserRole
            ? [.. await _userManager.GetRolesAsync(user).ConfigureAwait(false)]
            : [];
        var securityStamp = _userManager.SupportsUserSecurityStamp
            ? await _userManager.GetSecurityStampAsync(user).ConfigureAwait(false)
            : null;

        return new VerifiedSubject
        {
            SubjectId = userId,
            TenantId = context.TenantId,
            UserName = userName,
            Email = email,
            Roles = roles,
            SecurityStamp = securityStamp,
            Proofs = proofs,
        };
    }
}
