// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Emails.Resend;
using Headless.Http.Resilience;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Emails;

/// <summary>
/// Registers Resend as the default (unkeyed) email provider on <see cref="HeadlessEmailsSetupBuilder"/>.
/// Named instances are configured through <see cref="SetupResendNamed"/>.
/// </summary>
public static class SetupResend
{
    internal const string HttpClientName = "Headless:ResendEmail";

    extension(HeadlessEmailsSetupBuilder setup)
    {
        /// <summary>
        /// Registers Resend as the default email provider, binding and validating <see cref="ResendEmailOptions"/>
        /// from the <see cref="ResendEmailOptions.SectionPath"/> (<c>Headless:Emails:Resend</c>) configuration
        /// section.
        /// </summary>
        /// <returns>The builder instance.</returns>
        public HeadlessEmailsSetupBuilder UseResend()
        {
            setup.RegisterDefaultProvider(services =>
                AddResendCore(
                    services,
                    name: null,
                    static (s, n) =>
                        s.Configure<ResendEmailOptions, ResendEmailOptionsValidator>(ResendEmailOptions.SectionPath, n),
                    configureClient: null,
                    configureResilience: null
                )
            );

            return setup;
        }

        /// <summary>
        /// Registers Resend as the default email provider, binding and validating <see cref="ResendEmailOptions"/>
        /// from the supplied configuration section.
        /// </summary>
        /// <remarks>
        /// Automatic HTTP retry is disabled by default (<see cref="OutboundEffect.Unsafe"/>) because email sends
        /// without an <see cref="SendSingleEmailRequest.IdempotencyKey"/> are not idempotent. Pass
        /// <paramref name="configureResilience"/> to opt in when callers always supply an idempotency key.
        /// </remarks>
        /// <param name="config">The configuration section that maps to <see cref="ResendEmailOptions"/>.</param>
        /// <param name="configureClient">Optional delegate to configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The builder instance.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="config"/> is <see langword="null"/>.</exception>
        public HeadlessEmailsSetupBuilder UseResend(
            IConfiguration config,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(config);

            setup.RegisterDefaultProvider(services =>
                AddResendCore(
                    services,
                    name: null,
                    (s, n) => s.Configure<ResendEmailOptions, ResendEmailOptionsValidator>(config, n),
                    configureClient,
                    configureResilience
                )
            );

            return setup;
        }

        /// <summary>
        /// Registers Resend as the default email provider, configuring <see cref="ResendEmailOptions"/> through
        /// a delegate.
        /// </summary>
        /// <param name="configure">A delegate that populates the options.</param>
        /// <param name="configureClient">Optional delegate to configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The builder instance.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessEmailsSetupBuilder UseResend(
            Action<ResendEmailOptions> configure,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(configure);

            setup.RegisterDefaultProvider(services =>
                AddResendCore(
                    services,
                    name: null,
                    (s, n) => s.Configure<ResendEmailOptions, ResendEmailOptionsValidator>(configure, n),
                    configureClient,
                    configureResilience
                )
            );

            return setup;
        }

        /// <summary>
        /// Registers Resend as the default email provider, configuring <see cref="ResendEmailOptions"/> through
        /// a delegate that also receives the <see cref="IServiceProvider"/>.
        /// </summary>
        /// <param name="configure">A delegate that populates the options using DI-resolved services.</param>
        /// <param name="configureClient">Optional delegate to configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The builder instance.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessEmailsSetupBuilder UseResend(
            Action<ResendEmailOptions, IServiceProvider> configure,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(configure);

            setup.RegisterDefaultProvider(services =>
                AddResendCore(
                    services,
                    name: null,
                    (s, n) => s.Configure<ResendEmailOptions, ResendEmailOptionsValidator>(configure, n),
                    configureClient,
                    configureResilience
                )
            );

            return setup;
        }
    }

    internal static string GetHttpClientName(string? name)
    {
        return name is null ? HttpClientName : $"{HttpClientName}:{name}";
    }

    internal static void AddResendCore(
        IServiceCollection services,
        string? name,
        Action<IServiceCollection, string?> configureOptions,
        Action<HttpClient>? configureClient,
        Action<HttpStandardResilienceOptions>? configureResilience
    )
    {
        configureOptions(services, name);

        var instanceClientName = GetHttpClientName(name);

        var httpClientBuilder = configureClient is null
            ? services.AddHttpClient(instanceClientName)
            : services.AddHttpClient(instanceClientName, configureClient);

        // Never follow redirects on non-idempotent email sends; adjust the effective primary handler so any
        // host-configured proxy, certificate, or timeout survives.
        services.PostConfigure<HttpClientFactoryOptions>(instanceClientName, static options =>
            options.HttpMessageHandlerBuilderActions.Add(static builder =>
                _ConfigurePrimaryHandler(builder.PrimaryHandler)
            )
        );

        // Email sends without an IdempotencyKey are not idempotent: disable automatic HTTP retry by default.
        httpClientBuilder.AddEffectResilienceHandler(OutboundEffect.Unsafe, configureResilience: configureResilience);

        if (name is null)
        {
            services.AddSingleton<IEmailSender>(sp => new ResendEmailSender(
                sp.GetRequiredService<IHttpClientFactory>(),
                instanceClientName,
                sp.GetRequiredService<IOptionsMonitor<ResendEmailOptions>>(),
                optionsName: null,
                sp.GetRequiredService<ILogger<ResendEmailSender>>(),
                sp.GetService<TimeProvider>()
            ));

            services.AddSingleton<IBatchEmailSender>(static sp =>
                (IBatchEmailSender)sp.GetRequiredService<IEmailSender>()
            );

            return;
        }

        services.AddKeyedSingleton<IEmailSender>(name, (sp, _) =>
            new ResendEmailSender(
                sp.GetRequiredService<IHttpClientFactory>(),
                instanceClientName,
                sp.GetRequiredService<IOptionsMonitor<ResendEmailOptions>>(),
                name,
                sp.GetRequiredService<ILogger<ResendEmailSender>>(),
                sp.GetService<TimeProvider>()
            )
        );

        services.AddKeyedSingleton<IBatchEmailSender>(name, (sp, _) =>
            (IBatchEmailSender)sp.GetRequiredKeyedService<IEmailSender>(name)
        );
    }

    private static void _ConfigurePrimaryHandler(HttpMessageHandler? handler)
    {
        switch (handler)
        {
            case SocketsHttpHandler sockets:
                sockets.AllowAutoRedirect = false;
                break;
            case HttpClientHandler clientHandler:
                clientHandler.AllowAutoRedirect = false;
                break;
        }
    }
}

/// <summary>
/// Registers Resend as a named email sender on <see cref="HeadlessEmailInstanceBuilder"/>.
/// </summary>
public static class SetupResendNamed
{
    extension(HeadlessEmailInstanceBuilder instance)
    {
        /// <summary>
        /// Registers Resend for this named instance, binding and validating <see cref="ResendEmailOptions"/> from
        /// the <c>Headless:Emails:Resend:{name}</c> configuration section. Named instances read only their own
        /// sub-section and never inherit values from the default section.
        /// </summary>
        /// <returns>The instance builder.</returns>
        public HeadlessEmailInstanceBuilder UseResend()
        {
            var name = instance.Name;
            var sectionPath = ConfigurationPath.Combine(ResendEmailOptions.SectionPath, name);

            instance.RegisterProvider(services =>
                SetupResend.AddResendCore(
                    services,
                    name,
                    (s, n) => s.Configure<ResendEmailOptions, ResendEmailOptionsValidator>(sectionPath, n),
                    configureClient: null,
                    configureResilience: null
                )
            );

            return instance;
        }

        /// <summary>
        /// Registers Resend for this named instance, binding and validating <see cref="ResendEmailOptions"/> from
        /// the supplied configuration section.
        /// </summary>
        /// <param name="config">The configuration section that maps to <see cref="ResendEmailOptions"/>.</param>
        /// <param name="configureClient">Optional delegate to configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The instance builder.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="config"/> is <see langword="null"/>.</exception>
        public HeadlessEmailInstanceBuilder UseResend(
            IConfiguration config,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(config);

            var name = instance.Name;

            instance.RegisterProvider(services =>
                SetupResend.AddResendCore(
                    services,
                    name,
                    (s, n) => s.Configure<ResendEmailOptions, ResendEmailOptionsValidator>(config, n),
                    configureClient,
                    configureResilience
                )
            );

            return instance;
        }

        /// <summary>
        /// Registers Resend for this named instance, configuring <see cref="ResendEmailOptions"/> through a
        /// delegate.
        /// </summary>
        /// <param name="configure">A delegate that populates the options.</param>
        /// <param name="configureClient">Optional delegate to configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The instance builder.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessEmailInstanceBuilder UseResend(
            Action<ResendEmailOptions> configure,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(configure);

            var name = instance.Name;

            instance.RegisterProvider(services =>
                SetupResend.AddResendCore(
                    services,
                    name,
                    (s, n) => s.Configure<ResendEmailOptions, ResendEmailOptionsValidator>(configure, n),
                    configureClient,
                    configureResilience
                )
            );

            return instance;
        }

        /// <summary>
        /// Registers Resend for this named instance, configuring <see cref="ResendEmailOptions"/> through a
        /// delegate that also receives the <see cref="IServiceProvider"/>.
        /// </summary>
        /// <param name="configure">A delegate that populates the options using DI-resolved services.</param>
        /// <param name="configureClient">Optional delegate to configure the underlying <see cref="HttpClient"/>.</param>
        /// <param name="configureResilience">Optional delegate to override the default resilience pipeline.</param>
        /// <returns>The instance builder.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessEmailInstanceBuilder UseResend(
            Action<ResendEmailOptions, IServiceProvider> configure,
            Action<HttpClient>? configureClient = null,
            Action<HttpStandardResilienceOptions>? configureResilience = null
        )
        {
            Argument.IsNotNull(configure);

            var name = instance.Name;

            instance.RegisterProvider(services =>
                SetupResend.AddResendCore(
                    services,
                    name,
                    (s, n) => s.Configure<ResendEmailOptions, ResendEmailOptionsValidator>(configure, n),
                    configureClient,
                    configureResilience
                )
            );

            return instance;
        }
    }
}
