// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using Headless.Context;
using Headless.Primitives;

namespace Headless.Api;

internal sealed class HttpCurrentUser(ICurrentPrincipalAccessor accessor) : ICurrentUser
{
    public bool IsAuthenticated => ClaimsPrincipalAuthentication.IsAuthenticated(Principal);

    public ClaimsPrincipal? Principal => accessor.Principal;

    public UserId? UserId => IsAuthenticated ? Principal.GetUserId() : null;

    public string? AccountType => IsAuthenticated ? Principal.GetAccountType() : null;

    public AccountId? AccountId => IsAuthenticated ? Principal.GetAccountId() : null;

    public IReadOnlySet<string> Roles => IsAuthenticated ? Principal.GetRoles() : [];
}
