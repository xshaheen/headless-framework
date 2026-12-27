// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication.AspNetCore;
using Headless.Checks;
using Headless.Hosting;
using Headless.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Headless.Authentication;

#pragma warning disable MA0048 // Topic file: separate static holders per extended builder to satisfy CA1708.

/// <summary>
/// Registers ASP.NET Core integration for Headless authentication on <see cref="HeadlessAuthenticationSetupBuilder"/>.
/// </summary>
public static class SetupAuthenticationAspNetCore
{
    extension(HeadlessAuthenticationSetupBuilder setup)
    {
        /// <summary>
        /// Registers <see cref="HeadlessAuthenticationAspNetCoreOptions"/>, default <see cref="SameOriginOptions"/>,
        /// <see cref="StepUpAuthorizationHandler"/>, and <see cref="DisallowImpersonationAuthorizationHandler"/>.
        /// Call <c>AddHeadlessJwtBearer</c> on <see cref="AuthenticationBuilder"/> to wire JWT bearer validation for
        /// each scheme.
        /// </summary>
        public HeadlessAuthenticationSetupBuilder AddAspNetCore(
            Action<HeadlessAuthenticationAspNetCoreOptions>? configure = null
        )
        {
            setup.RegisterFeatureExtension(new AspNetCoreExtension(configure: configure));
            return setup;
        }

        /// <summary>
        /// Registers ASP.NET Core integration bound from <paramref name="configuration"/>.
        /// </summary>
        public HeadlessAuthenticationSetupBuilder AddAspNetCore(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterFeatureExtension(new AspNetCoreExtension(configuration: configuration));
            return setup;
        }

        /// <summary>
        /// Registers <see cref="IRefreshTokenCookie"/> configured by <paramref name="configure"/> for writing, reading,
        /// and deleting <c>HttpOnly</c> + <c>Secure</c> refresh-token cookies.
        /// </summary>
        public HeadlessAuthenticationSetupBuilder AddRefreshTokenCookie(
            Action<RefreshTokenCookieOptions>? configure = null
        )
        {
            setup.RegisterFeatureExtension(new RefreshTokenCookieExtension(configure: configure));
            return setup;
        }

        /// <summary>
        /// Registers <see cref="IRefreshTokenCookie"/> bound from <paramref name="configuration"/>.
        /// </summary>
        public HeadlessAuthenticationSetupBuilder AddRefreshTokenCookie(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterFeatureExtension(new RefreshTokenCookieExtension(configuration: configuration));
            return setup;
        }

        /// <summary>
        /// Registers <see cref="IRefreshTokenCookie"/> configured by <paramref name="configure"/> with service access.
        /// </summary>
        public HeadlessAuthenticationSetupBuilder AddRefreshTokenCookie(
            Action<RefreshTokenCookieOptions, IServiceProvider> configure
        )
        {
            Argument.IsNotNull(configure);

            setup.RegisterFeatureExtension(new RefreshTokenCookieExtension(configureWithServices: configure));
            return setup;
        }

        /// <summary>
        /// Registers a separate <see cref="IRefreshTokenCookie"/> for <paramref name="realm"/>, configured by
        /// <paramref name="configure"/>, beside the default one and any other realm's. Resolve it with
        /// <c>[FromKeyedServices(realm)] IRefreshTokenCookie</c>.
        /// </summary>
        /// <remarks>
        /// Give each cookie its own <see cref="RefreshTokenCookieOptions.Name"/>: startup fails when two registered
        /// cookies share one. A realm's cookie never inherits a value from the default cookie's options.
        /// </remarks>
        /// <param name="realm">The realm name, which is also the service key and the options name.</param>
        /// <param name="configure">Configures the realm's cookie.</param>
        /// <exception cref="ArgumentException"><paramref name="realm"/> is empty or white space.</exception>
        public HeadlessAuthenticationSetupBuilder AddRefreshTokenCookie(
            string realm,
            Action<RefreshTokenCookieOptions>? configure = null
        )
        {
            Argument.IsNotNullOrWhiteSpace(realm);

            setup.RegisterFeatureExtension(new RefreshTokenCookieExtension(realm, configure: configure));
            return setup;
        }

        /// <summary>
        /// Registers a separate <see cref="IRefreshTokenCookie"/> for <paramref name="realm"/> bound from
        /// <paramref name="configuration"/>. See
        /// <see cref="AddRefreshTokenCookie(HeadlessAuthenticationSetupBuilder, string, Action{RefreshTokenCookieOptions})"/>.
        /// </summary>
        /// <param name="realm">The realm name, which is also the service key and the options name.</param>
        /// <param name="configuration">The configuration section to bind to the realm's cookie options.</param>
        /// <exception cref="ArgumentException"><paramref name="realm"/> is empty or white space.</exception>
        public HeadlessAuthenticationSetupBuilder AddRefreshTokenCookie(string realm, IConfiguration configuration)
        {
            Argument.IsNotNullOrWhiteSpace(realm);
            Argument.IsNotNull(configuration);

            setup.RegisterFeatureExtension(new RefreshTokenCookieExtension(realm, configuration: configuration));
            return setup;
        }

        /// <summary>
        /// Registers a separate <see cref="IRefreshTokenCookie"/> for <paramref name="realm"/> configured by
        /// <paramref name="configure"/> with service access. See
        /// <see cref="AddRefreshTokenCookie(HeadlessAuthenticationSetupBuilder, string, Action{RefreshTokenCookieOptions})"/>.
        /// </summary>
        /// <param name="realm">The realm name, which is also the service key and the options name.</param>
        /// <param name="configure">Configures the realm's cookie with service access.</param>
        /// <exception cref="ArgumentException"><paramref name="realm"/> is empty or white space.</exception>
        public HeadlessAuthenticationSetupBuilder AddRefreshTokenCookie(
            string realm,
            Action<RefreshTokenCookieOptions, IServiceProvider> configure
        )
        {
            Argument.IsNotNullOrWhiteSpace(realm);
            Argument.IsNotNull(configure);

            setup.RegisterFeatureExtension(new RefreshTokenCookieExtension(realm, configureWithServices: configure));
            return setup;
        }

        /// <summary>
        /// Configures <see cref="SameOriginOptions"/> for <see cref="RequireSameOriginAttribute"/> and
        /// <c>RequireSameOrigin()</c> endpoints.
        /// </summary>
        public HeadlessAuthenticationSetupBuilder AddSameOriginGuard(Action<SameOriginOptions>? configure = null)
        {
            setup.RegisterFeatureExtension(new SameOriginExtension(configure: configure));
            return setup;
        }

        /// <summary>
        /// Configures <see cref="SameOriginOptions"/> bound from <paramref name="configuration"/>.
        /// </summary>
        public HeadlessAuthenticationSetupBuilder AddSameOriginGuard(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterFeatureExtension(new SameOriginExtension(configuration: configuration));
            return setup;
        }

        /// <summary>
        /// Configures <see cref="SameOriginOptions"/> by <paramref name="configure"/> with service access.
        /// </summary>
        public HeadlessAuthenticationSetupBuilder AddSameOriginGuard(
            Action<SameOriginOptions, IServiceProvider> configure
        )
        {
            Argument.IsNotNull(configure);

            setup.RegisterFeatureExtension(new SameOriginExtension(configureWithServices: configure));
            return setup;
        }
    }

    private sealed class AspNetCoreExtension(
        IConfiguration? configuration = null,
        Action<HeadlessAuthenticationAspNetCoreOptions>? configure = null
    ) : IAuthenticationProviderOptionsExtension
    {
        public void AddServices(IServiceCollection services)
        {
            services.AddOptions<
                HeadlessAuthenticationAspNetCoreOptions,
                HeadlessAuthenticationAspNetCoreOptionsValidator
            >();
            services.AddOptions<SameOriginOptions, SameOriginOptionsValidator>();

            if (configuration is not null)
            {
                services.Configure<
                    HeadlessAuthenticationAspNetCoreOptions,
                    HeadlessAuthenticationAspNetCoreOptionsValidator
                >(configuration);
            }
            else if (configure is not null)
            {
                services.Configure(configure);
            }

            services.TryAddEnumerable(ServiceDescriptor.Scoped<IAuthorizationHandler, StepUpAuthorizationHandler>());
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IAuthorizationHandler, DisallowImpersonationAuthorizationHandler>()
            );
        }
    }

    private sealed class RefreshTokenCookieExtension(
        string? realm = null,
        IConfiguration? configuration = null,
        Action<RefreshTokenCookieOptions>? configure = null,
        Action<RefreshTokenCookieOptions, IServiceProvider>? configureWithServices = null
    ) : IAuthenticationProviderOptionsExtension
    {
        public void AddServices(IServiceCollection services)
        {
            services.AddOptions<RefreshTokenCookieOptions, RefreshTokenCookieOptionsValidator>(realm);

            if (configuration is not null)
            {
                services.Configure<RefreshTokenCookieOptions, RefreshTokenCookieOptionsValidator>(configuration, realm);
            }
            else if (configure is not null)
            {
                services.Configure<RefreshTokenCookieOptions, RefreshTokenCookieOptionsValidator>(configure, realm);
            }
            else if (configureWithServices is not null)
            {
                services.Configure<RefreshTokenCookieOptions, RefreshTokenCookieOptionsValidator>(
                    configureWithServices,
                    realm
                );
            }

            services.AddHttpContextAccessor();

            var optionsName = realm ?? Options.DefaultName;
            services.AddSingleton(new RefreshTokenCookieRegistration(optionsName));
            services.AddStartupValidator<RefreshTokenCookieNamesStartupValidator>();

            if (realm is null)
            {
                services.TryAddSingleton<IRefreshTokenCookie>(provider => _CreateCookie(provider, optionsName));
            }
            else
            {
                services.TryAddKeyedSingleton<IRefreshTokenCookie>(realm, (provider, _) =>
                    _CreateCookie(provider, optionsName)
                );
            }
        }

        private static RefreshTokenCookie _CreateCookie(IServiceProvider provider, string optionsName) =>
            new(
                provider.GetRequiredService<IHttpContextAccessor>(),
                provider.GetRequiredService<IOptionsMonitor<RefreshTokenCookieOptions>>(),
                provider.GetRequiredService<TimeProvider>(),
                optionsName
            );
    }

    private sealed class SameOriginExtension(
        IConfiguration? configuration = null,
        Action<SameOriginOptions>? configure = null,
        Action<SameOriginOptions, IServiceProvider>? configureWithServices = null
    ) : IAuthenticationProviderOptionsExtension
    {
        public void AddServices(IServiceCollection services)
        {
            services.AddOptions<SameOriginOptions, SameOriginOptionsValidator>();

            if (configuration is not null)
            {
                services.Configure<SameOriginOptions, SameOriginOptionsValidator>(configuration);
            }
            else if (configure is not null)
            {
                services.Configure<SameOriginOptions, SameOriginOptionsValidator>(configure);
            }
            else if (configureWithServices is not null)
            {
                services.Configure<SameOriginOptions, SameOriginOptionsValidator>(configureWithServices);
            }
        }
    }
}

/// <summary>Registers the Headless JWT bearer authentication scheme on <see cref="AuthenticationBuilder"/>.</summary>
public static class SetupAuthenticationJwtBearer
{
    extension(AuthenticationBuilder builder)
    {
        /// <summary>
        /// Adds ASP.NET Core's JWT bearer handler wired to Headless's <see cref="JwtTokenOptions"/> (default or named
        /// <paramref name="realm"/>), signing keys, automatic <c>act</c> impersonation liveness checks, and opt-in
        /// <c>sid</c> liveness checks. Can be called multiple times for distinct authentication schemes and realms.
        /// </summary>
        public AuthenticationBuilder AddHeadlessJwtBearer(
            string authenticationScheme = AuthenticationConstants.Schemes.Bearer,
            Action<JwtBearerOptions>? configureOptions = null,
            string? realm = null,
            Action<HeadlessAuthenticationAspNetCoreOptions>? configureAspNetCore = null
        )
        {
            Argument.IsNotNull(builder);
            Argument.IsNotNullOrWhiteSpace(authenticationScheme);

            builder.Services.AddOptions<
                HeadlessAuthenticationAspNetCoreOptions,
                HeadlessAuthenticationAspNetCoreOptionsValidator
            >();
            builder.Services.AddSingleton(
                new HeadlessJwtBearerSchemeRegistration(authenticationScheme, realm, configureAspNetCore)
            );
            builder.Services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IConfigureOptions<JwtBearerOptions>, ConfigureHeadlessJwtBearerOptions>()
            );
            builder.Services.TryAddEnumerable(
                ServiceDescriptor.Singleton<
                    IPostConfigureOptions<JwtBearerOptions>,
                    ConfigureHeadlessJwtBearerOptions
                >()
            );

            return configureOptions is null
                ? builder.AddJwtBearer(authenticationScheme)
                : builder.AddJwtBearer(authenticationScheme, configureOptions);
        }
    }
}
