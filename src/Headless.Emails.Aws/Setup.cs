// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon.Extensions.NETCore.Setup;
using Amazon.SimpleEmailV2;
using Headless.Checks;
using Headless.Emails.Aws;
using Headless.Emails.Aws.Tracking;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Headless.Emails;

/// <summary>
/// Extension members for selecting Amazon SES v2 as the default (unkeyed) Headless email sender on
/// <see cref="HeadlessEmailsSetupBuilder"/>.
/// </summary>
[PublicAPI]
public static class SetupAwsSes
{
    extension(HeadlessEmailsSetupBuilder setup)
    {
        /// <summary>
        /// Selects Amazon Simple Email Service v2 as the default email provider.
        /// </summary>
        /// <param name="options">
        /// AWS configuration (region, credentials). Pass <see langword="null"/> to use the
        /// default <see cref="AWSOptions"/> already registered in the DI container (for example
        /// from <c>builder.Configuration.GetAWSOptions()</c>).
        /// </param>
        /// <param name="configurationSetName">
        /// The SES configuration set every message is sent with. SES publishes bounce, complaint, and other sending
        /// events only through a configuration set's event destinations. <see langword="null"/> names none, so SES
        /// uses the sending identity's default configuration set, if it has one.
        /// </param>
        /// <returns>The same builder for chaining.</returns>
        /// <exception cref="ArgumentException"><paramref name="configurationSetName"/> is empty or white space.</exception>
        /// <remarks>
        /// <code>
        /// // From configuration:
        /// var awsOptions = builder.Configuration.GetAWSOptions();
        ///
        /// // Explicit credentials:
        /// var awsOptions = new AWSOptions
        /// {
        ///     Region = RegionEndpoint.GetBySystemName(builder.Configuration["AWS:Region"]),
        ///     Credentials = new BasicAWSCredentials(
        ///         builder.Configuration["AWS:AccessKey"],
        ///         builder.Configuration["AWS:SecretKey"]),
        /// };
        ///
        /// services.AddHeadlessEmails(setup => setup.UseAwsSes(awsOptions));
        ///
        /// // Or pass null to rely on the AWSOptions already in DI:
        /// services.AddHeadlessEmails(setup => setup.UseAwsSes(null));
        ///
        /// // Publish sending events through a configuration set:
        /// services.AddHeadlessEmails(setup => setup.UseAwsSes(awsOptions, "transactional"));
        /// </code>
        /// </remarks>
        public HeadlessEmailsSetupBuilder UseAwsSes(AWSOptions? options, string? configurationSetName = null)
        {
            EnsureConfigurationSetName(configurationSetName);

            setup.RegisterDefaultProvider(services =>
                AddEmailsCore(services, name: null, options, configurationSetName)
            );

            return setup;
        }
    }

    /// <summary>
    /// Registers the AWS SES email sender. <paramref name="name"/> <see langword="null"/> registers the default
    /// (unkeyed) sender via <c>TryAddAWSService</c>; a non-null name registers a keyed sender and a keyed
    /// <see cref="IAmazonSimpleEmailServiceV2"/> client built from the supplied (or ambient)
    /// <see cref="AWSOptions"/>. <c>TryAddAWSService</c> has no keyed overload, so the named client is
    /// constructed explicitly via <see cref="AWSOptions.CreateServiceClient{T}"/>.
    /// </summary>
    internal static void AddEmailsCore(
        IServiceCollection services,
        string? name,
        AWSOptions? options,
        string? configurationSetName
    )
    {
        if (name is null)
        {
            services.TryAddAWSService<IAmazonSimpleEmailServiceV2>(options);
            services.AddSingleton<IEmailSender>(sp => new AwsSesEmailSender(
                sp.GetRequiredService<IAmazonSimpleEmailServiceV2>(),
                sp.GetRequiredService<ILogger<AwsSesEmailSender>>(),
                configurationSetName
            ));

            return;
        }

        // Capture `name` (keyed DI does not cascade the key) and resolve the client through the same lookup
        // order TryAddAWSService(null) uses: supplied options, then the ambient AWSOptions in DI, then
        // IConfiguration (AWS:* via GetAWSOptions), then defaults. Skipping the IConfiguration step would make
        // a null-options named sender diverge from the null-options default sender.
        services.AddKeyedSingleton<IAmazonSimpleEmailServiceV2>(name, (sp, _) =>
        {
            var resolved = options
                ?? sp.GetService<AWSOptions>()
                ?? sp.GetService<IConfiguration>()?.GetAWSOptions()
                ?? new AWSOptions();

            return resolved.CreateServiceClient<IAmazonSimpleEmailServiceV2>();
        });

        services.AddKeyedSingleton<IEmailSender>(name, (sp, _) =>
            new AwsSesEmailSender(
                sp.GetRequiredKeyedService<IAmazonSimpleEmailServiceV2>(name),
                sp.GetRequiredService<ILogger<AwsSesEmailSender>>(),
                configurationSetName
            )
        );
    }

    // A blank name usually comes from an unset configuration value. Sending without the configuration set would
    // silently publish no events, so it fails at registration instead.
    internal static void EnsureConfigurationSetName(string? configurationSetName)
    {
        if (configurationSetName is not null)
        {
            Argument.IsNotNullOrWhiteSpace(configurationSetName);
        }
    }
}

/// <summary>
/// Extension members for selecting Amazon SES v2 as a named Headless email sender on
/// <see cref="HeadlessEmailInstanceBuilder"/>.
/// </summary>
[PublicAPI]
public static class SetupAwsSesNamed
{
    extension(HeadlessEmailInstanceBuilder instance)
    {
        /// <summary>
        /// Uses Amazon Simple Email Service v2 for this named instance. The instance owns its own keyed
        /// <see cref="IAmazonSimpleEmailServiceV2"/> client built from <paramref name="options"/>; it never
        /// touches the default sender.
        /// </summary>
        /// <param name="options">
        /// AWS configuration (region, credentials). Pass <see langword="null"/> to use the default
        /// <see cref="AWSOptions"/> already registered in the DI container.
        /// </param>
        /// <param name="configurationSetName">
        /// The SES configuration set every message of this instance is sent with. SES publishes bounce, complaint, and other sending
        /// events only through a configuration set's event destinations. <see langword="null"/> names none, so SES
        /// uses the sending identity's default configuration set, if it has one.
        /// </param>
        /// <returns>The instance builder for chaining.</returns>
        /// <exception cref="ArgumentException"><paramref name="configurationSetName"/> is empty or white space.</exception>
        public HeadlessEmailInstanceBuilder UseAwsSes(AWSOptions? options, string? configurationSetName = null)
        {
            SetupAwsSes.EnsureConfigurationSetName(configurationSetName);

            var name = instance.Name;

            instance.RegisterProvider(services =>
                SetupAwsSes.AddEmailsCore(services, name, options, configurationSetName)
            );

            return instance;
        }
    }
}

/// <summary>
/// Registers the <see cref="SesWebhookVerifier"/>, which decides whether a body posted to a public endpoint is a
/// genuine Amazon SES event delivered by one of your Amazon SNS topics.
/// </summary>
[PublicAPI]
public static class SetupSesWebhooks
{
    // SNS gives an HTTPS endpoint 15 seconds to answer, so a slow certificate read must fail before that.
    private static readonly TimeSpan _Timeout = TimeSpan.FromSeconds(10);

    // An SNS signing certificate is about 2 KB; the cap stops a wrong response from being buffered whole.
    private const int _MaxResponseBytes = 64 * 1024;

    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers the <see cref="SesWebhookVerifier"/>, binding and validating <see cref="SesWebhookOptions"/>
        /// from the <see cref="SesWebhookOptions.SectionPath"/> (<c>Headless:Emails:AwsSesWebhook</c>)
        /// configuration section.
        /// </summary>
        /// <returns>The service collection.</returns>
        /// <remarks>It does not need <c>UseAwsSes</c>: the host that receives events may not send email.</remarks>
        public IServiceCollection AddHeadlessSesWebhooks()
        {
            services.Configure<SesWebhookOptions, SesWebhookOptionsValidator>(SesWebhookOptions.SectionPath);

            return _AddCore(services);
        }

        /// <summary>
        /// Registers the <see cref="SesWebhookVerifier"/>, binding and validating <see cref="SesWebhookOptions"/>
        /// from the supplied configuration section.
        /// </summary>
        /// <param name="config">The configuration section that maps to <see cref="SesWebhookOptions"/>.</param>
        /// <returns>The service collection.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="config"/> is <see langword="null"/>.</exception>
        public IServiceCollection AddHeadlessSesWebhooks(IConfiguration config)
        {
            Argument.IsNotNull(config);
            services.Configure<SesWebhookOptions, SesWebhookOptionsValidator>(config);

            return _AddCore(services);
        }

        /// <summary>
        /// Registers the <see cref="SesWebhookVerifier"/>, configuring <see cref="SesWebhookOptions"/> through a
        /// delegate.
        /// </summary>
        /// <param name="configure">A delegate that populates the options.</param>
        /// <returns>The service collection.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public IServiceCollection AddHeadlessSesWebhooks(Action<SesWebhookOptions> configure)
        {
            Argument.IsNotNull(configure);
            services.Configure<SesWebhookOptions, SesWebhookOptionsValidator>(configure);

            return _AddCore(services);
        }

        /// <summary>
        /// Registers the <see cref="SesWebhookVerifier"/>, configuring <see cref="SesWebhookOptions"/> through a
        /// delegate that also receives the <see cref="IServiceProvider"/>.
        /// </summary>
        /// <param name="configure">A delegate that populates the options using DI-resolved services.</param>
        /// <returns>The service collection.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public IServiceCollection AddHeadlessSesWebhooks(Action<SesWebhookOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);
            services.Configure<SesWebhookOptions, SesWebhookOptionsValidator>(configure);

            return _AddCore(services);
        }
    }

    private static IServiceCollection _AddCore(IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<SesWebhookVerifier>();

        services
            .AddHttpClient(SesWebhookVerifier.HttpClientName, static client =>
            {
                client.Timeout = _Timeout;
                client.MaxResponseContentBufferSize = _MaxResponseBytes;
            })
            // The host is checked before the request, so following a redirect would leave the checked host.
            .ConfigurePrimaryHttpMessageHandler(static () =>
                new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }
            )
            // The factory's default loggers write the request URI, and a subscribe URL carries the token.
            .RemoveAllLoggers();

        return services;
    }
}
