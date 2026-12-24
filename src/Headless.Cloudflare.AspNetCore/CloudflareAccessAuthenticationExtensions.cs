// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Checks;
using Headless.Http.Resilience;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Cloudflare;

/// <summary>Registers the Cloudflare Access authentication scheme.</summary>
[PublicAPI]
[SuppressMessage(
    "Naming",
    "CA1708:Identifiers should differ by more than case",
    Justification = "C# 14 extension member blocks emit compiler-generated marker members differing only by case."
)]
public static class CloudflareAccessAuthenticationExtensions
{
    extension(AuthenticationBuilder builder)
    {
        /// <summary>
        /// Adds the Cloudflare Access scheme as <see cref="CloudflareAccessDefaults.AuthenticationScheme"/>: a request
        /// authenticates from the signed token Cloudflare Access sends in <c>Cf-Access-Jwt-Assertion</c>.
        /// </summary>
        /// <remarks>
        /// The scheme needs no <c>UseCloudflareProxy()</c>. It fetches the team's signing keys from
        /// <c>https://{TeamDomain}/cdn-cgi/access/certs</c> on the first token, and again when a token names a key it
        /// lacks. Invalid options fail host startup with <c>OptionsValidationException</c>.
        /// </remarks>
        /// <param name="configureOptions">Sets the team domain and the allowed audiences.</param>
        /// <returns>The builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configureOptions"/> is <see langword="null"/>.</exception>
        public AuthenticationBuilder AddCloudflareAccess(Action<CloudflareAccessOptions> configureOptions) =>
            builder.AddCloudflareAccess(
                CloudflareAccessDefaults.AuthenticationScheme,
                displayName: null,
                configureOptions
            );

        /// <summary>Adds the Cloudflare Access scheme under <paramref name="authenticationScheme"/>.</summary>
        /// <param name="authenticationScheme">The scheme name, one per Cloudflare Zero Trust team.</param>
        /// <param name="configureOptions">Sets the team domain and the allowed audiences.</param>
        /// <returns>The builder for chaining.</returns>
        /// <exception cref="ArgumentException"><paramref name="authenticationScheme"/> is empty or white space.</exception>
        /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
        public AuthenticationBuilder AddCloudflareAccess(
            string authenticationScheme,
            Action<CloudflareAccessOptions> configureOptions
        ) => builder.AddCloudflareAccess(authenticationScheme, displayName: null, configureOptions);

        /// <summary>Adds the Cloudflare Access scheme under <paramref name="authenticationScheme"/> and <paramref name="displayName"/>.</summary>
        /// <param name="authenticationScheme">The scheme name, one per Cloudflare Zero Trust team.</param>
        /// <param name="displayName">The scheme's display name, or <see langword="null"/> for <see cref="CloudflareAccessDefaults.DisplayName"/>.</param>
        /// <param name="configureOptions">Sets the team domain and the allowed audiences.</param>
        /// <returns>The builder for chaining.</returns>
        /// <exception cref="ArgumentException"><paramref name="authenticationScheme"/> is empty or white space.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="authenticationScheme"/> or <paramref name="configureOptions"/> is <see langword="null"/>.</exception>
        public AuthenticationBuilder AddCloudflareAccess(
            string authenticationScheme,
            string? displayName,
            Action<CloudflareAccessOptions> configureOptions
        )
        {
            Argument.IsNotNull(builder);
            Argument.IsNotNullOrWhiteSpace(authenticationScheme);
            Argument.IsNotNull(configureOptions);

            return _AddCloudflareAccess(builder, authenticationScheme, displayName, configureOptions);
        }

        /// <summary>
        /// Adds the Cloudflare Access scheme as <see cref="CloudflareAccessDefaults.AuthenticationScheme"/>, binding
        /// <see cref="CloudflareAccessOptions"/> from the <see cref="CloudflareAccessOptions.SectionPath"/>
        /// (<c>Headless:Cloudflare:Access</c>) configuration section.
        /// </summary>
        /// <returns>The builder for chaining.</returns>
        public AuthenticationBuilder AddCloudflareAccess()
        {
            Argument.IsNotNull(builder);

            builder
                .Services.AddOptions<CloudflareAccessOptions>(CloudflareAccessDefaults.AuthenticationScheme)
                .BindSection(CloudflareAccessOptions.SectionPath);

            return _AddCloudflareAccess(
                builder,
                CloudflareAccessDefaults.AuthenticationScheme,
                displayName: null,
                configureOptions: null
            );
        }

        /// <summary>
        /// Adds the Cloudflare Access scheme under <paramref name="authenticationScheme"/>, binding
        /// <see cref="CloudflareAccessOptions"/> from the <c>Headless:Cloudflare:Access:{authenticationScheme}</c>
        /// configuration section. Named schemes read only their own sub-section and never inherit values from the
        /// default section.
        /// </summary>
        /// <param name="authenticationScheme">The scheme name, one per Cloudflare Zero Trust team.</param>
        /// <returns>The builder for chaining.</returns>
        /// <exception cref="ArgumentException"><paramref name="authenticationScheme"/> is empty or white space.</exception>
        public AuthenticationBuilder AddCloudflareAccess(string authenticationScheme) =>
            builder.AddCloudflareAccess(authenticationScheme, displayName: null);

        /// <summary>
        /// Adds the Cloudflare Access scheme under <paramref name="authenticationScheme"/> and
        /// <paramref name="displayName"/>, binding <see cref="CloudflareAccessOptions"/> from the
        /// <c>Headless:Cloudflare:Access:{authenticationScheme}</c> configuration section. Named schemes read only their
        /// own sub-section and never inherit values from the default section.
        /// </summary>
        /// <param name="authenticationScheme">The scheme name, one per Cloudflare Zero Trust team.</param>
        /// <param name="displayName">The scheme's display name, or <see langword="null"/> for <see cref="CloudflareAccessDefaults.DisplayName"/>.</param>
        /// <returns>The builder for chaining.</returns>
        /// <exception cref="ArgumentException"><paramref name="authenticationScheme"/> is empty or white space.</exception>
        public AuthenticationBuilder AddCloudflareAccess(string authenticationScheme, string? displayName)
        {
            Argument.IsNotNull(builder);
            Argument.IsNotNullOrWhiteSpace(authenticationScheme);

            var sectionPath = ConfigurationPath.Combine(CloudflareAccessOptions.SectionPath, authenticationScheme);
            builder.Services.AddOptions<CloudflareAccessOptions>(authenticationScheme).BindSection(sectionPath);

            return _AddCloudflareAccess(builder, authenticationScheme, displayName, configureOptions: null);
        }

        /// <summary>
        /// Adds the Cloudflare Access scheme as <see cref="CloudflareAccessDefaults.AuthenticationScheme"/>, binding
        /// <see cref="CloudflareAccessOptions"/> from configuration.
        /// </summary>
        /// <param name="configuration">The configuration section to bind, such as <c>Cloudflare:Access</c>.</param>
        /// <returns>The builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
        public AuthenticationBuilder AddCloudflareAccess(IConfiguration configuration) =>
            builder.AddCloudflareAccess(
                CloudflareAccessDefaults.AuthenticationScheme,
                displayName: null,
                configuration
            );

        /// <summary>
        /// Adds the Cloudflare Access scheme under <paramref name="authenticationScheme"/>, binding
        /// <see cref="CloudflareAccessOptions"/> from configuration.
        /// </summary>
        /// <param name="authenticationScheme">The scheme name, one per Cloudflare Zero Trust team.</param>
        /// <param name="configuration">The configuration section to bind.</param>
        /// <returns>The builder for chaining.</returns>
        /// <exception cref="ArgumentException"><paramref name="authenticationScheme"/> is empty or white space.</exception>
        /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
        public AuthenticationBuilder AddCloudflareAccess(string authenticationScheme, IConfiguration configuration) =>
            builder.AddCloudflareAccess(authenticationScheme, displayName: null, configuration);

        /// <summary>
        /// Adds the Cloudflare Access scheme under <paramref name="authenticationScheme"/> and
        /// <paramref name="displayName"/>, binding <see cref="CloudflareAccessOptions"/> from configuration.
        /// </summary>
        /// <param name="authenticationScheme">The scheme name, one per Cloudflare Zero Trust team.</param>
        /// <param name="displayName">The scheme's display name, or <see langword="null"/> for <see cref="CloudflareAccessDefaults.DisplayName"/>.</param>
        /// <param name="configuration">The configuration section to bind.</param>
        /// <returns>The builder for chaining.</returns>
        /// <exception cref="ArgumentException"><paramref name="authenticationScheme"/> is empty or white space.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="authenticationScheme"/> or <paramref name="configuration"/> is <see langword="null"/>.</exception>
        public AuthenticationBuilder AddCloudflareAccess(
            string authenticationScheme,
            string? displayName,
            IConfiguration configuration
        )
        {
            Argument.IsNotNull(builder);
            Argument.IsNotNullOrWhiteSpace(authenticationScheme);
            Argument.IsNotNull(configuration);

            builder.Services.BindOptions<CloudflareAccessOptions>(configuration, authenticationScheme);

            return _AddCloudflareAccess(builder, authenticationScheme, displayName, configureOptions: null);
        }
    }

    private static AuthenticationBuilder _AddCloudflareAccess(
        AuthenticationBuilder builder,
        string authenticationScheme,
        string? displayName,
        Action<CloudflareAccessOptions>? configureOptions
    )
    {
        var services = builder.Services;

        services.AddOptions<CloudflareAccessOptions, CloudflareAccessOptionsValidator>(authenticationScheme);
        services.TryAddSingleton(TimeProvider.System);

        // One key cache and one client serve every Access scheme: the cache keys its entries by scheme, and the client
        // takes the absolute certificate URL per request.
        if (!services.Any(static descriptor => descriptor.ServiceType == typeof(CloudflareAccessConfigurationCache)))
        {
            services.AddSingleton<CloudflareAccessConfigurationCache>();
            services
                .AddHttpClient(CloudflareAccessConfigurationCache.HttpClientName, static client =>
                {
                    client.Timeout = Timeout.InfiniteTimeSpan;
                    client.MaxResponseContentBufferSize = CloudflareDefaults.MaxResponseBytes;
                })
                // Reading the published keys has no side effect.
                .AddEffectResilienceHandler(OutboundEffect.Safe);
        }

        return builder.AddScheme<CloudflareAccessOptions, CloudflareAccessAuthenticationHandler>(
            authenticationScheme,
            displayName ?? CloudflareAccessDefaults.DisplayName,
            configureOptions
        );
    }
}
