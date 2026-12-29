// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Api.Identity;

/// <summary>
/// ASP.NET Core authentication handler for the API key scheme.
/// Reads the key from the <c>X-API-Key</c> header (or an optional query-string parameter),
/// resolves the associated user via <see cref="IApiKeyStore{TUser,TUserId}"/>, and
/// issues an <see cref="Microsoft.AspNetCore.Authentication.AuthenticationTicket"/> on success.
/// </summary>
/// <remarks>
/// Authentication flow:
/// <list type="number">
///   <item><description>If no API key is present in the header (or query string when <see cref="ApiKeyAuthenticationSchemeOptions.AllowApiKeyInQueryString"/> is <see langword="true"/>), <c>NoResult</c> is returned so other handlers can run.</description></item>
///   <item><description>If the key is blank or not found in the store, <c>NoResult</c> is returned.</description></item>
///   <item><description>If the user cannot sign in (email not confirmed, locked out, etc.) <c>Fail</c> is returned.</description></item>
/// </list>
/// With <see cref="ApiKeyAuthenticationSchemeOptions.CredentialCacheDuration"/> set, a key that succeeded within that
/// lifetime can skip these checks when its cached principal matches its user's current shared version.
/// </remarks>
/// <typeparam name="TUser">The user type, derived from <see cref="IdentityUser{TKey}"/>.</typeparam>
/// <typeparam name="TUserId">The type of the user's primary key.</typeparam>
public sealed class ApiKeyAuthenticationHandler<TUser, TUserId>(
    IOptionsMonitor<ApiKeyAuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    UserManager<TUser> userManager,
    SignInManager<TUser> signInManager
) : AuthenticationHandler<ApiKeyAuthenticationSchemeOptions>(options, logger, encoder)
    where TUser : IdentityUser<TUserId>
    where TUserId : IEquatable<TUserId>
{
    /// <summary>
    /// Reads the API key from the <c>X-API-Key</c> header (or query string when
    /// <see cref="ApiKeyAuthenticationSchemeOptions.AllowApiKeyInQueryString"/> is <see langword="true"/>),
    /// resolves the user via <see cref="IApiKeyStore{TUser,TUserId}"/>, and issues a ticket on success.
    /// </summary>
    /// <returns>
    /// <see cref="AuthenticateResult.Success(Microsoft.AspNetCore.Authentication.AuthenticationTicket)"/> when the key resolves to an active, non-locked-out user;
    /// <see cref="AuthenticateResult.NoResult()"/> when no key is present or the key is unknown;
    /// <see cref="AuthenticateResult.Fail(string)"/> when the user cannot sign in or is locked out.
    /// </returns>
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var foundInHeader = Request.Headers.TryGetValue(Options.ApiKeyHeaderName, out var apiKeyValues);

        if (!foundInHeader && Options.AllowApiKeyInQueryString)
        {
            // Query-string fallback is opt-in: keys passed via the URL are visible in server access logs,
            // CDN/proxy logs, and Referer headers, which risks unintentional exposure.
            Request.Query.TryGetValue(Options.ApiKeyParamName, out apiKeyValues);
        }

        // Indexer instead of FirstOrDefault(): the LINQ path boxes the StringValues struct.
        var providedApiKey = apiKeyValues.Count > 0 ? apiKeyValues[0] : null;

        if (string.IsNullOrWhiteSpace(providedApiKey))
        {
            return AuthenticateResult.NoResult();
        }

        var credentialCache = CredentialAuthenticationCache.ResolveIfEnabled(Context, Options);
        var (cacheKey, cachedPrincipal) = credentialCache is null
            ? default
            : await credentialCache.LookupAsync(Context, Scheme.Name, providedApiKey).ConfigureAwait(false);

        if (cachedPrincipal is not null)
        {
            return AuthenticateResult.Success(new AuthenticationTicket(cachedPrincipal, Scheme.Name));
        }

        var store = Context.RequestServices.GetRequiredKeyedService<IApiKeyStore<TUser, TUserId>>(Scheme.Name);
        var apiKeyUser = await store
            .GetActiveApiKeyUserAsync(providedApiKey, Context.RequestAborted)
            .ConfigureAwait(false);

        if (apiKeyUser is null)
        {
            return AuthenticateResult.NoResult();
        }

        if (!await signInManager.CanSignInAsync(apiKeyUser).ConfigureAwait(false))
        {
            return AuthenticateResult.Fail("Authentication failed.");
        }

        if (userManager.SupportsUserLockout && await userManager.IsLockedOutAsync(apiKeyUser).ConfigureAwait(false))
        {
            return AuthenticateResult.Fail("Authentication failed.");
        }

        var claimsPrincipal = await signInManager.CreateUserPrincipalAsync(apiKeyUser).ConfigureAwait(false);

        if (cacheKey is { } key)
        {
            var userId = await userManager.GetUserIdAsync(apiKeyUser).ConfigureAwait(false);
            credentialCache!.Set(Scheme.Name, key, userId, claimsPrincipal, Options);
        }

        var ticket = new AuthenticationTicket(claimsPrincipal, Scheme.Name);

        return AuthenticateResult.Success(ticket);
    }
}
