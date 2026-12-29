// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;

namespace Headless.Api;

internal static class ClaimsPrincipalAuthentication
{
    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="principal"/> carries at least one authenticated
    /// <see cref="ClaimsIdentity"/>, matching ASP.NET Core's <c>DenyAnonymousAuthorizationRequirement</c>.
    /// </summary>
    public static bool IsAuthenticated(ClaimsPrincipal? principal)
    {
        if (principal is null)
        {
            return false;
        }

        foreach (var identity in principal.Identities)
        {
            if (identity.IsAuthenticated)
            {
                return true;
            }
        }

        return false;
    }
}
