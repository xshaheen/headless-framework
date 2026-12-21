// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Http.Resilience;
using Headless.Sms.VictoryLink;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Sms;

/// <summary>
/// Extension members for selecting VictoryLink as the default (unkeyed) SMS provider on
/// <see cref="HeadlessSmsSetupBuilder"/>. Named instances are configured through
/// <see cref="SetupVictoryLinkNamed"/>.
/// </summary>
[PublicAPI]
public static class SetupVictoryLink
{
    internal const string HttpClientName = "Headless:VictoryLinkSms";

    extension(HeadlessSmsSetupBuilder setup)
    {
        /// <summary>
        /// Selects VictoryLink, binding and validating <see cref="VictoryLinkSmsOptions"/> from the
        /// <see cref="VictoryLinkSmsOptions.SectionPath"/> (<c>Headless:Sms:VictoryLink</c>) configuration section.
        /// </summary>
        /// <returns>The same builder, for chaining.</returns>
        public HeadlessSmsSetupBuilder UseVictoryLink()
        {
            setup.RegisterDefaultProvider(services =>
                AddVictoryLinkSmsCore(
                    services,
                    name: null,
                    static (s, n) =>
                        s.Configure<VictoryLinkSmsOptions, VictoryLinkSmsOptionsValidator>(
                            VictoryLinkSmsOptions.SectionPath,
                            n
                        ),
                    configureClient: null,
                    configureResilience: null
                )
            );

            return setup;
        }

        /// <summary>Selects VictoryLink, binding and validating <see cref="VictoryLinkSmsOptions"/> from configuration.</summary>
        /// <remarks>
        /// HTTP retry is disabled by default because SMS sends are not idempotent. Pass
        /// <paramref name="configureResilience"/> to opt back in.
        /// </remarks>
        /// <param name="config">Configuration section containing <see cref="VictoryLinkSmsOptions"/> values.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="config"/> is <see langword="null"/>.</exception>
        public HeadlessSmsSetupBuilder UseVictoryLink(
            IConfiguration config,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(config);

            setup.RegisterDefaultProvider(services =>
                AddVictoryLinkSmsCore(
                    services,
                    name: null,
                    (s, n) => s.Configure<VictoryLinkSmsOptions, VictoryLinkSmsOptionsValidator>(config, n),
                    configureClient,
                    configureResilience
                )
            );

            return setup;
        }

        /// <summary>Selects VictoryLink, configuring <see cref="VictoryLinkSmsOptions"/> via a delegate.</summary>
        /// <param name="setupAction">Delegate that populates the options.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setupAction"/> is <see langword="null"/>.</exception>
        public HeadlessSmsSetupBuilder UseVictoryLink(
            Action<VictoryLinkSmsOptions> setupAction,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(setupAction);

            setup.RegisterDefaultProvider(services =>
                AddVictoryLinkSmsCore(
                    services,
                    name: null,
                    (s, n) => s.Configure<VictoryLinkSmsOptions, VictoryLinkSmsOptionsValidator>(setupAction, n),
                    configureClient,
                    configureResilience
                )
            );

            return setup;
        }

        /// <summary>Selects VictoryLink, configuring <see cref="VictoryLinkSmsOptions"/> with access to the service provider.</summary>
        /// <param name="setupAction">Delegate that populates the options, with access to the resolved service provider.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setupAction"/> is <see langword="null"/>.</exception>
        public HeadlessSmsSetupBuilder UseVictoryLink(
            Action<VictoryLinkSmsOptions, IServiceProvider> setupAction,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(setupAction);

            setup.RegisterDefaultProvider(services =>
                AddVictoryLinkSmsCore(
                    services,
                    name: null,
                    (s, n) => s.Configure<VictoryLinkSmsOptions, VictoryLinkSmsOptionsValidator>(setupAction, n),
                    configureClient,
                    configureResilience
                )
            );

            return setup;
        }
    }

    /// <summary>
    /// Registers the VictoryLink SMS sender through the shared HTTP provider path: options, a per-instance HttpClient whose
    /// pipeline is derived from the declared <see cref="OutboundEffect.Unsafe"/> effect, and the default or keyed
    /// sender with its bulk forward.
    /// </summary>
    internal static void AddVictoryLinkSmsCore(
        IServiceCollection services,
        string? name,
        Action<IServiceCollection, string?> configureOptions,
        Action<HttpClient>? configureClient,
        Action<HttpStandardResilienceOptions>? configureResilience
    )
    {
        // SMS sends are not idempotent: a retried send can deliver twice.
        HttpSmsProviderRegistration.AddHttpSmsProvider(
            services,
            name,
            HttpClientName,
            configureOptions,
            static (sp, httpClientName, optionsName) =>
                new VictoryLinkSmsSender(
                    sp.GetRequiredService<IHttpClientFactory>(),
                    httpClientName,
                    sp.GetRequiredService<IOptionsMonitor<VictoryLinkSmsOptions>>(),
                    optionsName,
                    sp.GetRequiredService<ILogger<VictoryLinkSmsSender>>()
                ),
            OutboundEffect.Unsafe,
            configureClient,
            configureResilience
        );
    }
}

/// <summary>
/// Extension members for selecting VictoryLink for a named SMS instance on
/// <see cref="HeadlessSmsInstanceBuilder"/>. The instance owns its own named options, HttpClient (and
/// resilience pipeline), and keyed sender; it never shares them with the default sender or other named
/// instances.
/// </summary>
[PublicAPI]
public static class SetupVictoryLinkNamed
{
    extension(HeadlessSmsInstanceBuilder instance)
    {
        /// <summary>
        /// Uses VictoryLink for this named instance, binding and validating <see cref="VictoryLinkSmsOptions"/>
        /// from the <c>Headless:Sms:VictoryLink:{name}</c> configuration section. Named instances read only their
        /// own sub-section and never inherit values from the default section.
        /// </summary>
        /// <returns>The instance builder, for chaining.</returns>
        public HeadlessSmsInstanceBuilder UseVictoryLink()
        {
            var name = instance.Name;
            var sectionPath = ConfigurationPath.Combine(VictoryLinkSmsOptions.SectionPath, name);

            instance.RegisterProvider(services =>
                SetupVictoryLink.AddVictoryLinkSmsCore(
                    services,
                    name,
                    (s, n) => s.Configure<VictoryLinkSmsOptions, VictoryLinkSmsOptionsValidator>(sectionPath, n),
                    configureClient: null,
                    configureResilience: null
                )
            );

            return instance;
        }

        /// <summary>Uses VictoryLink for this named instance, binding and validating <see cref="VictoryLinkSmsOptions"/> from configuration.</summary>
        /// <remarks>
        /// HTTP retry is disabled by default because SMS sends are not idempotent. Pass
        /// <paramref name="configureResilience"/> to opt back in (ideally after verifying the provider
        /// supports an idempotency key).
        /// </remarks>
        /// <param name="config">Configuration section containing <see cref="VictoryLinkSmsOptions"/> values.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The instance builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="config"/> is <see langword="null"/>.</exception>
        public HeadlessSmsInstanceBuilder UseVictoryLink(
            IConfiguration config,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(config);

            var name = instance.Name;

            instance.RegisterProvider(services =>
                SetupVictoryLink.AddVictoryLinkSmsCore(
                    services,
                    name,
                    (s, n) => s.Configure<VictoryLinkSmsOptions, VictoryLinkSmsOptionsValidator>(config, n),
                    configureClient,
                    configureResilience
                )
            );

            return instance;
        }

        /// <summary>Uses VictoryLink for this named instance, configuring <see cref="VictoryLinkSmsOptions"/> via a delegate.</summary>
        /// <param name="setupAction">Delegate that populates the options.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The instance builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setupAction"/> is <see langword="null"/>.</exception>
        public HeadlessSmsInstanceBuilder UseVictoryLink(
            Action<VictoryLinkSmsOptions> setupAction,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(setupAction);

            var name = instance.Name;

            instance.RegisterProvider(services =>
                SetupVictoryLink.AddVictoryLinkSmsCore(
                    services,
                    name,
                    (s, n) => s.Configure<VictoryLinkSmsOptions, VictoryLinkSmsOptionsValidator>(setupAction, n),
                    configureClient,
                    configureResilience
                )
            );

            return instance;
        }

        /// <summary>Uses VictoryLink for this named instance, configuring <see cref="VictoryLinkSmsOptions"/> with access to the service provider.</summary>
        /// <param name="setupAction">Delegate that populates the options, with access to the resolved service provider.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The instance builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setupAction"/> is <see langword="null"/>.</exception>
        public HeadlessSmsInstanceBuilder UseVictoryLink(
            Action<VictoryLinkSmsOptions, IServiceProvider> setupAction,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(setupAction);

            var name = instance.Name;

            instance.RegisterProvider(services =>
                SetupVictoryLink.AddVictoryLinkSmsCore(
                    services,
                    name,
                    (s, n) => s.Configure<VictoryLinkSmsOptions, VictoryLinkSmsOptionsValidator>(setupAction, n),
                    configureClient,
                    configureResilience
                )
            );

            return instance;
        }
    }
}
