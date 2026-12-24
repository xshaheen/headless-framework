// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Http.Resilience;
using Headless.Sms.Cequens;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Sms;

/// <summary>
/// Extension members for selecting Cequens as the default (unkeyed) SMS provider on
/// <see cref="HeadlessSmsSetupBuilder"/>. Named instances are configured through
/// <see cref="SetupCequensNamed"/>.
/// </summary>
[PublicAPI]
public static class SetupCequens
{
    internal const string HttpClientName = "Headless:CequensSms";

    extension(HeadlessSmsSetupBuilder setup)
    {
        /// <summary>
        /// Selects Cequens, binding and validating <see cref="CequensSmsOptions"/> from the
        /// <see cref="CequensSmsOptions.SectionPath"/> (<c>Headless:Sms:Cequens</c>) configuration section.
        /// </summary>
        /// <returns>The same builder, for chaining.</returns>
        public HeadlessSmsSetupBuilder UseCequens()
        {
            setup.RegisterDefaultProvider(services =>
                AddCequensSmsCore(
                    services,
                    name: null,
                    static (s, n) =>
                        s.Configure<CequensSmsOptions, CequensSmsOptionsValidator>(CequensSmsOptions.SectionPath, n),
                    configureClient: null,
                    configureResilience: null
                )
            );

            return setup;
        }

        /// <summary>Selects Cequens, binding and validating <see cref="CequensSmsOptions"/> from configuration.</summary>
        /// <remarks>
        /// HTTP retry is disabled by default because SMS sends are not idempotent. Pass
        /// <paramref name="configureResilience"/> to opt back in (ideally after verifying the provider
        /// supports an idempotency key).
        /// </remarks>
        /// <param name="config">Configuration section containing <see cref="CequensSmsOptions"/> values.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="config"/> is <see langword="null"/>.</exception>
        public HeadlessSmsSetupBuilder UseCequens(
            IConfiguration config,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(config);

            setup.RegisterDefaultProvider(services =>
                AddCequensSmsCore(
                    services,
                    name: null,
                    (s, n) => s.Configure<CequensSmsOptions, CequensSmsOptionsValidator>(config, n),
                    configureClient,
                    configureResilience
                )
            );

            return setup;
        }

        /// <summary>Selects Cequens, configuring <see cref="CequensSmsOptions"/> via a delegate.</summary>
        /// <param name="setupAction">Delegate that populates the options.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setupAction"/> is <see langword="null"/>.</exception>
        public HeadlessSmsSetupBuilder UseCequens(
            Action<CequensSmsOptions> setupAction,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(setupAction);

            setup.RegisterDefaultProvider(services =>
                AddCequensSmsCore(
                    services,
                    name: null,
                    (s, n) => s.Configure<CequensSmsOptions, CequensSmsOptionsValidator>(setupAction, n),
                    configureClient,
                    configureResilience
                )
            );

            return setup;
        }

        /// <summary>Selects Cequens, configuring <see cref="CequensSmsOptions"/> with access to the service provider.</summary>
        /// <param name="setupAction">Delegate that populates the options, with access to the resolved service provider.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setupAction"/> is <see langword="null"/>.</exception>
        public HeadlessSmsSetupBuilder UseCequens(
            Action<CequensSmsOptions, IServiceProvider> setupAction,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(setupAction);

            setup.RegisterDefaultProvider(services =>
                AddCequensSmsCore(
                    services,
                    name: null,
                    (s, n) => s.Configure<CequensSmsOptions, CequensSmsOptionsValidator>(setupAction, n),
                    configureClient,
                    configureResilience
                )
            );

            return setup;
        }
    }

    /// <summary>
    /// Registers the Cequens SMS sender through the shared HTTP provider path: options, a per-instance HttpClient whose
    /// pipeline is derived from the declared <see cref="OutboundEffect.Unsafe"/> effect, and the default or keyed
    /// sender with its bulk forward.
    /// </summary>
    internal static void AddCequensSmsCore(
        IServiceCollection services,
        string? name,
        Action<IServiceCollection, string?> configureOptions,
        Action<HttpClient>? configureClient,
        Action<HttpStandardResilienceOptions>? configureResilience
    )
    {
        // This package resolves TimeProvider, so it guarantees one exists for default and named instances alike.
        services.TryAddSingleton(TimeProvider.System);

        // SMS sends are not idempotent: a retried send can deliver twice.
        HttpSmsProviderRegistration.AddHttpSmsProvider(
            services,
            name,
            HttpClientName,
            configureOptions,
            static (sp, httpClientName, optionsName) =>
                new CequensSmsSender(
                    sp.GetRequiredService<IHttpClientFactory>(),
                    httpClientName,
                    sp.GetRequiredService<TimeProvider>(),
                    sp.GetRequiredService<IOptionsMonitor<CequensSmsOptions>>(),
                    optionsName,
                    sp.GetRequiredService<ILogger<CequensSmsSender>>()
                ),
            OutboundEffect.Unsafe,
            configureClient,
            configureResilience
        );
    }
}

/// <summary>
/// Extension members for selecting Cequens for a named SMS instance on
/// <see cref="HeadlessSmsInstanceBuilder"/>. The instance owns its own named options, HttpClient (and
/// resilience pipeline), token cache, and keyed sender; it never shares them with the default sender or
/// other named instances.
/// </summary>
[PublicAPI]
public static class SetupCequensNamed
{
    extension(HeadlessSmsInstanceBuilder instance)
    {
        /// <summary>
        /// Uses Cequens for this named instance, binding and validating <see cref="CequensSmsOptions"/> from the
        /// <c>Headless:Sms:Cequens:{name}</c> configuration section. Named instances read only their own
        /// sub-section and never inherit values from the default section.
        /// </summary>
        /// <returns>The instance builder, for chaining.</returns>
        public HeadlessSmsInstanceBuilder UseCequens()
        {
            var name = instance.Name;
            var sectionPath = ConfigurationPath.Combine(CequensSmsOptions.SectionPath, name);

            instance.RegisterProvider(services =>
                SetupCequens.AddCequensSmsCore(
                    services,
                    name,
                    (s, n) => s.Configure<CequensSmsOptions, CequensSmsOptionsValidator>(sectionPath, n),
                    configureClient: null,
                    configureResilience: null
                )
            );

            return instance;
        }

        /// <summary>Uses Cequens for this named instance, binding and validating <see cref="CequensSmsOptions"/> from configuration.</summary>
        /// <remarks>
        /// HTTP retry is disabled by default because SMS sends are not idempotent. Pass
        /// <paramref name="configureResilience"/> to opt back in (ideally after verifying the provider
        /// supports an idempotency key).
        /// </remarks>
        /// <param name="config">Configuration section containing <see cref="CequensSmsOptions"/> values.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The instance builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="config"/> is <see langword="null"/>.</exception>
        public HeadlessSmsInstanceBuilder UseCequens(
            IConfiguration config,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(config);

            var name = instance.Name;

            instance.RegisterProvider(services =>
                SetupCequens.AddCequensSmsCore(
                    services,
                    name,
                    (s, n) => s.Configure<CequensSmsOptions, CequensSmsOptionsValidator>(config, n),
                    configureClient,
                    configureResilience
                )
            );

            return instance;
        }

        /// <summary>Uses Cequens for this named instance, configuring <see cref="CequensSmsOptions"/> via a delegate.</summary>
        /// <param name="setupAction">Delegate that populates the options.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The instance builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setupAction"/> is <see langword="null"/>.</exception>
        public HeadlessSmsInstanceBuilder UseCequens(
            Action<CequensSmsOptions> setupAction,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(setupAction);

            var name = instance.Name;

            instance.RegisterProvider(services =>
                SetupCequens.AddCequensSmsCore(
                    services,
                    name,
                    (s, n) => s.Configure<CequensSmsOptions, CequensSmsOptionsValidator>(setupAction, n),
                    configureClient,
                    configureResilience
                )
            );

            return instance;
        }

        /// <summary>Uses Cequens for this named instance, configuring <see cref="CequensSmsOptions"/> with access to the service provider.</summary>
        /// <param name="setupAction">Delegate that populates the options, with access to the resolved service provider.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The instance builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setupAction"/> is <see langword="null"/>.</exception>
        public HeadlessSmsInstanceBuilder UseCequens(
            Action<CequensSmsOptions, IServiceProvider> setupAction,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(setupAction);

            var name = instance.Name;

            instance.RegisterProvider(services =>
                SetupCequens.AddCequensSmsCore(
                    services,
                    name,
                    (s, n) => s.Configure<CequensSmsOptions, CequensSmsOptionsValidator>(setupAction, n),
                    configureClient,
                    configureResilience
                )
            );

            return instance;
        }
    }
}
