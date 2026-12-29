// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Headless.Dashboard;

/// <summary>
/// The dashboard's own session: a cookie scheme per dashboard, issued from a host user's identities and claims under
/// <see cref="DashboardAuthenticationMode.Host"/>, or, for the dashboard shell, from a Basic or API-key credential,
/// with an idle timeout, an absolute lifetime, and optional revalidation.
/// </summary>
/// <remarks>
/// The absolute expiry, the last revalidation time, and the host schemes that authenticated the user live in the
/// ticket's <see cref="AuthenticationProperties.Items"/>, which the cookie encrypts and carries across renewals.
/// <see cref="AuthenticationProperties.IssuedUtc"/> cannot carry the session start: every sliding renewal resets it.
/// A credential session also carries the <see cref="CredentialFingerprint"/> claim, checked on every validation.
/// </remarks>
internal static class DashboardHostSession
{
    private const string _AbsoluteExpiresKey = ".headless.dashboard.absolute_expires";
    private const string _ValidatedAtKey = ".headless.dashboard.validated_at";
    private const string _HostSchemesKey = ".headless.dashboard.host_schemes";
    private const string _IdentitySchemesKey = ".headless.dashboard.identity_schemes";
    private const string _SessionIdKey = ".headless.dashboard.session_id";

    /// <summary>The name of the session cookie scheme of the dashboard <paramref name="authenticationName"/>.</summary>
    internal static string SchemeName(string authenticationName) => authenticationName + ".Session";

    /// <summary>The name of the policy that lets a session view the dashboard <paramref name="authenticationName"/>.</summary>
    internal static string ViewPolicyName(string authenticationName) => authenticationName + ".View";

    /// <summary>The name of the policy that lets a session operate the dashboard <paramref name="authenticationName"/>.</summary>
    internal static string OperatePolicyName(string authenticationName) => authenticationName + ".Operate";

    /// <summary>
    /// The default session cookie name: <c>__Host-</c> and the authentication name in lower case, with every character
    /// outside ASCII letters, digits, and <c>-</c> replaced by <c>-</c>. Whenever replacement occurs, a short
    /// deterministic hash suffix is appended so distinct names never collide on one host.
    /// </summary>
    internal static string DefaultCookieName(string authenticationName)
    {
        var name = new StringBuilder("__Host-", 16 + authenticationName.Length);
        var lossy = false;

        foreach (var character in authenticationName)
        {
            if (char.IsAsciiLetterOrDigit(character))
            {
                name.Append(char.ToLowerInvariant(character));
            }
            else if (character == '-')
            {
                name.Append('-');
            }
            else
            {
                name.Append('-');
                lossy = true;
            }
        }

        if (lossy)
        {
            Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(Encoding.UTF8.GetBytes(authenticationName), hash);
            name.Append('-');
            name.Append(Convert.ToHexStringLower(hash[..4]));
        }

        return name.ToString();
    }

    /// <summary>
    /// The dashboard shell's default session cookie name: <c>__Host-headless-dashboard-</c> and the host's application
    /// name, reduced as <see cref="DefaultCookieName"/> reduces a name, so two applications served from one host name
    /// keep separate sessions. Without an application name it is <c>__Host-headless-dashboard</c>.
    /// </summary>
    internal static string ShellCookieName(string? applicationName)
    {
        const string prefix = "headless-dashboard";

        return string.IsNullOrWhiteSpace(applicationName)
            ? DefaultCookieName(prefix)
            : DefaultCookieName(prefix + "-" + applicationName.Trim());
    }

    /// <summary>
    /// Registers the session cookie scheme of <paramref name="authenticationName"/> once. The scheme is inert until a
    /// host-mode endpoint names one of the dashboard's session policies.
    /// </summary>
    internal static void AddSessionScheme(IServiceCollection services, string authenticationName)
    {
        var scheme = SchemeName(authenticationName);

        // AddCookie adds the scheme to AuthenticationOptions, which throws on a second scheme of one name when the
        // options are built, so a repeated registration of one dashboard must not reach it twice.
        if (services.Any(descriptor => _IsMarkerFor(descriptor, scheme)))
        {
            return;
        }

        services.AddKeyedSingleton<SessionSchemeMarker>(scheme);
        services.TryAddSingleton(TimeProvider.System);

        new AuthenticationBuilder(services).AddCookie(scheme, displayName: null, static _ => { });

        services
            .AddOptions<CookieAuthenticationOptions>(scheme)
            .Configure<IOptionsMonitor<DashboardAuthenticationOptions>>(
                (cookie, configs) => _ConfigureCookie(cookie, authenticationName, configs.Get(authenticationName).Host)
            );

        // Propagate live DashboardAuthenticationOptions reloads (such as SessionIdleTimeout or SessionCookieName)
        // to the named CookieAuthenticationOptions monitor cache.
        services.AddSingleton<IOptionsChangeTokenSource<CookieAuthenticationOptions>>(
            provider => new DashboardSessionCookieChangeTokenSource(
                scheme,
                authenticationName,
                provider.GetRequiredService<IOptionsMonitor<DashboardAuthenticationOptions>>()
            )
        );
    }

    /// <summary>
    /// Signs <paramref name="hostUser"/> into the session of <paramref name="authenticationName"/>, copying each of its
    /// authenticated identities with their name and role claim types.
    /// </summary>
    internal static async Task SignInAsync(
        HttpContext context,
        string authenticationName,
        DashboardHostAuthenticationOptions host,
        ClaimsPrincipal hostUser,
        IReadOnlyCollection<string> hostSchemes,
        IReadOnlyList<string>? identitySchemes = null
    )
    {
        var scheme = SchemeName(authenticationName);
        var timeProvider = context
            .RequestServices.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(scheme)
            .TimeProvider
            ?? TimeProvider.System;
        var now = timeProvider.GetUtcNow();

        // The ClaimsIdentity constructor clones each claim onto the new identity. The source's actor and bootstrap
        // context stay behind: a bootstrap context can hold the host's bearer token, which the cookie must not carry.
        var copiedIdentities = hostUser
            .Identities.Where(identity => identity.IsAuthenticated)
            .Select(identity => new ClaimsIdentity(
                identity.Claims,
                identity.AuthenticationType,
                identity.NameClaimType,
                identity.RoleClaimType
            ))
            .ToArray();
        var principal = new ClaimsPrincipal(copiedIdentities);

        var absoluteExpires =
            host.SessionLifetime >= DateTimeOffset.MaxValue - now
                ? DateTimeOffset.MaxValue
                : now + host.SessionLifetime;

        var properties = new AuthenticationProperties { IsPersistent = false, AllowRefresh = true };
        properties.Items[_AbsoluteExpiresKey] = _Format(absoluteExpires);
        properties.Items[_ValidatedAtKey] = _Format(now);
        properties.Items[_HostSchemesKey] = JsonSerializer.Serialize(hostSchemes);
        if (identitySchemes is { Count: > 0 } && identitySchemes.Count == copiedIdentities.Length)
        {
            properties.Items[_IdentitySchemesKey] = JsonSerializer.Serialize(identitySchemes);
        }
        properties.Items[_SessionIdKey] = Guid.NewGuid().ToString("N");

        await context.SignInAsync(scheme, principal, properties).ConfigureAwait(false);
    }

    /// <summary>Deletes the session cookie of <paramref name="authenticationName"/>.</summary>
    internal static Task SignOutAsync(HttpContext context, string authenticationName)
    {
        return context.SignOutAsync(SchemeName(authenticationName));
    }

    /// <summary>
    /// Authenticates the session of <paramref name="authenticationName"/> on <paramref name="context"/>. The cookie
    /// handler keeps its result for the request, so a policy and an endpoint that both ask cost one ticket read.
    /// </summary>
    internal static Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string authenticationName)
    {
        return context.AuthenticateAsync(SchemeName(authenticationName));
    }

    /// <summary>The host schemes that authenticated the user a session was issued for.</summary>
    internal static IReadOnlyCollection<string> GetHostSchemes(AuthenticationProperties? properties)
    {
        if (properties?.Items.TryGetValue(_HostSchemesKey, out var schemes) != true || string.IsNullOrEmpty(schemes))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<string[]>(schemes) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// The host scheme that produced each authenticated identity in the session principal, or <see langword="null"/>
    /// when the ticket holds no per-identity mapping.
    /// </summary>
    internal static IReadOnlyList<string>? GetIdentitySchemes(AuthenticationProperties? properties)
    {
        if (
            properties?.Items.TryGetValue(_IdentitySchemesKey, out var schemes) != true
            || string.IsNullOrEmpty(schemes)
        )
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<string[]>(schemes);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The per-session identifier stamped at sign-in, or <see langword="null"/> when the ticket holds none.</summary>
    internal static string? GetSessionId(AuthenticationProperties? properties)
    {
        return properties?.Items.TryGetValue(_SessionIdKey, out var id) == true && !string.IsNullOrEmpty(id)
            ? id
            : null;
    }

    /// <summary>The last time the session was revalidated, or <see langword="null"/> when the ticket holds none.</summary>
    internal static DateTimeOffset? GetValidatedAt(AuthenticationProperties? properties)
    {
        return properties is null ? null : _Parse(properties, _ValidatedAtKey);
    }

    private static void _ConfigureCookie(
        CookieAuthenticationOptions cookie,
        string authenticationName,
        DashboardHostAuthenticationOptions host
    )
    {
        cookie.Cookie.Name = string.IsNullOrEmpty(host.SessionCookieName)
            ? DefaultCookieName(authenticationName)
            : host.SessionCookieName;
        // A __Host- cookie must be Secure, host-only, and Path=/, or the browser drops it.
        cookie.Cookie.Path = "/";
        cookie.Cookie.Domain = null;
        cookie.Cookie.HttpOnly = true;
        cookie.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        cookie.Cookie.SameSite = SameSiteMode.Strict;
        cookie.Cookie.IsEssential = true;
        cookie.ExpireTimeSpan = host.SessionIdleTimeout;
        cookie.SlidingExpiration = true;

        cookie.Events = new CookieAuthenticationEvents
        {
            // The dashboard has no login or access-denied page: its API, hub, and SPA expect a status code.
            OnRedirectToLogin = static context =>
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            },
            OnRedirectToAccessDenied = static context =>
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            },
            OnCheckSlidingExpiration = context =>
            {
                if (!context.ShouldRenew)
                {
                    return Task.CompletedTask;
                }

                var now = _Now(context.Options);
                if (now >= _AbsoluteExpires(context.Properties))
                {
                    context.ShouldRenew = false;
                }
                else
                {
                    _CapRenewal(context.Properties, now, context.Options.ExpireTimeSpan);
                }

                return Task.CompletedTask;
            },
            OnValidatePrincipal = context => _ValidatePrincipalAsync(context, authenticationName),
        };
    }

    private static async Task _ValidatePrincipalAsync(CookieValidatePrincipalContext context, string authenticationName)
    {
        var scheme = SchemeName(authenticationName);
        var now = _Now(context.Options);

        if (now >= _AbsoluteExpires(context.Properties))
        {
            await _EndAsync(context, scheme).ConfigureAwait(false);
            return;
        }

        // The configured options are read on every validation, not captured with the cookie options, so live updates
        // to credentials, Revalidate, or RevalidationInterval take effect on the next request.
        var services = context.HttpContext.RequestServices;
        var auth = services
            .GetRequiredService<IOptionsMonitor<DashboardAuthenticationOptions>>()
            .Get(authenticationName);
        if (
            !CredentialFingerprint.IsCurrent(
                services.GetRequiredService<IDataProtectionProvider>(),
                authenticationName,
                auth,
                context.Principal!
            )
        )
        {
            await _EndAsync(context, scheme).ConfigureAwait(false);
            return;
        }

        var host = auth.Host;
        if (host.Revalidate is not { } revalidate || host.RevalidationInterval is not { } interval)
        {
            return;
        }

        var validatedAt = _Parse(context.Properties, _ValidatedAtKey) ?? DateTimeOffset.MinValue;
        if (now - validatedAt < interval)
        {
            return;
        }

        if (!await revalidate(context.HttpContext, context.Principal!).ConfigureAwait(false))
        {
            await _EndAsync(context, scheme).ConfigureAwait(false);
            return;
        }

        context.Properties.Items[_ValidatedAtKey] = _Format(now);
        _CapRenewal(context.Properties, now, context.Options.ExpireTimeSpan);
        context.ShouldRenew = true;
    }

    // The cookie handler gives a renewed ticket the same issued-to-expires span as the ticket it replaces. Narrowing
    // that span near the end of the session keeps the renewed cookie, and the Jobs hub connection that closes at its
    // expiry, inside the absolute lifetime. Only IssuedUtc moves, so the current request's own expiry is unchanged.
    private static void _CapRenewal(AuthenticationProperties properties, DateTimeOffset now, TimeSpan idleTimeout)
    {
        var remaining = _AbsoluteExpires(properties) - now;
        if (remaining < idleTimeout && properties.ExpiresUtc is { } expires)
        {
            properties.IssuedUtc = expires - remaining;
        }
    }

    private static Task _EndAsync(CookieValidatePrincipalContext context, string scheme)
    {
        // Rejecting fails this request only; signing out also deletes the cookie the browser would keep sending.
        context.RejectPrincipal();
        return context.HttpContext.SignOutAsync(scheme);
    }

    private static DateTimeOffset _Now(CookieAuthenticationOptions options)
    {
        return (options.TimeProvider ?? TimeProvider.System).GetUtcNow();
    }

    // A ticket without an absolute expiry was not issued by this session, so it is treated as already expired.
    private static DateTimeOffset _AbsoluteExpires(AuthenticationProperties properties)
    {
        return _Parse(properties, _AbsoluteExpiresKey) ?? DateTimeOffset.MinValue;
    }

    private static DateTimeOffset? _Parse(AuthenticationProperties properties, string key)
    {
        return
            properties.Items.TryGetValue(key, out var value)
            && DateTimeOffset.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var parsed
            )
            ? parsed
            : null;
    }

    private static string _Format(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);

    private static bool _IsMarkerFor(ServiceDescriptor descriptor, string scheme)
    {
        return descriptor.ServiceType == typeof(SessionSchemeMarker)
            && descriptor.IsKeyedService
            && string.Equals(descriptor.ServiceKey as string, scheme, StringComparison.Ordinal);
    }

    /// <summary>Records in the service collection that one dashboard's session scheme is registered.</summary>
    private sealed class SessionSchemeMarker;

    /// <summary>
    /// Invalidates the named <see cref="CookieAuthenticationOptions"/> entry whenever its
    /// <see cref="DashboardAuthenticationOptions"/> reloads.
    /// </summary>
    private sealed class DashboardSessionCookieChangeTokenSource
        : IOptionsChangeTokenSource<CookieAuthenticationOptions>,
            IDisposable
    {
        private readonly IDisposable? _subscription;
        private ConfigurationReloadToken _reloadToken = new();
        private int _disposed;

        public DashboardSessionCookieChangeTokenSource(
            string cookieScheme,
            string authenticationName,
            IOptionsMonitor<DashboardAuthenticationOptions> monitor
        )
        {
            Name = cookieScheme;
            _subscription = monitor.OnChange(
                (_, changedName) =>
                {
                    if (
                        Volatile.Read(ref _disposed) == 0
                        && string.Equals(changedName, authenticationName, StringComparison.Ordinal)
                    )
                    {
                        Interlocked.Exchange(ref _reloadToken, new ConfigurationReloadToken()).OnReload();
                    }
                }
            );
        }

        public string Name { get; }

        public IChangeToken GetChangeToken() => Volatile.Read(ref _reloadToken);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _subscription?.Dispose();
            }
        }
    }
}
