// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using FluentValidation;
using Headless.Validators;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Headless.Dashboard;

/// <summary>
/// Configures a dashboard under <see cref="DashboardAuthenticationMode.Host"/>: which host policies let a user view and
/// operate it, how a host user who is not signed in is sent to sign in, and how long the dashboard's own session lasts.
/// </summary>
/// <remarks>
/// <para>
/// The host signs the operator in once. The dashboard then copies that user's identities and claims into its own
/// session cookie, and every dashboard request authenticates with that cookie alone. The view and operate policies
/// are evaluated against the copied claims, so they must be satisfiable from claims: a requirement that reads the
/// host's bearer token or a request header fails under the session. A policy that lists authentication schemes
/// passes only for a session issued from one of those schemes.
/// </para>
/// <para>
/// The session is a cookie protected by the host's Data Protection key ring. Every instance serving the dashboard
/// must share that key ring, or a session issued by one instance is refused by the next.
/// </para>
/// </remarks>
public sealed class DashboardHostAuthenticationOptions
{
    /// <summary>The default <see cref="SessionIdleTimeout"/>: 30 minutes.</summary>
    public static readonly TimeSpan DefaultSessionIdleTimeout = TimeSpan.FromMinutes(30);

    /// <summary>The default <see cref="SessionLifetime"/>: 8 hours.</summary>
    public static readonly TimeSpan DefaultSessionLifetime = TimeSpan.FromHours(8);

    /// <summary>The maximum <see cref="SessionLifetime"/> and <see cref="SessionIdleTimeout"/>: 365 days.</summary>
    public static readonly TimeSpan MaxSessionLifetime = TimeSpan.FromDays(365);

    /// <summary>
    /// Gets or sets the host authorization policy a user must pass to open the dashboard and read from it. When
    /// <see langword="null"/> or empty, the host's default policy applies.
    /// </summary>
    public string? ViewPolicy { get; set; }

    /// <summary>
    /// Gets or sets the host authorization policy a user must also pass to run operator actions, the dashboard's
    /// state-changing requests. When <see langword="null"/> or empty, the view policy applies, so viewing is enough.
    /// </summary>
    public string? OperatePolicy { get; set; }

    /// <summary>
    /// Gets or sets the host authentication scheme challenged when a user who is not signed in to the host opens the
    /// dashboard's sign-in page, for example an OpenID Connect or cookie scheme. When <see langword="null"/> or
    /// empty, the dashboard challenges nothing: it sends the user to <see cref="SignInUrl"/> when that is set, and
    /// otherwise a host user signs in with a bearer token through the session exchange.
    /// </summary>
    public string? ChallengeScheme { get; set; }

    /// <summary>
    /// Gets or sets the host page the dashboard's sign-in sends a user to when no host user is signed in, for a host
    /// whose users sign in to a single-page app with a bearer token, which a browser navigation cannot carry. It is a
    /// path from the root of the dashboard's origin, such as <c>/console/operations</c>, used as given. When
    /// <see langword="null"/> or empty, the dashboard sends no one there.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The dashboard appends a <c>returnUrl</c> query parameter, a local path that returns through the dashboard's
    /// sign-in. The page exchanges the user's bearer token for a session at <c>POST {base}/api/auth/session</c>, then
    /// navigates to <c>returnUrl</c> unchanged. Arriving there with a session, the user is sent back to where they
    /// were; arriving without one, they get <c>401</c> rather than another redirect, so a page that cannot sign the
    /// user in never loops.
    /// </para>
    /// <para>
    /// It must be a local path on the dashboard's own origin, because the exchange is same-origin. It cannot be set
    /// together with <see cref="ChallengeScheme"/>.
    /// </para>
    /// </remarks>
    public string? SignInUrl { get; set; }

    /// <summary>
    /// Gets or sets the name of the dashboard's session cookie. When <see langword="null"/> or empty, the dashboard
    /// shell's cookie is <c>__Host-headless-dashboard-</c> followed by the host's application name, and any other
    /// dashboard's is <c>__Host-</c> followed by its authentication name, lower-cased with every character outside
    /// ASCII letters, digits, and <c>-</c> replaced by <c>-</c> and a short deterministic hash suffix appended whenever
    /// any character was replaced. Set it when two applications on one host name share an application name, so their
    /// sessions do not overwrite each other.
    /// </summary>
    /// <remarks>
    /// The cookie is always host-only and written with <c>Path=/</c>, <c>Secure</c>, <c>HttpOnly</c>, and
    /// <c>SameSite=Strict</c>, so a <c>__Host-</c> name satisfies the browser's prefix rules.
    /// </remarks>
    public string? SessionCookieName { get; set; }

    /// <summary>
    /// Gets or sets how long a session survives without an authenticated dashboard request. A request made after half
    /// of this window has passed renews it. Defaults to <see cref="DefaultSessionIdleTimeout"/>.
    /// </summary>
    public TimeSpan SessionIdleTimeout { get; set; } = DefaultSessionIdleTimeout;

    /// <summary>
    /// Gets or sets the absolute lifetime of a session, counted from sign-in whatever its activity. Defaults to
    /// <see cref="DefaultSessionLifetime"/>.
    /// </summary>
    public TimeSpan SessionLifetime { get; set; } = DefaultSessionLifetime;

    /// <summary>
    /// Gets or sets how often <see cref="Revalidate"/> runs for one session cookie: at most once per interval, so
    /// concurrent requests that arrive together after the interval may each run it. Required when
    /// <see cref="Revalidate"/> is set.
    /// </summary>
    public TimeSpan? RevalidationInterval { get; set; }

    /// <summary>
    /// Gets or sets a callback that confirms a session's user is still allowed in, for example that the account is
    /// not disabled. It receives the request and the session's principal, and ends the session when it returns
    /// <see langword="false"/>. It runs at most once per <see cref="RevalidationInterval"/> per session cookie, so
    /// concurrent requests that arrive together after the interval may each run it.
    /// </summary>
    public Func<HttpContext, ClaimsPrincipal, ValueTask<bool>>? Revalidate { get; set; }
}

/// <summary>Validates <see cref="DashboardHostAuthenticationOptions"/> when the dashboard runs in host mode.</summary>
internal sealed class DashboardHostAuthenticationOptionsValidator
    : AbstractValidator<DashboardHostAuthenticationOptions>
{
    public DashboardHostAuthenticationOptionsValidator()
    {
        RuleFor(x => x.SessionIdleTimeout)
            .GreaterThan(TimeSpan.Zero)
            .LessThanOrEqualTo(DashboardHostAuthenticationOptions.MaxSessionLifetime);
        RuleFor(x => x.SessionLifetime)
            .GreaterThan(TimeSpan.Zero)
            .LessThanOrEqualTo(DashboardHostAuthenticationOptions.MaxSessionLifetime);
        RuleFor(x => x.SessionIdleTimeout)
            .LessThanOrEqualTo(x => x.SessionLifetime)
            .WithMessage("SessionIdleTimeout must not exceed SessionLifetime.");

        RuleFor(x => x.RevalidationInterval)
            .NotNull()
            .When(x => x.Revalidate is not null)
            .WithMessage("RevalidationInterval is required when Revalidate is set.");
        RuleFor(x => x.RevalidationInterval)
            .Must(interval => interval > TimeSpan.Zero)
            .When(x => x.RevalidationInterval.HasValue)
            .WithMessage("RevalidationInterval must be positive.");

        RuleFor(x => x.SessionCookieName)
            .Must(HttpTokenValidator.IsValid)
            .When(x => !string.IsNullOrEmpty(x.SessionCookieName))
            .WithMessage("SessionCookieName must be a cookie name token: letters, digits, and !#$%&'*+-.^_`|~.");

        RuleFor(x => x.SignInUrl)
            .Must(_IsLocalPath)
            .When(x => !string.IsNullOrEmpty(x.SignInUrl))
            .WithMessage(
                "SignInUrl must be a local path on the dashboard's origin, starting with a single '/' and carrying no fragment."
            );
        RuleFor(x => x.SignInUrl)
            .Empty()
            .When(x => !string.IsNullOrEmpty(x.ChallengeScheme))
            .WithMessage("Set SignInUrl or ChallengeScheme, not both.");
    }

    // An absolute URL, a scheme-relative "//host" or "/\host", or a relative path could send the user, and the
    // returnUrl appended to it, off the dashboard's origin, where the same-origin exchange cannot issue a session. A
    // fragment would swallow the appended returnUrl.
    private static bool _IsLocalPath(string? url)
    {
        return url is ['/', ..]
            && RedirectHttpResult.IsLocalUrl(url)
            && !url.Contains('#', StringComparison.Ordinal)
            && !url.Contains('\\', StringComparison.Ordinal);
    }
}
