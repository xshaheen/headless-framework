// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using Azure;
using Azure.Communication.Email;
using Headless.Checks;
using Headless.Emails.Azure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Emails;

/// <summary>
/// Extension members for selecting Azure Communication Services (ACS) Email as the default (unkeyed) Headless
/// email sender on <see cref="HeadlessEmailsSetupBuilder"/>.
/// </summary>
[PublicAPI]
public static class SetupAzureEmail
{
    extension(HeadlessEmailsSetupBuilder setup)
    {
        /// <summary>
        /// Selects Azure Communication Services Email as the default email provider, binding
        /// <see cref="AzureCommunicationEmailOptions"/> from the
        /// <see cref="AzureCommunicationEmailOptions.SectionPath"/> (<c>Headless:Emails:Azure</c>) configuration
        /// section.
        /// </summary>
        /// <returns>The same builder for chaining.</returns>
        /// <remarks>
        /// Configuration binding supports only the connection-string and endpoint + access-key auth modes.
        /// Managed-identity (<see cref="AzureCommunicationEmailOptions.TokenCredential"/>) auth requires a
        /// delegate overload, since a credential cannot be bound from configuration.
        /// </remarks>
        public HeadlessEmailsSetupBuilder UseAzure()
        {
            setup.RegisterDefaultProvider(services =>
                AddEmailsCore(services, name: null, static (s, n) =>
                    s.Configure<AzureCommunicationEmailOptions, AzureCommunicationEmailOptionsValidator>(
                        AzureCommunicationEmailOptions.SectionPath,
                        n
                    )
                )
            );

            return setup;
        }

        /// <summary>
        /// Selects Azure Communication Services Email as the default email provider, binding
        /// <see cref="AzureCommunicationEmailOptions"/> from the supplied configuration section.
        /// </summary>
        /// <param name="configuration">The configuration section to bind provider options from.</param>
        /// <returns>The same builder for chaining.</returns>
        /// <remarks>
        /// Configuration binding supports only the connection-string and endpoint + access-key auth modes.
        /// Managed-identity (<see cref="AzureCommunicationEmailOptions.TokenCredential"/>) auth requires a
        /// delegate overload, since a credential cannot be bound from configuration.
        /// </remarks>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="configuration"/> is <see langword="null"/>.</exception>
        public HeadlessEmailsSetupBuilder UseAzure(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterDefaultProvider(services =>
                AddEmailsCore(services, name: null, (s, n) =>
                    s.Configure<AzureCommunicationEmailOptions, AzureCommunicationEmailOptionsValidator>(
                        configuration,
                        n
                    )
                )
            );

            return setup;
        }

        /// <summary>
        /// Selects Azure Communication Services Email as the default email provider, configuring
        /// <see cref="AzureCommunicationEmailOptions"/> via a setup delegate.
        /// </summary>
        /// <param name="configure">Delegate that populates the options.</param>
        /// <returns>The same builder for chaining.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessEmailsSetupBuilder UseAzure(Action<AzureCommunicationEmailOptions> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterDefaultProvider(services =>
                AddEmailsCore(services, name: null, (s, n) =>
                    s.Configure<AzureCommunicationEmailOptions, AzureCommunicationEmailOptionsValidator>(configure, n)
                )
            );

            return setup;
        }

        /// <summary>
        /// Selects Azure Communication Services Email as the default email provider, configuring
        /// <see cref="AzureCommunicationEmailOptions"/> via a setup delegate that also receives the
        /// <see cref="IServiceProvider"/>.
        /// </summary>
        /// <param name="configure">Delegate that populates the options using DI-resolved services.</param>
        /// <returns>The same builder for chaining.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessEmailsSetupBuilder UseAzure(Action<AzureCommunicationEmailOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterDefaultProvider(services =>
                AddEmailsCore(services, name: null, (s, n) =>
                    s.Configure<AzureCommunicationEmailOptions, AzureCommunicationEmailOptionsValidator>(configure, n)
                )
            );

            return setup;
        }
    }

    /// <summary>
    /// Registers the Azure email sender. <paramref name="name"/> <see langword="null"/> registers the default
    /// (unkeyed) sender and options; a non-null name registers a keyed sender, keyed <see cref="EmailClient"/>,
    /// and named options. The keyed path uses explicit factories that resolve the keyed client and read the
    /// named options snapshot (<c>IOptionsMonitor.Get(name)</c>), because .NET keyed registrations do not
    /// cascade the key to constructor dependencies.
    /// </summary>
    internal static void AddEmailsCore(
        IServiceCollection services,
        string? name,
        Action<IServiceCollection, string?> configureOptions
    )
    {
        configureOptions(services, name);

        if (name is null)
        {
            services.AddSingleton(static sp =>
                _CreateClient(sp.GetRequiredService<IOptionsMonitor<AzureCommunicationEmailOptions>>().Get(name: null))
            );

            services.AddSingleton<IEmailSender, AzureCommunicationEmailSender>();

            return;
        }

        // Capture `name` rather than casting the resolution key: the keyed dependencies and named options
        // snapshot must be resolved under this instance's name (keyed DI does not cascade the key).
        services.AddKeyedSingleton<EmailClient>(name, (sp, _) =>
            _CreateClient(sp.GetRequiredService<IOptionsMonitor<AzureCommunicationEmailOptions>>().Get(name))
        );

        services.AddKeyedSingleton<IEmailSender>(name, (sp, _) =>
            new AzureCommunicationEmailSender(
                sp.GetRequiredKeyedService<EmailClient>(name),
                sp.GetRequiredService<ILogger<AzureCommunicationEmailSender>>()
            )
        );
    }

    private static EmailClient _CreateClient(AzureCommunicationEmailOptions options)
    {
        // The options validator (wired with ValidateOnStart via Configure<TOptions, TValidator>) guarantees
        // exactly one mode before this factory runs, so the resolved mode is never Unconfigured/Ambiguous on
        // the validated path. Note: in a non-hosted container (bare BuildServiceProvider without IHost),
        // ValidateOnStart never fires, so a misconfiguration instead surfaces here on first resolve.
        return options.ResolveAuthMode() switch
        {
            AzureCommunicationEmailAuthMode.ConnectionString => new EmailClient(options.ConnectionString!),
            AzureCommunicationEmailAuthMode.TokenCredential => new EmailClient(
                options.Endpoint!,
                options.TokenCredential!
            ),
            AzureCommunicationEmailAuthMode.AccessKey => new EmailClient(
                options.Endpoint!,
                new AzureKeyCredential(options.AccessKey!)
            ),
            var mode => throw new UnreachableException(
                $"AzureCommunicationEmailOptions resolved to {mode}; the options validator should have rejected this before the EmailClient factory ran."
            ),
        };
    }
}

/// <summary>
/// Extension members for selecting Azure Communication Services (ACS) Email as a named Headless email sender
/// on <see cref="HeadlessEmailInstanceBuilder"/>.
/// </summary>
[PublicAPI]
public static class SetupAzureEmailNamed
{
    extension(HeadlessEmailInstanceBuilder instance)
    {
        /// <summary>
        /// Uses Azure Communication Services Email for this named instance, binding
        /// <see cref="AzureCommunicationEmailOptions"/> from the <c>Headless:Emails:Azure:{name}</c> configuration
        /// section. Named instances read only their own sub-section and never inherit values from the default
        /// section.
        /// </summary>
        /// <returns>The instance builder for chaining.</returns>
        public HeadlessEmailInstanceBuilder UseAzure()
        {
            var name = instance.Name;
            var sectionPath = ConfigurationPath.Combine(AzureCommunicationEmailOptions.SectionPath, name);

            instance.RegisterProvider(services =>
                SetupAzureEmail.AddEmailsCore(services, name, (s, n) =>
                    s.Configure<AzureCommunicationEmailOptions, AzureCommunicationEmailOptionsValidator>(sectionPath, n)
                )
            );

            return instance;
        }

        /// <summary>
        /// Uses Azure Communication Services Email for this named instance, binding
        /// <see cref="AzureCommunicationEmailOptions"/> from the supplied configuration section. The instance
        /// owns its own keyed <see cref="EmailClient"/> and named options; it never touches the default sender.
        /// </summary>
        /// <param name="configuration">The configuration section to bind provider options from.</param>
        /// <returns>The instance builder for chaining.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="configuration"/> is <see langword="null"/>.</exception>
        public HeadlessEmailInstanceBuilder UseAzure(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            var name = instance.Name;

            instance.RegisterProvider(services =>
                SetupAzureEmail.AddEmailsCore(services, name, (s, n) =>
                    s.Configure<AzureCommunicationEmailOptions, AzureCommunicationEmailOptionsValidator>(
                        configuration,
                        n
                    )
                )
            );

            return instance;
        }

        /// <summary>
        /// Uses Azure Communication Services Email for this named instance, configuring
        /// <see cref="AzureCommunicationEmailOptions"/> via a setup delegate.
        /// </summary>
        /// <param name="configure">Delegate that populates the options.</param>
        /// <returns>The instance builder for chaining.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessEmailInstanceBuilder UseAzure(Action<AzureCommunicationEmailOptions> configure)
        {
            Argument.IsNotNull(configure);

            var name = instance.Name;

            instance.RegisterProvider(services =>
                SetupAzureEmail.AddEmailsCore(services, name, (s, n) =>
                    s.Configure<AzureCommunicationEmailOptions, AzureCommunicationEmailOptionsValidator>(configure, n)
                )
            );

            return instance;
        }

        /// <summary>
        /// Uses Azure Communication Services Email for this named instance, configuring
        /// <see cref="AzureCommunicationEmailOptions"/> via a setup delegate that also receives the
        /// <see cref="IServiceProvider"/>.
        /// </summary>
        /// <param name="configure">Delegate that populates the options using DI-resolved services.</param>
        /// <returns>The instance builder for chaining.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessEmailInstanceBuilder UseAzure(Action<AzureCommunicationEmailOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);

            var name = instance.Name;

            instance.RegisterProvider(services =>
                SetupAzureEmail.AddEmailsCore(services, name, (s, n) =>
                    s.Configure<AzureCommunicationEmailOptions, AzureCommunicationEmailOptionsValidator>(configure, n)
                )
            );

            return instance;
        }
    }
}
