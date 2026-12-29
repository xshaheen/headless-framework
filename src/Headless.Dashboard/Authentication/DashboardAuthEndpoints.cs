// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Dashboard;

/// <summary>
/// The endpoints a dashboard's SPA uses to learn and change its sign-in state: <c>GET api/auth/info</c>,
/// <c>POST api/auth/session</c>, <c>POST api/auth/sign-out</c>, and <c>GET auth/sign-in</c>.
/// </summary>
/// <remarks>
/// Under the dashboard shell's authentication name they do more than under a Vue dashboard's, whose behavior is
/// unchanged: <c>api/auth/session</c> also exchanges a Basic or API-key credential for the session cookie, a session is
/// issued when the shell's or any one module's view policy passes, <c>api/auth/info</c> reports each module's
/// permissions, and sign-out works in every mode that signs in.
/// </remarks>
internal static class DashboardAuthEndpoints
{
    private const string _SignInPath = "/auth/sign-in";
    private const string _AttemptMarker = "attempt";

    /// <summary>Maps the dashboard shell's auth endpoints on <paramref name="dashboard"/>, its base-path group.</summary>
    internal static void MapShell(IEndpointRouteBuilder dashboard)
    {
        Map(dashboard, SetupDashboard.AuthenticationName);
    }

    /// <summary>Maps the auth endpoints on <paramref name="dashboard"/>, the route group at the dashboard's base path.</summary>
    internal static void Map(IEndpointRouteBuilder dashboard, string authenticationName)
    {
        dashboard
            .MapGet("/api/auth/info", Task<IResult> (HttpContext context) => _GetInfoAsync(context, authenticationName))
            .AllowAnonymous()
            .ExcludeFromDescription();

        dashboard
            .MapPost("/api/auth/session", Task<IResult> (HttpContext context) =>
                _ExchangeAsync(context, authenticationName)
            )
            .AllowAnonymous()
            .RequireDashboardRequestIntegrity()
            .ExcludeFromDescription();

        dashboard
            .MapPost("/api/auth/sign-out", Task<IResult> (HttpContext context) =>
                _SignOutAsync(context, authenticationName)
            )
            .AllowAnonymous()
            .RequireDashboardRequestIntegrity()
            .ExcludeFromDescription();

        dashboard
            .MapGet(_SignInPath, Task<IResult> (HttpContext context) => _SignInAsync(context, authenticationName))
            .AllowAnonymous()
            .ExcludeFromDescription();
    }

    private static async Task<IResult> _GetInfoAsync(HttpContext context, string authenticationName)
    {
        var auth = _Config(context, authenticationName);
        var mode = auth.Mode?.ToString().ToLowerInvariant();

        if (_IsShell(authenticationName))
        {
            var snapshot = await context
                .RequestServices.GetRequiredService<DashboardPermissions>()
                .GetSessionSnapshotAsync(context)
                .ConfigureAwait(false);

            return Results.Json(
                new ShellAuthInfoResponse(
                    mode,
                    auth.IsEnabled,
                    auth.SignInAvailable,
                    snapshot.Authenticated,
                    snapshot.Name,
                    snapshot.CanOperate,
                    snapshot.Modules
                ),
                ShellJson.Web
            );
        }

        if (auth.Mode != DashboardAuthenticationMode.Host)
        {
            // Basic and API key send their credential on every request, so an anonymous call has no session to report.
            var open = auth.Mode == DashboardAuthenticationMode.Anonymous;
            return Results.Json(
                new AuthInfoResponse(
                    mode,
                    auth.IsEnabled,
                    SignInAvailable: false,
                    Authenticated: open,
                    Name: null,
                    CanOperate: open
                ),
                ShellJson.Web
            );
        }

        var signInAvailable = auth.SignInAvailable;
        var session = await DashboardHostSession.AuthenticateAsync(context, authenticationName).ConfigureAwait(false);
        if (session is not { Succeeded: true, Principal: { } principal })
        {
            return Results.Json(
                new AuthInfoResponse(
                    mode,
                    Enabled: true,
                    signInAvailable,
                    Authenticated: false,
                    Name: null,
                    CanOperate: false
                ),
                ShellJson.Web
            );
        }

        var viewPolicy = DashboardHostAuthorization.HostPolicyName(auth.Host, operate: false);
        var operatePolicy = DashboardHostAuthorization.HostPolicyName(auth.Host, operate: true);
        var canOperate =
            await DashboardHostAuthorization
                .PassesHostPolicyAsync(context, principal, session.Properties, viewPolicy)
                .ConfigureAwait(false)
            && (
                string.Equals(viewPolicy, operatePolicy, StringComparison.Ordinal)
                || await DashboardHostAuthorization
                    .PassesHostPolicyAsync(context, principal, session.Properties, operatePolicy)
                    .ConfigureAwait(false)
            );

        return Results.Json(
            new AuthInfoResponse(
                mode,
                Enabled: true,
                signInAvailable,
                Authenticated: true,
                principal.Identity?.Name,
                canOperate
            ),
            ShellJson.Web
        );
    }

    private static async Task<IResult> _ExchangeAsync(HttpContext context, string authenticationName)
    {
        var auth = _Config(context, authenticationName);

        if (
            _IsShell(authenticationName)
            && auth.Mode is DashboardAuthenticationMode.Basic or DashboardAuthenticationMode.ApiKey
        )
        {
            return await _ExchangeCredentialAsync(context, authenticationName, auth).ConfigureAwait(false);
        }

        if (auth.Mode != DashboardAuthenticationMode.Host)
        {
            return Results.NotFound();
        }

        var hostUser = await DashboardHostAuthorization
            .AuthenticateHostUserAsync(context, authenticationName, auth.Host, [null])
            .ConfigureAwait(false);

        if (hostUser is null)
        {
            return Results.Unauthorized();
        }

        return await _IssueAsync(context, authenticationName, auth.Host, hostUser).ConfigureAwait(false)
            ?? Results.NoContent();
    }

    // The shell's sign-in page posts the credential once; the browser then holds only the session cookie, which
    // carries the credential's fingerprint so a changed password or key ends the session at its next request.
    private static async Task<IResult> _ExchangeCredentialAsync(
        HttpContext context,
        string authenticationName,
        DashboardAuthenticationOptions auth
    )
    {
        var result = await context
            .RequestServices.GetRequiredKeyedService<IAuthService>(authenticationName)
            .AuthenticateAsync(context, context.RequestAborted)
            .ConfigureAwait(false);

        if (!result.IsAuthenticated)
        {
            return Results.Unauthorized();
        }

        var fingerprint = CredentialFingerprint.Create(
            context.RequestServices.GetRequiredService<IDataProtectionProvider>(),
            authenticationName,
            auth
        );

        if (fingerprint is null)
        {
            // A custom IAuthService accepted a request although the mode has no credential to fingerprint; a session
            // nothing can revoke must not be issued.
            return Results.Unauthorized();
        }

        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, result.Username ?? "user"),
                new Claim(CredentialFingerprint.ClaimType, fingerprint),
            ],
            authenticationName
        );

        await DashboardHostSession
            .SignInAsync(context, authenticationName, auth.Host, new ClaimsPrincipal(identity), [])
            .ConfigureAwait(false);

        return Results.NoContent();
    }

    private static async Task<IResult> _SignOutAsync(HttpContext context, string authenticationName)
    {
        var mode = _Config(context, authenticationName).Mode;
        var signsIn =
            mode == DashboardAuthenticationMode.Host
            || (
                _IsShell(authenticationName)
                && mode is DashboardAuthenticationMode.Basic or DashboardAuthenticationMode.ApiKey
            );

        if (!signsIn)
        {
            return Results.NotFound();
        }

        await DashboardHostSession.SignOutAsync(context, authenticationName).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> _SignInAsync(HttpContext context, string authenticationName)
    {
        var auth = _Config(context, authenticationName);
        if (auth.Mode != DashboardAuthenticationMode.Host)
        {
            return Results.NotFound();
        }

        var signInUrl = (context.Request.PathBase + context.Request.Path).ToUriComponent().TrimEnd('/');
        var basePath = signInUrl[..^_SignInPath.Length];
        var returnUrl = _SafeReturnUrl(context.Request.Query["returnUrl"], basePath);

        var challengeScheme = string.IsNullOrEmpty(auth.Host.ChallengeScheme) ? null : auth.Host.ChallengeScheme;
        var hostUser = await DashboardHostAuthorization
            .AuthenticateHostUserAsync(context, authenticationName, auth.Host, [challengeScheme, null])
            .ConfigureAwait(false);

        if (hostUser is not null)
        {
            return await _IssueAsync(context, authenticationName, auth.Host, hostUser).ConfigureAwait(false)
                ?? Results.Redirect(returnUrl);
        }

        // If the browser already holds a valid dashboard session (for instance, issued by the host's sign-in page
        // exchanging a bearer token), finish the sign-in without sending the user through the IdP again.
        var session = await DashboardHostSession.AuthenticateAsync(context, authenticationName).ConfigureAwait(false);

        if (session.Succeeded)
        {
            return Results.Redirect(returnUrl);
        }

        // The challenge and the host's sign-in page return here with the marker. Arriving with it and still no host
        // user or dashboard session, sending the user there again would loop.
        var markedReturn = $"{signInUrl}?returnUrl={Uri.EscapeDataString(returnUrl)}&{_AttemptMarker}=1";

        if (context.Request.Query.ContainsKey(_AttemptMarker))
        {
            return Results.Unauthorized();
        }

        if (challengeScheme is not null)
        {
            return Results.Challenge(new AuthenticationProperties { RedirectUri = markedReturn }, [challengeScheme]);
        }

        if (!string.IsNullOrEmpty(auth.Host.SignInUrl))
        {
            var separator = auth.Host.SignInUrl.Contains('?', StringComparison.Ordinal) ? '&' : '?';
            return Results.Redirect($"{auth.Host.SignInUrl}{separator}returnUrl={Uri.EscapeDataString(markedReturn)}");
        }

        return Results.Unauthorized();
    }

    /// <summary>Issues a session to <paramref name="hostUser"/>, or returns the refusal when it may not hold one.</summary>
    private static async Task<IResult?> _IssueAsync(
        HttpContext context,
        string authenticationName,
        DashboardHostAuthenticationOptions host,
        DashboardHostAuthorization.HostUser hostUser
    )
    {
        // A user the view policy refuses never gets a session, so a session always means "may view". The shell counts
        // any one module's view policy too, so a user allowed into one module alone still signs in.
        var refusal = _IsShell(authenticationName)
            ? await _CheckShellViewAsync(context, hostUser).ConfigureAwait(false)
            : await _CheckViewAsync(context, host, hostUser).ConfigureAwait(false);

        if (refusal is not null)
        {
            return refusal;
        }

        // A new session counts as freshly revalidated, so a user the host's revalidation now refuses must not get one;
        // otherwise signing in again would undo the revocation for a whole revalidation interval.
        if (host.Revalidate is { } revalidate && !await revalidate(context, hostUser.Principal).ConfigureAwait(false))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        await DashboardHostSession
            .SignInAsync(
                context,
                authenticationName,
                host,
                hostUser.Principal,
                hostUser.Schemes,
                hostUser.IdentitySchemes
            )
            .ConfigureAwait(false);

        return null;
    }

    private static async Task<IResult?> _CheckViewAsync(
        HttpContext context,
        DashboardHostAuthenticationOptions host,
        DashboardHostAuthorization.HostUser hostUser
    )
    {
        var mayView = await DashboardHostAuthorization
            .PassesHostPolicyAsync(
                context,
                hostUser.Principal,
                hostUser.Schemes,
                DashboardHostAuthorization.HostPolicyName(host, operate: false),
                hostUser.IdentitySchemes
            )
            .ConfigureAwait(false);

        return mayView ? null : Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    private static async Task<IResult?> _CheckShellViewAsync(
        HttpContext context,
        DashboardHostAuthorization.HostUser hostUser
    )
    {
        var check = await context
            .RequestServices.GetRequiredService<DashboardPermissions>()
            .CheckSignInAsync(context, hostUser.Principal, hostUser.Schemes, hostUser.IdentitySchemes)
            .ConfigureAwait(false);

        if (check.Passed)
        {
            return null;
        }

        // Naming the refusing policies tells the operator, and the host's support, which grant is missing.
        return Results.Problem(
            detail: "The user passes none of the dashboard's view policies: "
                + string.Join(", ", check.RefusedPolicies)
                + ".",
            statusCode: StatusCodes.Status403Forbidden,
            title: "No dashboard view policy allows this user.",
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["refusedPolicies"] = check.RefusedPolicies,
            }
        );
    }

    // Only a local URL under the dashboard's own base path is followed, so the sign-in page cannot become an open
    // redirect or send the operator elsewhere in the host.
    private static string _SafeReturnUrl(string? returnUrl, string basePath)
    {
        var fallback = basePath + "/";

        if (string.IsNullOrEmpty(returnUrl) || !RedirectHttpResult.IsLocalUrl(returnUrl) || returnUrl[0] != '/')
        {
            return fallback;
        }

        // The browser removes dot segments, including encoded ones, when it follows the redirect, so a path that carries
        // one could leave the base path after passing the prefix check below.
        var pathEnd = returnUrl.IndexOfAny(['?', '#']);
        var path = pathEnd >= 0 ? returnUrl[..pathEnd] : returnUrl;
        if (_HasDotSegment(Uri.UnescapeDataString(path)))
        {
            return fallback;
        }

        var underBase =
            string.Equals(returnUrl, basePath, StringComparison.OrdinalIgnoreCase)
            || returnUrl.StartsWith(fallback, StringComparison.OrdinalIgnoreCase)
            || returnUrl.StartsWith(basePath + "?", StringComparison.OrdinalIgnoreCase)
            || returnUrl.StartsWith(basePath + "#", StringComparison.OrdinalIgnoreCase);

        return underBase ? returnUrl : fallback;
    }

    private static bool _HasDotSegment(string path)
    {
        foreach (var segment in path.Split('/', '\\'))
        {
            if (segment is "." or "..")
            {
                return true;
            }
        }

        return false;
    }

    private static DashboardAuthenticationOptions _Config(HttpContext context, string authenticationName)
    {
        return context
            .RequestServices.GetRequiredService<IOptionsMonitor<DashboardAuthenticationOptions>>()
            .Get(authenticationName);
    }

    private static bool _IsShell(string authenticationName)
    {
        return string.Equals(authenticationName, SetupDashboard.AuthenticationName, StringComparison.Ordinal);
    }

    private sealed record ShellAuthInfoResponse(
        string? Mode,
        bool Enabled,
        bool SignInAvailable,
        bool Authenticated,
        string? Name,
        bool CanOperate,
        IReadOnlyDictionary<string, DashboardModuleAccess> Modules
    );

    private sealed record AuthInfoResponse(
        string? Mode,
        bool Enabled,
        bool SignInAvailable,
        bool Authenticated,
        string? Name,
        bool CanOperate
    );
}
