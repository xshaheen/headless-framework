// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Dashboard;

/// <summary>Decides whether the signed-in user may run one command, and says why not when they may not.</summary>
/// <remarks>
/// <para>
/// A command needs its module's view policy, which the command endpoints' route group already enforces, and then the
/// permission it declares:
/// </para>
/// <list type="bullet">
///   <item><description><see cref="DashboardCommandPermission.View"/>: nothing more.</description></item>
///   <item><description>
///   A named <see cref="DashboardCommand.Capability"/> the host has mapped by registering an authorization policy of
///   that name: that policy, instead of the module's operate policy.
///   </description></item>
///   <item><description>Otherwise, the module's operate policy.</description></item>
/// </list>
/// <para>
/// A call the module's <see cref="IDashboardPeerAccess"/> scheme admitted passes every command check: the module's peer
/// policy authorized it, and the node that forwarded it checked the permission for its own user.
/// </para>
/// <para>
/// Policies apply under host authentication only. Basic and API-key authentication share one credential for every
/// module, so an authenticated user may run every command, and no authentication opens every command to everyone.
/// </para>
/// </remarks>
internal static class CommandAuthorization
{
    /// <summary>The disabled reason of a command that needs the module's operate policy.</summary>
    public const string NeedsOperate = "Needs operate permission";

    /// <summary>The disabled reason of a command whose module the user may not view.</summary>
    public const string NeedsView = "Needs view permission";

    /// <summary>
    /// Returns why the request's user may not run <paramref name="command"/> of the module <paramref name="moduleId"/>,
    /// or <see langword="null"/> when they may.
    /// </summary>
    /// <exception cref="InvalidOperationException">A module or the shell names a policy the host does not register.</exception>
    public static async Task<string?> GetRefusalAsync(HttpContext context, string moduleId, DashboardCommand command)
    {
        var services = context.RequestServices;
        var mode = services
            .GetRequiredService<IOptionsMonitor<DashboardAuthenticationOptions>>()
            .Get(SetupDashboard.AuthenticationName)
            .Mode;

        AuthenticationProperties? session = null;
        if (mode == DashboardAuthenticationMode.Host && !DashboardPeerAdmission.IsAdmitted(context, moduleId))
        {
            session = (
                await DashboardHostSession
                    .AuthenticateAsync(context, SetupDashboard.AuthenticationName)
                    .ConfigureAwait(false)
            ).Properties;
        }

        return await GetRefusalAsync(context, context.User, session, mode, moduleId, command).ConfigureAwait(false);
    }

    internal static async Task<string?> GetRefusalAsync(
        HttpContext context,
        ClaimsPrincipal user,
        AuthenticationProperties? session,
        DashboardAuthenticationMode? mode,
        string moduleId,
        DashboardCommand command
    )
    {
        // A peer call passed the module's peer policy instead; the node that forwarded it checked its own user.
        if (DashboardPeerAdmission.IsAdmitted(context, moduleId))
        {
            return null;
        }

        var services = context.RequestServices;
        var permissions = services.GetRequiredService<DashboardPermissions>();
        var operate = command.Permission == DashboardCommandPermission.Operate;

        if (mode != DashboardAuthenticationMode.Host)
        {
            var allowed = await permissions
                .CanAccessAsync(context, user, session: null, moduleId, operate)
                .ConfigureAwait(false);

            return allowed ? null
                : operate ? NeedsOperate
                : NeedsView;
        }

        if (!await permissions.CanAccessAsync(context, user, session, moduleId, operate: false).ConfigureAwait(false))
        {
            return NeedsView;
        }

        if (!operate)
        {
            return null;
        }

        if (_MappedCapability(services, command) is { } capability)
        {
            return await DashboardHostAuthorization
                .PassesHostPolicyAsync(context, user, session, capability)
                .ConfigureAwait(false)
                ? null
                : $"Needs the {capability} permission";
        }

        return await permissions.CanAccessAsync(context, user, session, moduleId, operate: true).ConfigureAwait(false)
            ? null
            : NeedsOperate;
    }

    /// <summary>
    /// Returns the operator the request's user is recorded as: the name, else the name-identifier claim, else the JWT
    /// <c>sub</c> claim, else <c>anonymous</c>. The order matches the Messaging module's, so one user is recorded
    /// under the same actor by every module.
    /// </summary>
    public static string GetActor(ClaimsPrincipal user)
    {
        if (!string.IsNullOrWhiteSpace(user.Identity?.Name))
        {
            return user.Identity.Name;
        }

        // A JWT bearer handler that keeps inbound claim names leaves the user id in "sub" with no name-identifier.
        return _FirstValue(user, ClaimTypes.NameIdentifier) ?? _FirstValue(user, "sub") ?? "anonymous";
    }

    /// <summary>
    /// Returns a unique owner key for binding an Operation scope token to the principal that confirmed it: unique
    /// subject claims (<see cref="ClaimTypes.NameIdentifier"/>, <c>sub</c>, or <c>oid</c>) with issuer first, else
    /// authenticated <see cref="ClaimsIdentity.Name"/> with authentication type, else the host session's unique id,
    /// else <c>"anonymous"</c> only when the request has no authenticated identity. Returns <see langword="null"/> for
    /// an authenticated caller that carries neither a subject/name claim nor a dashboard session id.
    /// </summary>
    public static async Task<string?> GetOperationOwnerAsync(HttpContext context)
    {
        if (GetPrincipalOwner(context.User) is { } principalOwner)
        {
            return principalOwner;
        }

        var session = await DashboardHostSession
            .AuthenticateAsync(context, SetupDashboard.AuthenticationName)
            .ConfigureAwait(false);

        return DashboardHostSession.GetSessionId(session.Properties) is { } sessionId ? $"session:{sessionId}" : null;
    }

    /// <summary>
    /// Synchronously resolves the principal-derived Operation owner key, or <see langword="null"/> when an
    /// authenticated principal carries no subject or name claims and must fall back to its session id.
    /// </summary>
    internal static string? GetPrincipalOwner(ClaimsPrincipal user)
    {
        if (!user.Identities.Any(static identity => identity.IsAuthenticated))
        {
            return "anonymous";
        }

        var subjectClaim = _FirstClaim(user, ClaimTypes.NameIdentifier)
            ?? _FirstClaim(user, "sub")
            ?? _FirstClaim(user, "http://schemas.microsoft.com/identity/claims/objectidentifier")
            ?? _FirstClaim(user, "oid");

        if (subjectClaim is not null)
        {
            return $"id:{subjectClaim.Issuer}:{subjectClaim.Type}:{subjectClaim.Value}";
        }

        if (!string.IsNullOrWhiteSpace(user.Identity?.Name))
        {
            return $"name:{user.Identity.AuthenticationType}:{user.Identity.Name}";
        }

        return null;
    }

    private static string? _FirstValue(ClaimsPrincipal user, string claimType)
    {
        return _FirstClaim(user, claimType)?.Value;
    }

    private static Claim? _FirstClaim(ClaimsPrincipal user, string claimType)
    {
        return user.FindFirst(claim =>
            string.Equals(claim.Type, claimType, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(claim.Value)
        );
    }

    // Check explicitly registered policies in AuthorizationOptions so a catch-all dynamic IAuthorizationPolicyProvider
    // that synthesizes policies for arbitrary unknown names cannot hijack unmapped capabilities or bypass OperatePolicy.
    private static string? _MappedCapability(IServiceProvider services, DashboardCommand command)
    {
        if (string.IsNullOrEmpty(command.Capability))
        {
            return null;
        }

        var options = services.GetService<IOptions<AuthorizationOptions>>()?.Value;

        return options?.GetPolicy(command.Capability) is null ? null : command.Capability;
    }
}
