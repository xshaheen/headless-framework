// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Context;
using Headless.Emails.Dev;
using Headless.Emails.Dev.Internal;
using Headless.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Headless.Emails;

/// <summary>
/// Registers the development (capturing) or no-op email providers as the default (unkeyed) email sender on
/// <see cref="HeadlessEmailsSetupBuilder"/>.
/// </summary>
public static class SetupDevEmail
{
    extension(HeadlessEmailsSetupBuilder setup)
    {
        /// <summary>
        /// Registers the development sender as the default provider, binding <see cref="DevEmailOptions"/> from
        /// the <see cref="DevEmailOptions.SectionPath"/> (<c>Headless:Emails:Dev</c>) configuration section when
        /// <see cref="IConfiguration"/> is registered in DI, or using default options otherwise. It captures each
        /// email in <see cref="IEmailCaptureStore"/> and writes no file unless configured.
        /// </summary>
        /// <returns>The builder instance.</returns>
        public HeadlessEmailsSetupBuilder UseDevelopment()
        {
            setup.RegisterDefaultProvider(services =>
                DevEmailRegistration.AddCore(services, name: null, static (s, n) =>
                    DevEmailRegistration.ConfigureFromSectionIfPresent(s, DevEmailOptions.SectionPath, n)
                )
            );

            return setup;
        }

        /// <summary>
        /// Registers the development sender as the default email provider. It captures each email in
        /// <see cref="IEmailCaptureStore"/> and appends a plain-text copy to <paramref name="filePath"/>, instead of
        /// sending to real recipients.
        /// </summary>
        /// <param name="filePath">
        /// The absolute or relative path to the file where outgoing emails are recorded. The first send creates
        /// the file and its parent folders when they do not exist; existing content is preserved and new entries
        /// are appended.
        /// </param>
        /// <returns>The builder instance.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="filePath"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="filePath"/> is empty.</exception>
        public HeadlessEmailsSetupBuilder UseDevelopment(string filePath)
        {
            Argument.IsNotNullOrEmpty(filePath);

            return setup.UseDevelopment(options => options.FilePath = filePath);
        }

        /// <summary>
        /// Registers the development sender as the default email provider, binding <see cref="DevEmailOptions"/>
        /// from the supplied configuration section.
        /// </summary>
        /// <param name="config">The configuration section that maps to <see cref="DevEmailOptions"/> properties.</param>
        /// <returns>The builder instance.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="config"/> is <see langword="null"/>.</exception>
        public HeadlessEmailsSetupBuilder UseDevelopment(IConfiguration config)
        {
            Argument.IsNotNull(config);

            setup.RegisterDefaultProvider(services =>
                DevEmailRegistration.AddCore(services, name: null, (s, n) =>
                    s.Configure<DevEmailOptions, DevEmailOptionsValidator>(config, n)
                )
            );

            return setup;
        }

        /// <summary>
        /// Registers the development sender as the default email provider, configuring
        /// <see cref="DevEmailOptions"/> through a delegate.
        /// </summary>
        /// <param name="configure">A delegate that populates the options.</param>
        /// <returns>The builder instance.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessEmailsSetupBuilder UseDevelopment(Action<DevEmailOptions> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterDefaultProvider(services =>
                DevEmailRegistration.AddCore(services, name: null, (s, n) =>
                    s.Configure<DevEmailOptions, DevEmailOptionsValidator>(configure, n)
                )
            );

            return setup;
        }

        /// <summary>
        /// Registers the development sender as the default email provider, configuring
        /// <see cref="DevEmailOptions"/> through a delegate that also receives the <see cref="IServiceProvider"/>.
        /// </summary>
        /// <param name="configure">A delegate that populates the options using dependency-injection-resolved services.</param>
        /// <returns>The builder instance.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessEmailsSetupBuilder UseDevelopment(Action<DevEmailOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterDefaultProvider(services =>
                DevEmailRegistration.AddCore(services, name: null, (s, n) =>
                    s.Configure<DevEmailOptions, DevEmailOptionsValidator>(configure, n)
                )
            );

            return setup;
        }

        /// <summary>
        /// Registers <see cref="NoopEmailSender"/> as the default email provider, which silently discards every
        /// email without sending, capturing, or logging it.
        /// </summary>
        /// <returns>The builder instance.</returns>
        public HeadlessEmailsSetupBuilder UseNoop()
        {
            setup.RegisterDefaultProvider(static services =>
            {
                services.AddSingleton<IEmailSender, NoopEmailSender>();
                services.AddSingleton<IBatchEmailSender>(static sp =>
                    (IBatchEmailSender)sp.GetRequiredService<IEmailSender>()
                );
            });

            return setup;
        }
    }
}

/// <summary>
/// Registers the development (capturing) or no-op email providers as a named email sender on
/// <see cref="HeadlessEmailInstanceBuilder"/>. The instance resolves as a keyed <see cref="IEmailSender"/>.
/// </summary>
public static class SetupDevEmailNamed
{
    extension(HeadlessEmailInstanceBuilder instance)
    {
        /// <summary>
        /// Registers the development sender for this named instance, binding <see cref="DevEmailOptions"/> from
        /// the <c>Headless:Emails:Dev:{name}</c> configuration section when <see cref="IConfiguration"/> is
        /// registered in DI, or using default options otherwise. Named instances read only their own sub-section
        /// and never inherit values from the default section.
        /// </summary>
        /// <returns>The instance builder instance.</returns>
        public HeadlessEmailInstanceBuilder UseDevelopment()
        {
            var name = instance.Name;
            var sectionPath = ConfigurationPath.Combine(DevEmailOptions.SectionPath, name);

            instance.RegisterProvider(services =>
                DevEmailRegistration.AddCore(services, name, (s, n) =>
                    DevEmailRegistration.ConfigureFromSectionIfPresent(s, sectionPath, n)
                )
            );

            return instance;
        }

        /// <summary>
        /// Registers the development sender for this named instance. It captures each email in
        /// <see cref="IEmailCaptureStore"/> under the instance name and appends a plain-text copy to
        /// <paramref name="filePath"/>, instead of sending to real recipients.
        /// </summary>
        /// <param name="filePath">
        /// The absolute or relative path to the file where outgoing emails are recorded. The first send creates
        /// the file and its parent folders when they do not exist; existing content is preserved and new entries
        /// are appended.
        /// </param>
        /// <returns>The instance builder instance.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="filePath"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="filePath"/> is empty.</exception>
        public HeadlessEmailInstanceBuilder UseDevelopment(string filePath)
        {
            Argument.IsNotNullOrEmpty(filePath);

            return instance.UseDevelopment(options => options.FilePath = filePath);
        }

        /// <summary>
        /// Registers the development sender for this named instance, binding <see cref="DevEmailOptions"/> from the
        /// supplied configuration section.
        /// </summary>
        /// <param name="config">The configuration section that maps to <see cref="DevEmailOptions"/> properties.</param>
        /// <returns>The instance builder instance.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="config"/> is <see langword="null"/>.</exception>
        public HeadlessEmailInstanceBuilder UseDevelopment(IConfiguration config)
        {
            Argument.IsNotNull(config);

            var name = instance.Name;

            instance.RegisterProvider(services =>
                DevEmailRegistration.AddCore(services, name, (s, n) =>
                    s.Configure<DevEmailOptions, DevEmailOptionsValidator>(config, n)
                )
            );

            return instance;
        }

        /// <summary>
        /// Registers the development sender for this named instance, configuring <see cref="DevEmailOptions"/>
        /// through a delegate.
        /// </summary>
        /// <param name="configure">A delegate that populates the options.</param>
        /// <returns>The instance builder instance.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessEmailInstanceBuilder UseDevelopment(Action<DevEmailOptions> configure)
        {
            Argument.IsNotNull(configure);

            var name = instance.Name;

            instance.RegisterProvider(services =>
                DevEmailRegistration.AddCore(services, name, (s, n) =>
                    s.Configure<DevEmailOptions, DevEmailOptionsValidator>(configure, n)
                )
            );

            return instance;
        }

        /// <summary>
        /// Registers the development sender for this named instance, configuring <see cref="DevEmailOptions"/>
        /// through a delegate that also receives the <see cref="IServiceProvider"/>.
        /// </summary>
        /// <param name="configure">A delegate that populates the options using dependency-injection-resolved services.</param>
        /// <returns>The instance builder instance.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessEmailInstanceBuilder UseDevelopment(Action<DevEmailOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);

            var name = instance.Name;

            instance.RegisterProvider(services =>
                DevEmailRegistration.AddCore(services, name, (s, n) =>
                    s.Configure<DevEmailOptions, DevEmailOptionsValidator>(configure, n)
                )
            );

            return instance;
        }

        /// <summary>
        /// Registers <see cref="NoopEmailSender"/> as the provider for this named instance, silently discarding
        /// every email.
        /// </summary>
        /// <returns>The instance builder instance.</returns>
        public HeadlessEmailInstanceBuilder UseNoop()
        {
            var name = instance.Name;

            instance.RegisterProvider(services =>
            {
                services.AddKeyedSingleton<IEmailSender, NoopEmailSender>(name);
                services.AddKeyedSingleton<IBatchEmailSender>(name, (sp, _) =>
                    (IBatchEmailSender)sp.GetRequiredKeyedService<IEmailSender>(name)
                );
            });

            return instance;
        }
    }
}

/// <summary>
/// Marks one development sender registration, so the shared capture store can size itself from every sender's
/// options. A <see langword="null"/> <see cref="Name"/> is the default (unkeyed) sender.
/// </summary>
internal sealed record DevEmailRegistration(string? Name)
{
    public static void AddCore(
        IServiceCollection services,
        string? name,
        Action<IServiceCollection, string?> configureOptions
    )
    {
        services.AddDevelopmentOnlyRule(
            DevelopmentOnlyRules.EmailsDev,
            "UseDevelopment() keeps emails in a local capture store and never delivers them. Register a real email provider instead."
        );
        configureOptions(services, name);
        services.AddSingleton(new DevEmailRegistration(name));

        services.TryAddSingleton(static sp =>
        {
            var monitor = sp.GetRequiredService<IOptionsMonitor<DevEmailOptions>>();
            var capacity = sp.GetServices<DevEmailRegistration>().Max(r => monitor.Get(r.Name).CaptureCapacity);

            return new EmailCaptureStore(capacity, sp.GetService<TimeProvider>() ?? TimeProvider.System);
        });

        services.TryAddSingleton<IEmailCaptureStore>(static sp => sp.GetRequiredService<EmailCaptureStore>());
        services.TryAddSingleton<DevEmailFileWriteLocks>();

        if (name is null)
        {
            services.AddSingleton<IEmailSender>(static sp => _CreateSender(sp, name: null));
            services.AddSingleton<IBatchEmailSender>(static sp =>
                (IBatchEmailSender)sp.GetRequiredService<IEmailSender>()
            );

            return;
        }

        services.AddKeyedSingleton<IEmailSender>(name, (sp, _) => _CreateSender(sp, name));
        services.AddKeyedSingleton<IBatchEmailSender>(name, (sp, _) =>
            (IBatchEmailSender)sp.GetRequiredKeyedService<IEmailSender>(name)
        );
    }

    public static void ConfigureFromSectionIfPresent(IServiceCollection services, string sectionPath, string? name)
    {
        services.Configure<DevEmailOptions, DevEmailOptionsValidator>(
            (options, sp) => sp.GetService<IConfiguration>()?.GetSection(sectionPath).Bind(options),
            name
        );
        services.TrackOptionsConfigurationSection<DevEmailOptions>(sectionPath, name);
        services.AddSingleton<IOptionsChangeTokenSource<DevEmailOptions>>(sp =>
            sp.GetService<IConfiguration>() is { } configuration
                ? new ConfigurationChangeTokenSource<DevEmailOptions>(name, configuration.GetSection(sectionPath))
                : new NullChangeTokenSource(name)
        );
    }

    private static DevEmailSender _CreateSender(IServiceProvider sp, string? name)
    {
        return new DevEmailSender(
            sp.GetRequiredService<IOptionsMonitor<DevEmailOptions>>().Get(name),
            sp.GetRequiredService<EmailCaptureStore>(),
            name ?? string.Empty,
            sp.GetService<ICorrelationIdProvider>(),
            sp.GetRequiredService<DevEmailFileWriteLocks>()
        );
    }

    private sealed class NullChangeTokenSource(string? name) : IOptionsChangeTokenSource<DevEmailOptions>
    {
        private static readonly CancellationChangeToken _NeverChanging = new(CancellationToken.None);

        public string? Name { get; } = name ?? Options.DefaultName;

        public IChangeToken GetChangeToken() => _NeverChanging;
    }
}
