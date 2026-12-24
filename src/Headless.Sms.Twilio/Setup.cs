// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Http.Resilience;
using Headless.Sms.Twilio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Twilio.Clients;

namespace Headless.Sms;

/// <summary>
/// Extension members for selecting Twilio as the default (unkeyed) SMS provider on
/// <see cref="HeadlessSmsSetupBuilder"/>. Named instances are configured through
/// <see cref="SetupTwilioNamed"/>.
/// </summary>
[PublicAPI]
public static class SetupTwilio
{
    internal const string HttpClientName = "Headless:TwilioSms";
    private static readonly TimeSpan _PooledConnectionLifetime = TimeSpan.FromMinutes(2);

    extension(HeadlessSmsSetupBuilder setup)
    {
        /// <summary>
        /// Selects Twilio, binding and validating <see cref="TwilioSmsOptions"/> from the
        /// <see cref="TwilioSmsOptions.SectionPath"/> (<c>Headless:Sms:Twilio</c>) configuration section.
        /// </summary>
        /// <returns>The same builder, for chaining.</returns>
        public HeadlessSmsSetupBuilder UseTwilio()
        {
            setup.RegisterDefaultProvider(services =>
                AddTwilioSmsCore(
                    services,
                    name: null,
                    static (s, n) =>
                        s.Configure<TwilioSmsOptions, TwilioSmsOptionsValidator>(TwilioSmsOptions.SectionPath, n),
                    configureClient: null,
                    configureResilience: null
                )
            );

            return setup;
        }

        /// <summary>Selects Twilio, binding and validating <see cref="TwilioSmsOptions"/> from configuration.</summary>
        /// <remarks>
        /// HTTP retry is disabled by default because SMS sends are not idempotent. Pass
        /// <paramref name="configureResilience"/> to opt back in.
        /// </remarks>
        /// <param name="config">Configuration section containing <see cref="TwilioSmsOptions"/> values.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="config"/> is <see langword="null"/>.</exception>
        public HeadlessSmsSetupBuilder UseTwilio(
            IConfiguration config,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(config);

            setup.RegisterDefaultProvider(services =>
                AddTwilioSmsCore(
                    services,
                    name: null,
                    (s, n) => s.Configure<TwilioSmsOptions, TwilioSmsOptionsValidator>(config, n),
                    configureClient,
                    configureResilience
                )
            );

            return setup;
        }

        /// <summary>Selects Twilio, configuring <see cref="TwilioSmsOptions"/> via a delegate.</summary>
        /// <param name="setupAction">Delegate that populates the options.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setupAction"/> is <see langword="null"/>.</exception>
        public HeadlessSmsSetupBuilder UseTwilio(
            Action<TwilioSmsOptions> setupAction,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(setupAction);

            setup.RegisterDefaultProvider(services =>
                AddTwilioSmsCore(
                    services,
                    name: null,
                    (s, n) => s.Configure<TwilioSmsOptions, TwilioSmsOptionsValidator>(setupAction, n),
                    configureClient,
                    configureResilience
                )
            );

            return setup;
        }

        /// <summary>Selects Twilio, configuring <see cref="TwilioSmsOptions"/> with access to the service provider.</summary>
        /// <param name="setupAction">Delegate that populates the options, with access to the resolved service provider.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setupAction"/> is <see langword="null"/>.</exception>
        public HeadlessSmsSetupBuilder UseTwilio(
            Action<TwilioSmsOptions, IServiceProvider> setupAction,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(setupAction);

            setup.RegisterDefaultProvider(services =>
                AddTwilioSmsCore(
                    services,
                    name: null,
                    (s, n) => s.Configure<TwilioSmsOptions, TwilioSmsOptionsValidator>(setupAction, n),
                    configureClient,
                    configureResilience
                )
            );

            return setup;
        }
    }

    /// <summary>
    /// The Twilio HttpClient name doubles as the resilience-pipeline key, so each named instance gets its
    /// own client registration (and pipeline) suffixed with the instance name.
    /// </summary>
    internal static string GetHttpClientName(string? name)
    {
        return name is null ? HttpClientName : $"{HttpClientName}:{name}";
    }

    /// <summary>
    /// Registers the Twilio SMS sender. <paramref name="name"/> <see langword="null"/> registers the default
    /// (unkeyed) sender and an overridable <see cref="ITwilioRestClient"/> (<c>TryAddSingleton</c>, so a
    /// host-supplied client wins); a non-null name registers a keyed sender, a keyed
    /// <see cref="ITwilioRestClient"/> built from that name's options and per-name HttpClient, named options,
    /// and a per-name HttpClient with its own resilience pipeline. Every factory reads the options snapshot
    /// for its own name (<c>IOptionsMonitor.Get(name)</c>) so keyed settings never bleed across instances —
    /// keyed DI does not cascade the key to ctor dependencies, and a keyed sender must not read
    /// <c>CurrentValue</c> (which binds the default). Twilio sends to one recipient per API call, so no
    /// <see cref="IBulkSmsSender"/> forward is registered.
    /// </summary>
    internal static void AddTwilioSmsCore(
        IServiceCollection services,
        string? name,
        Action<IServiceCollection, string?> configureOptions,
        Action<HttpClient>? configureClient,
        Action<HttpStandardResilienceOptions>? configureResilience
    )
    {
        configureOptions(services, name);

        var httpClientName = GetHttpClientName(name);

        var httpClientBuilder = configureClient is null
            ? services.AddHttpClient(httpClientName)
            : services.AddHttpClient(httpClientName, configureClient);

        // ITwilioRestClient is registered as a singleton and captures one HttpClient from IHttpClientFactory.
        // Pinning a factory client defeats its 2-minute handler rotation, so disable handler rotation and bound
        // pooled connection lifetimes on the primary handler instead so DNS changes still take effect.
        httpClientBuilder.SetHandlerLifetime(Timeout.InfiniteTimeSpan);

        // Adjust the effective primary handler rather than replacing it, so transport settings the host gave this
        // client (proxy, certificates, timeouts) survive. A post-configure action runs after every Configure, so it
        // sees a handler the host registered before or after UseTwilio.
        services.PostConfigure<HttpClientFactoryOptions>(httpClientName, static options =>
            options.HttpMessageHandlerBuilderActions.Add(static builder =>
                _ConfigurePrimaryHandler(builder.PrimaryHandler)
            )
        );

        // SMS sends are not idempotent: a retried send can deliver twice. Twilio keeps a hand-written setup (its
        // sender wraps an SDK ITwilioRestClient the provider template cannot construct), but its pipeline is still
        // derived from the declared effect, so a host-wide default handler cannot re-enable retry.
        httpClientBuilder.AddEffectResilienceHandler(OutboundEffect.Unsafe, configureResilience: configureResilience);

        if (name is null)
        {
            services.TryAddSingleton<TwilioResponseStatusCapture>();
            httpClientBuilder.AddHttpMessageHandler(static sp => new TwilioResponseStatusHandler(
                sp.GetRequiredService<TwilioResponseStatusCapture>()
            ));

            services.TryAddSingleton<ITwilioRestClient>(static sp =>
                _CreateTwilioClient(sp, HttpClientName, optionsName: null)
            );

            services.TryAddSingleton<ITwilioWebhookValidator>(static sp => new TwilioWebhookValidator(
                sp.GetRequiredService<IOptionsMonitor<TwilioSmsOptions>>(),
                optionsName: null
            ));

            services.AddSingleton<ISmsSender>(static sp => new TwilioSmsSender(
                sp.GetRequiredService<ITwilioRestClient>(),
                sp.GetRequiredService<TwilioResponseStatusCapture>(),
                sp.GetRequiredService<IOptionsMonitor<TwilioSmsOptions>>(),
                optionsName: null,
                sp.GetRequiredService<ILogger<TwilioSmsSender>>()
            ));

            return;
        }

        services.AddKeyedSingleton<TwilioResponseStatusCapture>(name);
        httpClientBuilder.AddHttpMessageHandler(sp => new TwilioResponseStatusHandler(
            sp.GetRequiredKeyedService<TwilioResponseStatusCapture>(name)
        ));

        services.AddKeyedSingleton<ITwilioRestClient>(name, (sp, _) => _CreateTwilioClient(sp, httpClientName, name));

        services.AddKeyedSingleton<ITwilioWebhookValidator>(name, (sp, _) =>
            new TwilioWebhookValidator(sp.GetRequiredService<IOptionsMonitor<TwilioSmsOptions>>(), name)
        );

        services.AddKeyedSingleton<ISmsSender>(name, (sp, _) =>
            new TwilioSmsSender(
                sp.GetRequiredKeyedService<ITwilioRestClient>(name),
                sp.GetRequiredKeyedService<TwilioResponseStatusCapture>(name),
                sp.GetRequiredService<IOptionsMonitor<TwilioSmsOptions>>(),
                name,
                sp.GetRequiredService<ILogger<TwilioSmsSender>>()
            )
        );
    }

    private static void _ConfigurePrimaryHandler(HttpMessageHandler handler)
    {
        // Twilio's REST API never redirects. Following one would resend the account credentials and the
        // non-idempotent send POST to another origin, so redirects stay off whatever handler the host supplied.
        switch (handler)
        {
            case SocketsHttpHandler sockets:
                sockets.AllowAutoRedirect = false;

                // Keep a lifetime the host chose; bound only the unbounded default.
                if (sockets.PooledConnectionLifetime == Timeout.InfiniteTimeSpan)
                {
                    sockets.PooledConnectionLifetime = _PooledConnectionLifetime;
                }

                break;
            // HttpClientHandler hides its pool lifetime, so a host that picks it keeps unbounded pooled connections;
            // the docs steer hosts to SocketsHttpHandler instead of rejecting a transport they chose deliberately.
            case HttpClientHandler clientHandler:
                clientHandler.AllowAutoRedirect = false;
                break;
        }
    }

    private static TwilioRestClient _CreateTwilioClient(
        IServiceProvider serviceProvider,
        string httpClientName,
        string? optionsName
    )
    {
        var options = serviceProvider.GetRequiredService<IOptionsMonitor<TwilioSmsOptions>>().Get(optionsName);
        var httpClient = serviceProvider.GetRequiredService<IHttpClientFactory>().CreateClient(httpClientName);
        var useApiKey = !string.IsNullOrEmpty(options.ApiKeySid);

        return new TwilioRestClient(
            username: useApiKey ? options.ApiKeySid : options.Sid,
            password: useApiKey ? options.ApiKeySecret : options.AuthToken,
            accountSid: options.Sid,
            region: options.Region,
            httpClient: new global::Twilio.Http.SystemNetHttpClient(httpClient),
            edge: options.Edge
        );
    }
}

/// <summary>
/// Extension members for selecting Twilio for a named SMS instance on
/// <see cref="HeadlessSmsInstanceBuilder"/>. The instance owns its own named options, HttpClient (and
/// resilience pipeline), keyed <see cref="ITwilioRestClient"/>, and keyed sender; it never shares them with
/// the default sender or other named instances.
/// </summary>
[PublicAPI]
public static class SetupTwilioNamed
{
    extension(HeadlessSmsInstanceBuilder instance)
    {
        /// <summary>
        /// Uses Twilio for this named instance, binding and validating <see cref="TwilioSmsOptions"/> from the
        /// <c>Headless:Sms:Twilio:{name}</c> configuration section. Named instances read only their own
        /// sub-section and never inherit values from the default section.
        /// </summary>
        /// <returns>The instance builder, for chaining.</returns>
        public HeadlessSmsInstanceBuilder UseTwilio()
        {
            var name = instance.Name;
            var sectionPath = ConfigurationPath.Combine(TwilioSmsOptions.SectionPath, name);

            instance.RegisterProvider(services =>
                SetupTwilio.AddTwilioSmsCore(
                    services,
                    name,
                    (s, n) => s.Configure<TwilioSmsOptions, TwilioSmsOptionsValidator>(sectionPath, n),
                    configureClient: null,
                    configureResilience: null
                )
            );

            return instance;
        }

        /// <summary>Uses Twilio for this named instance, binding and validating <see cref="TwilioSmsOptions"/> from configuration.</summary>
        /// <remarks>
        /// HTTP retry is disabled by default because SMS sends are not idempotent. Pass
        /// <paramref name="configureResilience"/> to opt back in.
        /// </remarks>
        /// <param name="config">Configuration section containing <see cref="TwilioSmsOptions"/> values.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The instance builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="config"/> is <see langword="null"/>.</exception>
        public HeadlessSmsInstanceBuilder UseTwilio(
            IConfiguration config,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(config);

            var name = instance.Name;

            instance.RegisterProvider(services =>
                SetupTwilio.AddTwilioSmsCore(
                    services,
                    name,
                    (s, n) => s.Configure<TwilioSmsOptions, TwilioSmsOptionsValidator>(config, n),
                    configureClient,
                    configureResilience
                )
            );

            return instance;
        }

        /// <summary>Uses Twilio for this named instance, configuring <see cref="TwilioSmsOptions"/> via a delegate.</summary>
        /// <param name="setupAction">Delegate that populates the options.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The instance builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setupAction"/> is <see langword="null"/>.</exception>
        public HeadlessSmsInstanceBuilder UseTwilio(
            Action<TwilioSmsOptions> setupAction,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(setupAction);

            var name = instance.Name;

            instance.RegisterProvider(services =>
                SetupTwilio.AddTwilioSmsCore(
                    services,
                    name,
                    (s, n) => s.Configure<TwilioSmsOptions, TwilioSmsOptionsValidator>(setupAction, n),
                    configureClient,
                    configureResilience
                )
            );

            return instance;
        }

        /// <summary>Uses Twilio for this named instance, configuring <see cref="TwilioSmsOptions"/> with access to the service provider.</summary>
        /// <param name="setupAction">Delegate that populates the options, with access to the resolved service provider.</param>
        /// <param name="configureClient">Optional delegate to further configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The instance builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setupAction"/> is <see langword="null"/>.</exception>
        public HeadlessSmsInstanceBuilder UseTwilio(
            Action<TwilioSmsOptions, IServiceProvider> setupAction,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(setupAction);

            var name = instance.Name;

            instance.RegisterProvider(services =>
                SetupTwilio.AddTwilioSmsCore(
                    services,
                    name,
                    (s, n) => s.Configure<TwilioSmsOptions, TwilioSmsOptionsValidator>(setupAction, n),
                    configureClient,
                    configureResilience
                )
            );

            return instance;
        }
    }
}
