// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Http.Resilience;
using Headless.Sms.Infobip;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Sms;

/// <summary>
/// Extension members for selecting Infobip as the default (unkeyed) SMS provider on
/// <see cref="HeadlessSmsSetupBuilder"/>. Named instances are configured through
/// <see cref="SetupInfobipNamed"/>.
/// </summary>
[PublicAPI]
public static class SetupInfobip
{
    internal const string HttpClientName = "Headless:InfobipSms";

    extension(HeadlessSmsSetupBuilder setup)
    {
        /// <summary>
        /// Selects Infobip, binding and validating <see cref="InfobipSmsOptions"/> from the
        /// <see cref="InfobipSmsOptions.SectionPath"/> (<c>Headless:Sms:Infobip</c>) configuration section.
        /// </summary>
        /// <returns>The same builder, for chaining.</returns>
        public HeadlessSmsSetupBuilder UseInfobip()
        {
            setup.RegisterDefaultProvider(services =>
                AddInfobipSmsCore(
                    services,
                    name: null,
                    static (s, n) =>
                        s.Configure<InfobipSmsOptions, InfobipSmsOptionsValidator>(InfobipSmsOptions.SectionPath, n),
                    configureClient: null,
                    configureResilience: null
                )
            );

            return setup;
        }

        /// <summary>Selects Infobip, binding and validating <see cref="InfobipSmsOptions"/> from configuration.</summary>
        /// <remarks>
        /// HTTP retry is disabled by default because SMS sends are not idempotent. Pass
        /// <paramref name="configureResilience"/> to opt back in.
        /// </remarks>
        /// <param name="config">Configuration section containing <see cref="InfobipSmsOptions"/> values.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="config"/> is <see langword="null"/>.</exception>
        public HeadlessSmsSetupBuilder UseInfobip(
            IConfiguration config,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(config);

            setup.RegisterDefaultProvider(services =>
                AddInfobipSmsCore(
                    services,
                    name: null,
                    (s, n) => s.Configure<InfobipSmsOptions, InfobipSmsOptionsValidator>(config, n),
                    configureClient,
                    configureResilience
                )
            );

            return setup;
        }

        /// <summary>Selects Infobip, configuring <see cref="InfobipSmsOptions"/> via a delegate.</summary>
        /// <param name="setupAction">Delegate that populates the options.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setupAction"/> is <see langword="null"/>.</exception>
        public HeadlessSmsSetupBuilder UseInfobip(
            Action<InfobipSmsOptions> setupAction,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(setupAction);

            setup.RegisterDefaultProvider(services =>
                AddInfobipSmsCore(
                    services,
                    name: null,
                    (s, n) => s.Configure<InfobipSmsOptions, InfobipSmsOptionsValidator>(setupAction, n),
                    configureClient,
                    configureResilience
                )
            );

            return setup;
        }

        /// <summary>Selects Infobip, configuring <see cref="InfobipSmsOptions"/> with access to the service provider.</summary>
        /// <param name="setupAction">Delegate that populates the options, with access to the resolved service provider.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setupAction"/> is <see langword="null"/>.</exception>
        public HeadlessSmsSetupBuilder UseInfobip(
            Action<InfobipSmsOptions, IServiceProvider> setupAction,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(setupAction);

            setup.RegisterDefaultProvider(services =>
                AddInfobipSmsCore(
                    services,
                    name: null,
                    (s, n) => s.Configure<InfobipSmsOptions, InfobipSmsOptionsValidator>(setupAction, n),
                    configureClient,
                    configureResilience
                )
            );

            return setup;
        }
    }

    /// <summary>
    /// Registers the Infobip SMS sender through the shared HTTP provider path: options, a per-instance HttpClient whose
    /// pipeline is derived from the declared <see cref="OutboundEffect.Unsafe"/> effect, and the default or keyed
    /// sender with its bulk forward.
    /// </summary>
    internal static void AddInfobipSmsCore(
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
                new InfobipSmsSender(
                    sp.GetRequiredService<IHttpClientFactory>(),
                    httpClientName,
                    sp.GetRequiredService<IOptionsMonitor<InfobipSmsOptions>>(),
                    optionsName,
                    sp.GetRequiredService<ILogger<InfobipSmsSender>>()
                ),
            OutboundEffect.Unsafe,
            configureClient,
            configureResilience
        );
    }
}

/// <summary>
/// Extension members for selecting Infobip for a named SMS instance on
/// <see cref="HeadlessSmsInstanceBuilder"/>. The instance owns its own named options, HttpClient (and
/// resilience pipeline), and keyed sender; it never shares them with the default sender or other named
/// instances.
/// </summary>
[PublicAPI]
public static class SetupInfobipNamed
{
    extension(HeadlessSmsInstanceBuilder instance)
    {
        /// <summary>
        /// Uses Infobip for this named instance, binding and validating <see cref="InfobipSmsOptions"/> from the
        /// <c>Headless:Sms:Infobip:{name}</c> configuration section. Named instances read only their own
        /// sub-section and never inherit values from the default section.
        /// </summary>
        /// <returns>The instance builder, for chaining.</returns>
        public HeadlessSmsInstanceBuilder UseInfobip()
        {
            var name = instance.Name;
            var sectionPath = ConfigurationPath.Combine(InfobipSmsOptions.SectionPath, name);

            instance.RegisterProvider(services =>
                SetupInfobip.AddInfobipSmsCore(
                    services,
                    name,
                    (s, n) => s.Configure<InfobipSmsOptions, InfobipSmsOptionsValidator>(sectionPath, n),
                    configureClient: null,
                    configureResilience: null
                )
            );

            return instance;
        }

        /// <summary>Uses Infobip for this named instance, binding and validating <see cref="InfobipSmsOptions"/> from configuration.</summary>
        /// <remarks>
        /// HTTP retry is disabled by default because SMS sends are not idempotent. Pass
        /// <paramref name="configureResilience"/> to opt back in (ideally after verifying the provider
        /// supports an idempotency key).
        /// </remarks>
        /// <param name="config">Configuration section containing <see cref="InfobipSmsOptions"/> values.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The instance builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="config"/> is <see langword="null"/>.</exception>
        public HeadlessSmsInstanceBuilder UseInfobip(
            IConfiguration config,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(config);

            var name = instance.Name;

            instance.RegisterProvider(services =>
                SetupInfobip.AddInfobipSmsCore(
                    services,
                    name,
                    (s, n) => s.Configure<InfobipSmsOptions, InfobipSmsOptionsValidator>(config, n),
                    configureClient,
                    configureResilience
                )
            );

            return instance;
        }

        /// <summary>Uses Infobip for this named instance, configuring <see cref="InfobipSmsOptions"/> via a delegate.</summary>
        /// <param name="setupAction">Delegate that populates the options.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The instance builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setupAction"/> is <see langword="null"/>.</exception>
        public HeadlessSmsInstanceBuilder UseInfobip(
            Action<InfobipSmsOptions> setupAction,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(setupAction);

            var name = instance.Name;

            instance.RegisterProvider(services =>
                SetupInfobip.AddInfobipSmsCore(
                    services,
                    name,
                    (s, n) => s.Configure<InfobipSmsOptions, InfobipSmsOptionsValidator>(setupAction, n),
                    configureClient,
                    configureResilience
                )
            );

            return instance;
        }

        /// <summary>Uses Infobip for this named instance, configuring <see cref="InfobipSmsOptions"/> with access to the service provider.</summary>
        /// <param name="setupAction">Delegate that populates the options, with access to the resolved service provider.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The instance builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setupAction"/> is <see langword="null"/>.</exception>
        public HeadlessSmsInstanceBuilder UseInfobip(
            Action<InfobipSmsOptions, IServiceProvider> setupAction,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(setupAction);

            var name = instance.Name;

            instance.RegisterProvider(services =>
                SetupInfobip.AddInfobipSmsCore(
                    services,
                    name,
                    (s, n) => s.Configure<InfobipSmsOptions, InfobipSmsOptionsValidator>(setupAction, n),
                    configureClient,
                    configureResilience
                )
            );

            return instance;
        }
    }
}
