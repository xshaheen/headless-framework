// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using Headless.Dashboard;

namespace Headless.Messaging.Dashboard;

internal static class DashboardOperatorAuthority
{
    /// <summary>
    /// Resolves the operator <paramref name="user"/> is recorded as: the name, else the name-identifier claim, else
    /// <c>sub</c>. A user not signed in, or signed in under a placeholder name such as <c>anonymous</c>, names no
    /// operator, so a write that must be audited is refused.
    /// </summary>
    public static OperatorAuthorityResult Resolve(ClaimsPrincipal user)
    {
        if (user.Identity is not { IsAuthenticated: true } identity)
        {
            return OperatorAuthorityResult.Unauthenticated();
        }

        static bool isPlaceholder(string? value) =>
            string.IsNullOrWhiteSpace(value)
            || string.Equals(value.Trim(), "anonymous", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value.Trim(), "host-user", StringComparison.OrdinalIgnoreCase);

        // Prefer the display name unless it collides with a host placeholder, in which case fall back to a verified
        // NameIdentifier or sub claim across authenticated identities before refusing unidentified principals.
        var candidateActor = !isPlaceholder(identity.Name)
            ? identity.Name
            : user.FindFirst(claim =>
                string.Equals(claim.Type, ClaimTypes.NameIdentifier, StringComparison.Ordinal)
                && !isPlaceholder(claim.Value)
            )?.Value
                ?? user.FindFirst(claim =>
                    string.Equals(claim.Type, "sub", StringComparison.Ordinal) && !isPlaceholder(claim.Value)
                )?.Value;

        if (isPlaceholder(candidateActor))
        {
            return OperatorAuthorityResult.PlaceholderActor();
        }

        var actor = candidateActor!.Trim();
        var principal = new ClaimsPrincipal(user.Identities.Select(static id => id.Clone()));
        var auditIdentity = (ClaimsIdentity)principal.Identity!;
        foreach (var claim in auditIdentity.FindAll(auditIdentity.NameClaimType).ToArray())
        {
            auditIdentity.RemoveClaim(claim);
        }

        auditIdentity.AddClaim(new Claim(auditIdentity.NameClaimType, actor));

        return OperatorAuthorityResult.Success(new OperatorAuthorizationContext(principal));
    }
}

internal enum OperatorAuthorityStatus
{
    Success,
    Unauthenticated,
    PlaceholderActor,
}

internal sealed record OperatorAuthorityResult(
    OperatorAuthorityStatus Status,
    OperatorAuthorizationContext? Authorization
)
{
    [MemberNotNullWhen(true, nameof(Authorization))]
    public bool IsSuccess => Status == OperatorAuthorityStatus.Success && Authorization is not null;

    public static OperatorAuthorityResult Success(OperatorAuthorizationContext authorization) =>
        new(OperatorAuthorityStatus.Success, authorization);

    public static OperatorAuthorityResult Unauthenticated() =>
        new(OperatorAuthorityStatus.Unauthenticated, Authorization: null);

    public static OperatorAuthorityResult PlaceholderActor() =>
        new(OperatorAuthorityStatus.PlaceholderActor, Authorization: null);
}
