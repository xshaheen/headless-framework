// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Api.Identity;

/// <summary>Extension methods for registering the API key authentication scheme.</summary>
public static class ApiKeyAuthenticationExtensions
{
    /// <summary>
    /// Registers the <see cref="ApiKeyAuthenticationHandler{TUser,TUserId}"/> and its backing
    /// <typeparamref name="TApiKeyStore"/> with the DI container.
    /// </summary>
    /// <typeparam name="TUser">The user type, derived from <see cref="IdentityUser{TKey}"/>.</typeparam>
    /// <typeparam name="TUserId">The type of the user's primary key.</typeparam>
    /// <typeparam name="TApiKeyStore">
    /// The <see cref="IApiKeyStore{TUser,TUserId}"/> implementation to register as a keyed transient under the scheme name.
    /// </typeparam>
    /// <param name="builder">The <see cref="AuthenticationBuilder"/> to add the scheme to.</param>
    /// <param name="authenticationScheme">
    /// Scheme name. Defaults to <see cref="ApiKeyAuthenticationSchemeOptions.DefaultScheme"/>.
    /// </param>
    /// <param name="displayName">
    /// Human-readable scheme name. Defaults to <see cref="ApiKeyAuthenticationSchemeOptions.DefaultScheme"/>.
    /// </param>
    /// <param name="configureOptions">Optional delegate to configure <see cref="ApiKeyAuthenticationSchemeOptions"/>.</param>
    /// <returns>The <paramref name="builder"/> for chaining.</returns>
    public static AuthenticationBuilder AddApiKey<TUser, TUserId, TApiKeyStore>(
        this AuthenticationBuilder builder,
        string? authenticationScheme = null,
        string? displayName = null,
        Action<ApiKeyAuthenticationSchemeOptions>? configureOptions = null
    )
        where TUser : IdentityUser<TUserId>
        where TUserId : IEquatable<TUserId>
        where TApiKeyStore : class, IApiKeyStore<TUser, TUserId>
    {
        authenticationScheme ??= ApiKeyAuthenticationSchemeOptions.DefaultScheme;
        builder.Services.AddKeyedTransient<IApiKeyStore<TUser, TUserId>, TApiKeyStore>(authenticationScheme);
        builder.Services.UseDynamicAuthenticationSchemeProvider();
        // The handler builds its principal through Identity's claims factory; make it write the claim types
        // ICurrentUser reads, or the caller authenticates with no user id and no roles.
        builder.Services.ConfigureOptions<HeadlessIdentityClaimTypesSetup>();
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<CredentialAuthenticationCache>();

        builder.Services.AddOptions<ApiKeyAuthenticationSchemeOptions, ApiKeyAuthenticationSchemeOptionsValidator>(
            authenticationScheme
        );

        return builder.AddScheme<ApiKeyAuthenticationSchemeOptions, ApiKeyAuthenticationHandler<TUser, TUserId>>(
            authenticationScheme,
            displayName ?? ApiKeyAuthenticationSchemeOptions.DefaultScheme,
            configureOptions
        );
    }
}
