// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Api.Identity;

/// <summary>Extension methods for registering Headless token providers with ASP.NET Core Identity.</summary>
public static class IdentityBuilderExtensions
{
    /// <summary>
    /// Replaces ASP.NET Core Identity's upper-invariant <see cref="ILookupNormalizer"/> with
    /// <see cref="HeadlessLookupNormalizer"/>, so stored usernames and emails normalize the same way as the rest of the framework.
    /// </summary>
    /// <param name="builder">The Identity builder.</param>
    /// <returns>The same <see cref="IdentityBuilder"/>.</returns>
    public static IdentityBuilder AddHeadlessLookupNormalizer(this IdentityBuilder builder)
    {
        builder.Services.AddOrReplaceSingleton<ILookupNormalizer, HeadlessLookupNormalizer>();

        return builder;
    }

    #region Password Reset

    /// <summary>
    /// Registers <see cref="PasswordResetTokenProvider{TUser}"/> (data-protection-based, opaque link token)
    /// and sets it as the default <see cref="Microsoft.AspNetCore.Identity.TokenOptions.PasswordResetTokenProvider"/>.
    /// </summary>
    /// <typeparam name="TUser">The user type managed by ASP.NET Core Identity.</typeparam>
    /// <param name="builder">The <see cref="IdentityBuilder"/> to configure.</param>
    /// <param name="configureOptions">Optional delegate to override <see cref="PasswordResetTokenProviderOptions"/>.</param>
    /// <returns>The <paramref name="builder"/> for chaining.</returns>
    public static IdentityBuilder AddPasswordResetTokenProvider<TUser>(
        this IdentityBuilder builder,
        Action<PasswordResetTokenProviderOptions>? configureOptions
    )
        where TUser : class
    {
        var options = new PasswordResetTokenProviderOptions();

        if (configureOptions is not null)
        {
            configureOptions(options);
            builder.Services.Configure(configureOptions);
        }

        builder.Services.Configure<IdentityOptions>(identityOptions =>
            identityOptions.Tokens.PasswordResetTokenProvider = options.Name
        );

        builder.AddTokenProvider<PasswordResetTokenProvider<TUser>>(options.Name);

        return builder;
    }

    /// <summary>
    /// Registers <see cref="PasswordResetCodeProvider{TUser}"/> (TOTP-based, 6-digit code)
    /// and sets it as the default <see cref="Microsoft.AspNetCore.Identity.TokenOptions.PasswordResetTokenProvider"/>.
    /// </summary>
    /// <typeparam name="TUser">The user type managed by ASP.NET Core Identity.</typeparam>
    /// <param name="builder">The <see cref="IdentityBuilder"/> to configure.</param>
    /// <param name="configureOptions">Optional delegate to override <see cref="PasswordResetCodeProviderOptions"/>.</param>
    /// <returns>The <paramref name="builder"/> for chaining.</returns>
    public static IdentityBuilder AddPasswordResetCodeProvider<TUser>(
        this IdentityBuilder builder,
        Action<PasswordResetCodeProviderOptions>? configureOptions
    )
        where TUser : class
    {
        var options = new PasswordResetCodeProviderOptions();
        configureOptions?.Invoke(options);

        builder.Services.Configure<PasswordResetCodeProviderOptions, PasswordResetCodeProviderOptionsValidator>(
            configureOptions
        );

        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<TotpRfc6238Generator>();

        builder.Services.Configure<IdentityOptions>(identityOptions =>
            identityOptions.Tokens.PasswordResetTokenProvider = options.Name
        );

        builder.AddTokenProvider<PasswordResetCodeProvider<TUser>>(options.Name);

        return builder;
    }

    #endregion

    #region Email Confirmation

    /// <summary>
    /// Registers <see cref="EmailConfirmationTokenProvider{TUser}"/> (data-protection-based, opaque link token)
    /// and sets it as the default <see cref="Microsoft.AspNetCore.Identity.TokenOptions.EmailConfirmationTokenProvider"/>.
    /// </summary>
    /// <typeparam name="TUser">The user type managed by ASP.NET Core Identity.</typeparam>
    /// <param name="builder">The <see cref="IdentityBuilder"/> to configure.</param>
    /// <param name="configureOptions">Optional delegate to override <see cref="EmailConfirmationTokenProviderOptions"/>.</param>
    /// <returns>The <paramref name="builder"/> for chaining.</returns>
    public static IdentityBuilder AddEmailConfirmationTokenProvider<TUser>(
        this IdentityBuilder builder,
        Action<EmailConfirmationTokenProviderOptions>? configureOptions
    )
        where TUser : class
    {
        var options = new EmailConfirmationTokenProviderOptions();

        if (configureOptions is not null)
        {
            configureOptions(options);
            builder.Services.Configure(configureOptions);
        }

        builder.Services.Configure<IdentityOptions>(identityOptions =>
            identityOptions.Tokens.EmailConfirmationTokenProvider = options.Name
        );

        builder.AddTokenProvider<EmailConfirmationTokenProvider<TUser>>(options.Name);

        return builder;
    }

    /// <summary>
    /// Registers <see cref="EmailConfirmationCodeProvider{TUser}"/> (TOTP-based, 6-digit code)
    /// and sets it as the default <see cref="Microsoft.AspNetCore.Identity.TokenOptions.EmailConfirmationTokenProvider"/>.
    /// </summary>
    /// <typeparam name="TUser">The user type managed by ASP.NET Core Identity.</typeparam>
    /// <param name="builder">The <see cref="IdentityBuilder"/> to configure.</param>
    /// <param name="configureOptions">Optional delegate to override <see cref="EmailConfirmationCodeProviderOptions"/>.</param>
    /// <returns>The <paramref name="builder"/> for chaining.</returns>
    public static IdentityBuilder AddEmailConfirmationCodeProvider<TUser>(
        this IdentityBuilder builder,
        Action<EmailConfirmationCodeProviderOptions>? configureOptions
    )
        where TUser : class
    {
        var options = new EmailConfirmationCodeProviderOptions();
        configureOptions?.Invoke(options);

        builder.Services.Configure<EmailConfirmationCodeProviderOptions, EmailConfirmationCodeProviderOptionsValidator>(
            configureOptions
        );

        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<TotpRfc6238Generator>();

        builder.Services.Configure<IdentityOptions>(identityOptions =>
            identityOptions.Tokens.EmailConfirmationTokenProvider = options.Name
        );

        builder.AddTokenProvider<EmailConfirmationCodeProvider<TUser>>(options.Name);

        return builder;
    }

    #endregion
}
