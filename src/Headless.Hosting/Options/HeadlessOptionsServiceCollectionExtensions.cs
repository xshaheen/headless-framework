// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using FluentValidation;
using Headless.Checks;
using Headless.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Microsoft.Extensions.DependencyInjection;

public static class HeadlessOptionsServiceCollectionExtensions
{
    extension(IServiceCollection services)
    {
        #region Add Option Value & Validator

        /// <summary>Registers the resolved options value as a singleton service for direct <typeparamref name="TOption"/> injection.</summary>
        /// <typeparam name="TOption">The options type.</typeparam>
        /// <returns>The same service collection.</returns>
        public IServiceCollection AddSingletonOptionValue<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOption
        >()
            where TOption : class
        {
            services.TryAddSingleton(x => x.GetRequiredService<IOptions<TOption>>().Value);

            return services;
        }

        /// <summary>Registers a FluentValidation validator for an options type.</summary>
        /// <typeparam name="TOptions">The options type.</typeparam>
        /// <typeparam name="TValidator">The validator type.</typeparam>
        /// <param name="lifetime">The service lifetime for the validator registration.</param>
        /// <returns>The same service collection.</returns>
        public IServiceCollection AddOptionValidator<
            TOptions,
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TValidator
        >(ServiceLifetime lifetime = ServiceLifetime.Singleton)
            where TOptions : class
            where TValidator : class, IValidator<TOptions>
        {
            Argument.IsNotNull(services);

            var autoDescriptors = _FindDefaultValidatorDescriptors(services);

            var updatedIface = new ServiceDescriptor(typeof(IValidator<TOptions>), typeof(TValidator), lifetime);

            // Replace a default descriptor that AddOptions<TOptions, TValidator> added earlier so calling
            // AddOptionValidator(..., Scoped/Transient/Singleton) after AddOptions matches the reverse order.
            if (
                autoDescriptors is not null
                && autoDescriptors.Entries.Remove((typeof(IValidator<TOptions>), typeof(TValidator)), out var autoIface)
            )
            {
                var index = services.IndexOf(autoIface);

                if (index >= 0)
                {
                    services[index] = updatedIface;
                }
                else
                {
                    services.TryAddEnumerable(updatedIface);
                }
            }
            else
            {
                services.TryAddEnumerable(updatedIface);
            }

            if (
                autoDescriptors is not null
                && autoDescriptors.Entries.Remove((typeof(TValidator), typeof(TValidator)), out var autoConcrete)
            )
            {
                var updated = new ServiceDescriptor(typeof(TValidator), typeof(TValidator), lifetime);
                var index = services.IndexOf(autoConcrete);

                if (index >= 0)
                {
                    services[index] = updated;
                }
            }

            return services;
        }

        /// <summary>
        /// Binds <typeparamref name="TOptions"/> to <paramref name="config"/> and records the configuration section
        /// so FluentValidation errors report the exact configuration key and source.
        /// </summary>
        /// <typeparam name="TOptions">The options type being bound.</typeparam>
        /// <param name="config">The configuration section to bind.</param>
        /// <param name="name">The name of the options instance, or <see langword="null"/> for the default instance.</param>
        /// <param name="configureBinder">Used to configure the binder options.</param>
        /// <returns>The same service collection.</returns>
        /// <exception cref="ArgumentNullException">
        /// Thrown when <paramref name="services"/> or <paramref name="config"/> is <see langword="null"/>.
        /// </exception>
        [RequiresUnreferencedCode(HostingTrimmingMessages.ConfigurationBinding)]
        [RequiresDynamicCode(HostingTrimmingMessages.ConfigurationBindingDynamicCode)]
        public IServiceCollection BindOptions<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions
        >(IConfiguration config, string? name = null, Action<BinderOptions>? configureBinder = null)
            where TOptions : class
        {
            Argument.IsNotNull(services);
            Argument.IsNotNull(config);

            var effectiveName = name ?? Options.Options.DefaultName;

            services.Configure<TOptions>(effectiveName, config, configureBinder);
            services.TrackOptionsConfigurationSection<TOptions>(config, effectiveName);

            return services;
        }

        /// <summary>
        /// Eagerly binds <paramref name="config"/> onto <paramref name="instance"/> and records the configuration
        /// section so FluentValidation errors report the exact configuration key and source.
        /// </summary>
        /// <typeparam name="TOptions">The options type being bound.</typeparam>
        /// <param name="instance">The options instance to bind into.</param>
        /// <param name="config">The configuration section to bind.</param>
        /// <param name="name">The name of the options instance, or <see langword="null"/> for the default instance.</param>
        /// <param name="configureBinder">Used to configure the binder options.</param>
        /// <returns>The same service collection.</returns>
        /// <exception cref="ArgumentNullException">
        /// Thrown when <paramref name="services"/>, <paramref name="instance"/>, or <paramref name="config"/> is <see langword="null"/>.
        /// </exception>
        [RequiresUnreferencedCode(HostingTrimmingMessages.ConfigurationBinding)]
        [RequiresDynamicCode(HostingTrimmingMessages.ConfigurationBindingDynamicCode)]
        public IServiceCollection BindOptions<TOptions>(
            TOptions instance,
            IConfiguration config,
            string? name = null,
            Action<BinderOptions>? configureBinder = null
        )
            where TOptions : class
        {
            Argument.IsNotNull(services);
            Argument.IsNotNull(instance);
            Argument.IsNotNull(config);

            config.Bind(instance, configureBinder);
            services.TrackOptionsConfigurationSection<TOptions>(config, name);

            return services;
        }

        /// <summary>
        /// Records the configuration section that binds <typeparamref name="TOptions"/> so FluentValidation
        /// errors report the configuration key (for example <c>Sms:Twilio:From</c>) and source instead of only
        /// the CLR type name. Prefer <see cref="BindOptions{TOptions}(IServiceCollection, IConfiguration, string?, Action{BinderOptions}?)"/>
        /// unless source-generated or custom binding is required.
        /// </summary>
        /// <typeparam name="TOptions">The options type being bound.</typeparam>
        /// <param name="configuration">
        /// The configuration bound to <typeparamref name="TOptions"/>. Only an <see cref="IConfigurationSection"/>
        /// with a non-empty <see cref="IConfigurationSection.Path"/> is recorded.
        /// </param>
        /// <param name="name">The name of the options instance, or <see langword="null"/> for the default instance.</param>
        /// <returns>The same service collection.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> is <see langword="null"/>.</exception>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public IServiceCollection TrackOptionsConfigurationSection<TOptions>(
            IConfiguration? configuration,
            string? name = null
        )
            where TOptions : class
        {
            Argument.IsNotNull(services);

            if (configuration is IConfigurationSection { Path.Length: > 0 } section)
            {
                services.AddSingleton(
                    new OptionsConfigurationSection<TOptions>(
                        name ?? Options.Options.DefaultName,
                        section.Path,
                        section
                    )
                );
            }

            return services;
        }

        /// <summary>
        /// Records the configuration section path that binds <typeparamref name="TOptions"/> so FluentValidation
        /// errors report the configuration key (for example <c>Sms:Twilio:From</c>) and source.
        /// </summary>
        /// <typeparam name="TOptions">The options type being bound.</typeparam>
        /// <param name="sectionPath">
        /// The colon-delimited configuration section path (for example <c>Sms:Twilio</c>). Empty or whitespace
        /// paths are ignored.
        /// </param>
        /// <param name="name">The name of the options instance, or <see langword="null"/> for the default instance.</param>
        /// <returns>The same service collection.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> is <see langword="null"/>.</exception>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public IServiceCollection TrackOptionsConfigurationSection<TOptions>(string? sectionPath, string? name = null)
            where TOptions : class
        {
            Argument.IsNotNull(services);

            if (!string.IsNullOrWhiteSpace(sectionPath))
            {
                services.AddSingleton(
                    new OptionsConfigurationSection<TOptions>(
                        name ?? Options.Options.DefaultName,
                        sectionPath,
                        Section: null
                    )
                );
            }

            return services;
        }

        #endregion

        #region Add Options

        /*
         * These methods add the option with a validation and return the OptionsBuilder
         */

        /// <summary>Registers named options, adds FluentValidation validation, and optionally applies custom validation.</summary>
        /// <typeparam name="TOptions">The type of the options.</typeparam>
        /// <typeparam name="TOptionValidator">The fluent validator of the options.</typeparam>
        /// <param name="optionName">The name of the options instance.</param>
        /// <param name="validation">The validation function.</param>
        /// <returns>The created options' builder.</returns>
        /// <exception cref="ArgumentNullException">Thrown when a required argument is <see langword="null"/>.</exception>
        public OptionsBuilder<TOptions> AddOptions<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions,
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TOptionValidator
        >(string? optionName = null, Func<TOptions, bool>? validation = null)
            where TOptions : class
            where TOptionValidator : class, IValidator<TOptions>
        {
            Argument.IsNotNull(services);
            optionName ??= Options.Options.DefaultName;

            if (string.Equals(optionName, Options.Options.DefaultName, StringComparison.Ordinal))
            {
                var hasValidator = services.Any(static d =>
                    !d.IsKeyedService
                    && d.ServiceType == typeof(IValidator<TOptions>)
                    && d.ImplementationType == typeof(TOptionValidator)
                );

                if (!hasValidator)
                {
                    var descriptor = new ServiceDescriptor(
                        typeof(IValidator<TOptions>),
                        typeof(TOptionValidator),
                        ServiceLifetime.Singleton
                    );
                    services.Add(descriptor);
                    _GetDefaultValidatorDescriptors(services).Entries[
                        (typeof(IValidator<TOptions>), typeof(TOptionValidator))
                    ] = descriptor;
                }

                return services
                    .AddOptions<TOptions>(optionName)
                    ._ValidateFunc(validation)
                    .ValidateFluentValidation()
                    .ValidateOnStart();
            }

            var existingAuto = _FindDefaultValidatorDescriptors(services);
            ServiceDescriptor? autoIface = null;
            _ = existingAuto?.Entries.TryGetValue(
                (typeof(IValidator<TOptions>), typeof(TOptionValidator)),
                out autoIface
            );

            var registeredLifetime = services
                .LastOrDefault(d =>
                    !d.IsKeyedService
                    && !ReferenceEquals(d, autoIface)
                    && d.ServiceType == typeof(IValidator<TOptions>)
                    && d.ImplementationType == typeof(TOptionValidator)
                )
                ?.Lifetime;

            // TypedFluentValidationValidateOptions resolves TOptionValidator inside a fresh scope, so defaulting to
            // Transient avoids captive-dependency errors if the validator takes scoped dependencies or is registered
            // after AddOptions.
            var validatorLifetime = registeredLifetime ?? ServiceLifetime.Transient;
            var concreteKey = (typeof(TOptionValidator), typeof(TOptionValidator));
            var hasActiveAutoConcrete = false;

            if (existingAuto is not null && existingAuto.Entries.TryGetValue(concreteKey, out var autoConcrete))
            {
                var index = services.IndexOf(autoConcrete);

                if (index >= 0)
                {
                    hasActiveAutoConcrete = true;

                    if (registeredLifetime is { } explicitLifetime && autoConcrete.Lifetime != explicitLifetime)
                    {
                        services[index] = new ServiceDescriptor(
                            typeof(TOptionValidator),
                            typeof(TOptionValidator),
                            explicitLifetime
                        );
                        existingAuto.Entries.Remove(concreteKey);
                    }
                }
                else
                {
                    existingAuto.Entries.Remove(concreteKey);
                }
            }

            if (
                !hasActiveAutoConcrete
                && !services.Any(static d => !d.IsKeyedService && d.ServiceType == typeof(TOptionValidator))
            )
            {
                var descriptor = new ServiceDescriptor(
                    typeof(TOptionValidator),
                    typeof(TOptionValidator),
                    validatorLifetime
                );
                services.Add(descriptor);

                if (registeredLifetime is null)
                {
                    _GetDefaultValidatorDescriptors(services).Entries[concreteKey] = descriptor;
                }
            }

            var builder = services.AddOptions<TOptions>(optionName)._ValidateFunc(validation);

            return OptionsBuilderFluentValidationExtensions
                .ValidateFluentValidationFor<TOptions, TOptionValidator>(builder)
                .ValidateOnStart();
        }

        #endregion

        #region Configure

        /// <summary>
        /// Registers named options and applies configuration from a delegate that has access to <see cref="IServiceProvider"/>.
        /// </summary>
        /// <typeparam name="TOption">The type of the options.</typeparam>
        /// <param name="configureOption">The configuration.</param>
        /// <param name="name">The name of the options instance.</param>
        /// <param name="validation">The validation function.</param>
        /// <returns>The same service collection.</returns>
        /// <exception cref="ArgumentNullException">Thrown when a required argument is <see langword="null"/>.</exception>
        public IServiceCollection Configure<TOption>(
            Action<TOption, IServiceProvider> configureOption,
            string? name = null,
            Func<TOption, bool>? validation = null
        )
            where TOption : class
        {
            Argument.IsNotNull(services);
            Argument.IsNotNull(configureOption);
            name ??= Options.Options.DefaultName;

            services.AddOptions<TOption>(name).Configure(configureOption)._ValidateFunc(validation);

            return services;
        }

        /// <summary>
        /// Registers <see cref="IOptions{TOptions}"/> in the service container (use
        /// <see cref="AddSingletonOptionValue{TOption}"/> to inject <typeparamref name="TOption"/> directly).
        /// Also runs FluentValidation validation and custom validation using the default failure message on application startup.
        /// </summary>
        /// <typeparam name="TOption">The type of the options.</typeparam>
        /// <typeparam name="TOptionValidator">The fluent validator of the options.</typeparam>
        /// <param name="config">The configuration.</param>
        /// <param name="name">The name of the options instance.</param>
        /// <param name="validation">The validation function.</param>
        /// <param name="configureBinder">Used to configure the binder options.</param>
        /// <returns>The same services collection.</returns>
        /// <exception cref="ArgumentNullException">
        /// Thrown when <paramref name="services"/> is null, or when <paramref name="config"/> is null while
        /// <paramref name="configureBinder"/> is provided.
        /// </exception>
        [RequiresUnreferencedCode(HostingTrimmingMessages.ConfigurationBinding)]
        [RequiresDynamicCode(HostingTrimmingMessages.ConfigurationBindingDynamicCode)]
        public IServiceCollection Configure<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOption,
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TOptionValidator
        >(
            IConfiguration? config,
            string? name = null,
            Func<TOption, bool>? validation = null,
            Action<BinderOptions>? configureBinder = null
        )
            where TOption : class
            where TOptionValidator : class, IValidator<TOption>
        {
            Argument.IsNotNull(services);

            if (config is null && configureBinder is not null)
            {
                throw new ArgumentNullException(
                    nameof(config),
                    "The configuration must be provided when the binder is configured."
                );
            }

            services.AddOptions<TOption, TOptionValidator>(name, validation)._AddSetupBind(config, configureBinder);

            return services;
        }

        /// <summary>
        /// Registers <see cref="IOptions{TOptions}"/> bound to the <paramref name="sectionPath"/> section of DI's
        /// <see cref="IConfiguration"/>, with FluentValidation startup validation reporting the exact configuration
        /// key path (use <see cref="AddSingletonOptionValue{TOption}"/> to inject <typeparamref name="TOption"/> directly).
        /// </summary>
        /// <typeparam name="TOption">The type of the options.</typeparam>
        /// <typeparam name="TOptionValidator">The fluent validator of the options.</typeparam>
        /// <param name="sectionPath">The colon-delimited configuration section path (for example <c>Headless:Emails:Mailkit</c>).</param>
        /// <param name="name">The name of the options instance, or <see langword="null"/> for the default instance.</param>
        /// <param name="validation">The validation function.</param>
        /// <param name="configureBinder">Used to configure the binder options.</param>
        /// <returns>The same services collection.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> is null.</exception>
        /// <exception cref="ArgumentException">Thrown when <paramref name="sectionPath"/> is null or whitespace.</exception>
        [RequiresUnreferencedCode(HostingTrimmingMessages.ConfigurationBinding)]
        [RequiresDynamicCode(HostingTrimmingMessages.ConfigurationBindingDynamicCode)]
        public IServiceCollection Configure<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOption,
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TOptionValidator
        >(
            string sectionPath,
            string? name = null,
            Func<TOption, bool>? validation = null,
            Action<BinderOptions>? configureBinder = null
        )
            where TOption : class
            where TOptionValidator : class, IValidator<TOption>
        {
            Argument.IsNotNull(services);
            Argument.IsNotNullOrWhiteSpace(sectionPath);

            services.AddOptions<TOption, TOptionValidator>(name, validation).BindSection(sectionPath, configureBinder);

            return services;
        }

        /// <summary>
        /// Registers <see cref="IOptions{TOptions}"/> bound to the <paramref name="sectionPath"/> section of DI's
        /// <see cref="IConfiguration"/> when one is registered, with FluentValidation startup validation reporting
        /// the exact configuration key path (use <see cref="AddSingletonOptionValue{TOption}"/> to inject
        /// <typeparamref name="TOption"/> directly). Unlike
        /// <see cref="Configure{TOption, TOptionValidator}(IServiceCollection, string, string?, Func{TOption, bool}?, Action{BinderOptions}?)"/>,
        /// this method succeeds without throwing when the container has no <see cref="IConfiguration"/> registration
        /// (for example in unit tests built on a bare <see cref="IServiceCollection"/>).
        /// </summary>
        /// <typeparam name="TOption">The type of the options.</typeparam>
        /// <typeparam name="TOptionValidator">The fluent validator of the options.</typeparam>
        /// <param name="sectionPath">The colon-delimited configuration section path (for example <c>Headless:Api:UserAgent</c>).</param>
        /// <param name="name">The name of the options instance, or <see langword="null"/> for the default instance.</param>
        /// <param name="validation">The validation function.</param>
        /// <param name="configureBinder">Used to configure the binder options.</param>
        /// <returns>The same services collection.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> is null.</exception>
        /// <exception cref="ArgumentException">Thrown when <paramref name="sectionPath"/> is null or whitespace.</exception>
        [RequiresUnreferencedCode(HostingTrimmingMessages.ConfigurationBinding)]
        [RequiresDynamicCode(HostingTrimmingMessages.ConfigurationBindingDynamicCode)]
        public IServiceCollection ConfigureOptionalSection<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOption,
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TOptionValidator
        >(
            string sectionPath,
            string? name = null,
            Func<TOption, bool>? validation = null,
            Action<BinderOptions>? configureBinder = null
        )
            where TOption : class
            where TOptionValidator : class, IValidator<TOption>
        {
            Argument.IsNotNull(services);
            Argument.IsNotNullOrWhiteSpace(sectionPath);

            services
                .AddOptions<TOption, TOptionValidator>(name, validation)
                .BindOptionalSection(sectionPath, configureBinder);

            return services;
        }

        /// <summary>
        /// Registers <see cref="IOptions{TOptions}"/> in the service container (use
        /// <see cref="AddSingletonOptionValue{TOption}"/> to inject <typeparamref name="TOption"/> directly).
        /// Also runs FluentValidation validation and custom validation using the default failure message on application startup.
        /// </summary>
        /// <typeparam name="TOption">The type of the options.</typeparam>
        /// <typeparam name="TOptionValidator">The fluent validator of the options.</typeparam>
        /// <param name="setupAction">The configuration.</param>
        /// <param name="name">The name of the options instance.</param>
        /// <param name="validation">The validation function.</param>
        /// <returns>The same services collection.</returns>
        /// <exception cref="ArgumentNullException">Thrown when a required argument is <see langword="null"/>.</exception>
        public IServiceCollection Configure<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOption,
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TOptionValidator
        >(Action<TOption>? setupAction, string? name = null, Func<TOption, bool>? validation = null)
            where TOption : class
            where TOptionValidator : class, IValidator<TOption>
        {
            Argument.IsNotNull(services);
            services.AddOptions<TOption, TOptionValidator>(name, validation)._AddSetupAction(setupAction);

            return services;
        }

        /// <summary>
        /// Registers <see cref="IOptions{TOptions}"/> in the service container (use
        /// <see cref="AddSingletonOptionValue{TOption}"/> to inject <typeparamref name="TOption"/> directly).
        /// Also runs FluentValidation validation and custom validation using the default failure message on application startup.
        /// </summary>
        /// <typeparam name="TOption">The type of the options.</typeparam>
        /// <typeparam name="TOptionValidator">The fluent validator of the options.</typeparam>
        /// <param name="setupAction">The configuration.</param>
        /// <param name="name">The name of the options instance.</param>
        /// <param name="validation">The validation function.</param>
        /// <returns>The same services collection.</returns>
        /// <exception cref="ArgumentNullException">Thrown when a required argument is <see langword="null"/>.</exception>
        public IServiceCollection Configure<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOption,
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TOptionValidator
        >(Action<TOption, IServiceProvider>? setupAction, string? name = null, Func<TOption, bool>? validation = null)
            where TOption : class
            where TOptionValidator : class, IValidator<TOption>
        {
            Argument.IsNotNull(services);
            services.AddOptions<TOption, TOptionValidator>(name, validation)._AddSetupAction(setupAction);

            return services;
        }

        #endregion

        #region Configure With Validate Data Annotation

        /// <summary>
        /// Registers <see cref="IOptions{TOptions}"/> in the service container (use
        /// <see cref="AddSingletonOptionValue{TOption}"/> to inject <typeparamref name="TOption"/> directly).
        /// Also runs data annotation validation and custom validation using the default failure message on application startup.
        /// </summary>
        /// <typeparam name="TOption">The type of the options.</typeparam>
        /// <param name="config">The configuration.</param>
        /// <param name="validation">The validation function.</param>
        /// <param name="configureBinder">Used to configure the binder options.</param>
        /// <returns>The same services collection.</returns>
        /// <exception cref="ArgumentNullException">Thrown when a required argument is <see langword="null"/>.</exception>
        [RequiresUnreferencedCode(HostingTrimmingMessages.ConfigurationBindingWithDataAnnotations)]
        [RequiresDynamicCode(HostingTrimmingMessages.ConfigurationBindingDynamicCode)]
        public IServiceCollection ConfigureWithValidateDataAnnotation<
            [DynamicallyAccessedMembers(
                DynamicallyAccessedMemberTypes.PublicParameterlessConstructor
                    | DynamicallyAccessedMemberTypes.PublicProperties
                    | DynamicallyAccessedMemberTypes.NonPublicProperties
            )]
                TOption
        >(IConfiguration config, Func<TOption, bool>? validation, Action<BinderOptions>? configureBinder = null)
            where TOption : class
        {
            Argument.IsNotNull(services);
            Argument.IsNotNull(config);

            services
                .AddOptions<TOption>()
                .Bind(config, configureBinder)
                ._ValidateFunc(validation)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            return services;
        }

        /// <summary>
        /// Registers <see cref="IOptions{TOptions}"/> in the service container (use
        /// <see cref="AddSingletonOptionValue{TOption}"/> to inject <typeparamref name="TOption"/> directly).
        /// Also runs data annotation validation and custom validation using the default failure message on application startup.
        /// </summary>
        /// <typeparam name="TOption">The type of the options.</typeparam>
        /// <param name="configureOption">The configuration.</param>
        /// <param name="validation">The validation function.</param>
        /// <returns>The same services collection.</returns>
        /// <exception cref="ArgumentNullException">Thrown when a required argument is <see langword="null"/>.</exception>
        [RequiresUnreferencedCode(HostingTrimmingMessages.DataAnnotations)]
        public IServiceCollection ConfigureWithValidateDataAnnotation<
            [DynamicallyAccessedMembers(
                DynamicallyAccessedMemberTypes.PublicParameterlessConstructor
                    | DynamicallyAccessedMemberTypes.PublicProperties
                    | DynamicallyAccessedMemberTypes.NonPublicProperties
            )]
                TOption
        >(Action<TOption> configureOption, Func<TOption, bool>? validation)
            where TOption : class
        {
            Argument.IsNotNull(services);
            Argument.IsNotNull(configureOption);

            services
                .AddOptions<TOption>()
                .Configure(configureOption)
                ._ValidateFunc(validation)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            return services;
        }

        /// <summary>
        /// Registers <see cref="IOptions{TOptions}"/> in the service container (use
        /// <see cref="AddSingletonOptionValue{TOption}"/> to inject <typeparamref name="TOption"/> directly).
        /// Also runs data annotation validation and custom validation using the default failure message on application startup.
        /// </summary>
        /// <typeparam name="TOption">The type of the options.</typeparam>
        /// <param name="configureOption">The configuration.</param>
        /// <param name="validation">The validation function.</param>
        /// <returns>The same services collection.</returns>
        /// <exception cref="ArgumentNullException">Thrown when a required argument is <see langword="null"/>.</exception>
        [RequiresUnreferencedCode(HostingTrimmingMessages.DataAnnotations)]
        public IServiceCollection ConfigureWithValidateDataAnnotation<
            [DynamicallyAccessedMembers(
                DynamicallyAccessedMemberTypes.PublicParameterlessConstructor
                    | DynamicallyAccessedMemberTypes.PublicProperties
                    | DynamicallyAccessedMemberTypes.NonPublicProperties
            )]
                TOption
        >(Action<TOption, IServiceProvider> configureOption, Func<TOption, bool>? validation)
            where TOption : class
        {
            Argument.IsNotNull(services);
            Argument.IsNotNull(configureOption);

            services
                .AddOptions<TOption>()
                .Configure(configureOption)
                ._ValidateFunc(validation)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            return services;
        }

        #endregion

        #region Configure With Validate Fluent Validation

        /// <summary>
        /// Registers <see cref="IOptions{TOptions}"/> in the service container (use
        /// <see cref="AddSingletonOptionValue{TOption}"/> to inject <typeparamref name="TOption"/> directly).
        /// Also runs FluentValidation validation and custom validation using the default failure message on application startup.
        /// </summary>
        /// <typeparam name="TOption">The type of the options.</typeparam>
        /// <param name="config">The configuration.</param>
        /// <param name="validation">The validation function.</param>
        /// <param name="configureBinder">Used to configure the binder options.</param>
        /// <returns>The same services collection.</returns>
        /// <exception cref="ArgumentNullException">Thrown when a required argument is <see langword="null"/>.</exception>
        [RequiresUnreferencedCode(HostingTrimmingMessages.ConfigurationBinding)]
        [RequiresDynamicCode(HostingTrimmingMessages.ConfigurationBindingDynamicCode)]
        public IServiceCollection ConfigureWithValidateFluentValidation<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOption
        >(IConfiguration config, Func<TOption, bool>? validation = null, Action<BinderOptions>? configureBinder = null)
            where TOption : class
        {
            Argument.IsNotNull(services);
            Argument.IsNotNull(config);

            services
                .AddOptions<TOption>()
                .BindSection(config, configureBinder)
                ._ValidateFunc(validation)
                .ValidateFluentValidation()
                .ValidateOnStart();

            return services;
        }

        /// <summary>
        /// Registers <see cref="IOptions{TOptions}"/> in the service container (use
        /// <see cref="AddSingletonOptionValue{TOption}"/> to inject <typeparamref name="TOption"/> directly).
        /// Also runs FluentValidation validation and custom validation using the default failure message on application startup.
        /// </summary>
        /// <typeparam name="TOption">The type of the options.</typeparam>
        /// <param name="configureOption">The configuration.</param>
        /// <param name="validation">The validation function.</param>
        /// <returns>The same services collection.</returns>
        /// <exception cref="ArgumentNullException">Thrown when a required argument is <see langword="null"/>.</exception>
        public IServiceCollection ConfigureWithValidateFluentValidation<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOption
        >(Action<TOption> configureOption, Func<TOption, bool>? validation = null)
            where TOption : class
        {
            Argument.IsNotNull(services);
            Argument.IsNotNull(configureOption);

            services
                .AddOptions<TOption>()
                .Configure(configureOption)
                ._ValidateFunc(validation)
                .ValidateFluentValidation()
                .ValidateOnStart();

            return services;
        }

        /// <summary>
        /// Registers <see cref="IOptions{TOptions}"/> in the service container (use
        /// <see cref="AddSingletonOptionValue{TOption}"/> to inject <typeparamref name="TOption"/> directly).
        /// Also runs FluentValidation validation and custom validation using the default failure message on application startup.
        /// </summary>
        /// <typeparam name="TOption">The type of the options.</typeparam>
        /// <param name="configureOption">The configuration.</param>
        /// <param name="validation">The validation function.</param>
        /// <returns>The same services collection.</returns>
        /// <exception cref="ArgumentNullException">Thrown when a required argument is <see langword="null"/>.</exception>
        public IServiceCollection ConfigureWithValidateFluentValidation<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOption
        >(Action<TOption, IServiceProvider> configureOption, Func<TOption, bool>? validation = null)
            where TOption : class
        {
            Argument.IsNotNull(services);
            Argument.IsNotNull(configureOption);

            services
                .AddOptions<TOption>()
                .Configure(configureOption)
                ._ValidateFunc(validation)
                .ValidateFluentValidation()
                .ValidateOnStart();

            return services;
        }

        #endregion
    }

    extension<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions>(
        OptionsBuilder<TOptions> builder
    )
        where TOptions : class
    {
        #region Bind Section

        /// <summary>
        /// Binds <typeparamref name="TOptions"/> to <paramref name="config"/> and records the configuration section
        /// so FluentValidation errors report the exact configuration key and source.
        /// </summary>
        /// <param name="config">The configuration section to bind.</param>
        /// <param name="configureBinder">Used to configure the binder options.</param>
        /// <returns>The <see cref="OptionsBuilder{TOptions}"/> so that additional calls can be chained.</returns>
        /// <exception cref="ArgumentNullException">
        /// Thrown when <paramref name="builder"/> or <paramref name="config"/> is <see langword="null"/>.
        /// </exception>
        [RequiresUnreferencedCode(HostingTrimmingMessages.ConfigurationBinding)]
        [RequiresDynamicCode(HostingTrimmingMessages.ConfigurationBindingDynamicCode)]
        public OptionsBuilder<TOptions> BindSection(
            IConfiguration config,
            Action<BinderOptions>? configureBinder = null
        )
        {
            Argument.IsNotNull(builder);
            Argument.IsNotNull(config);

            builder.Bind(config, configureBinder);
            builder.Services.TrackOptionsConfigurationSection<TOptions>(config, builder.Name);

            return builder;
        }

        /// <summary>
        /// Binds <typeparamref name="TOptions"/> to the configuration section at <paramref name="configSectionPath"/>
        /// and records that path so FluentValidation errors report the exact configuration key and source.
        /// </summary>
        /// <param name="configSectionPath">
        /// The colon-delimited configuration section path (for example <c>Sms:Twilio</c>).
        /// </param>
        /// <param name="configureBinder">Used to configure the binder options.</param>
        /// <returns>The <see cref="OptionsBuilder{TOptions}"/> so that additional calls can be chained.</returns>
        /// <exception cref="ArgumentNullException">
        /// Thrown when <paramref name="builder"/> or <paramref name="configSectionPath"/> is <see langword="null"/>.
        /// </exception>
        [RequiresUnreferencedCode(HostingTrimmingMessages.ConfigurationBinding)]
        [RequiresDynamicCode(HostingTrimmingMessages.ConfigurationBindingDynamicCode)]
        public OptionsBuilder<TOptions> BindSection(
            string configSectionPath,
            Action<BinderOptions>? configureBinder = null
        )
        {
            Argument.IsNotNull(builder);
            Argument.IsNotNull(configSectionPath);

            builder.BindConfiguration(configSectionPath, configureBinder);
            builder.Services.TrackOptionsConfigurationSection<TOptions>(configSectionPath, builder.Name);

            return builder;
        }

        /// <summary>
        /// Binds <typeparamref name="TOptions"/> to the configuration section at <paramref name="configSectionPath"/>
        /// when <see cref="IConfiguration"/> is registered in DI, and records that path so FluentValidation errors
        /// report the exact configuration key and source. Unlike <c>BindSection</c>, this method succeeds
        /// without throwing when the container has no <see cref="IConfiguration"/> registration (for example in unit
        /// tests built on a bare <see cref="IServiceCollection"/>).
        /// </summary>
        /// <param name="configSectionPath">
        /// The colon-delimited configuration section path (for example <c>Headless:Api:UserAgent</c>).
        /// </param>
        /// <param name="configureBinder">Used to configure the binder options.</param>
        /// <returns>The <see cref="OptionsBuilder{TOptions}"/> so that additional calls can be chained.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="builder"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException">
        /// Thrown when <paramref name="configSectionPath"/> is <see langword="null"/> or whitespace.
        /// </exception>
        [RequiresUnreferencedCode(HostingTrimmingMessages.ConfigurationBinding)]
        [RequiresDynamicCode(HostingTrimmingMessages.ConfigurationBindingDynamicCode)]
        public OptionsBuilder<TOptions> BindOptionalSection(
            string configSectionPath,
            Action<BinderOptions>? configureBinder = null
        )
        {
            Argument.IsNotNull(builder);
            Argument.IsNotNullOrWhiteSpace(configSectionPath);

            var optionsName = builder.Name;

            builder.Configure<IServiceProvider>(
                (options, serviceProvider) =>
                {
                    var configuration = serviceProvider.GetService<IConfiguration>();
                    if (configuration is null)
                    {
                        return;
                    }

                    configuration.GetSection(configSectionPath).Bind(options, configureBinder);
                }
            );

            builder.Services.AddSingleton<IOptionsChangeTokenSource<TOptions>>(serviceProvider =>
            {
                var configuration = serviceProvider.GetService<IConfiguration>();
                return configuration is not null
                    ? new ConfigurationChangeTokenSource<TOptions>(optionsName, configuration)
                    : new NoOpOptionsChangeTokenSource<TOptions>(optionsName);
            });

            builder.Services.TrackOptionsConfigurationSection<TOptions>(configSectionPath, optionsName);

            return builder;
        }

        #endregion

        #region Helpers

        private OptionsBuilder<TOptions> _ValidateFunc(Func<TOptions, bool>? validation)
        {
            if (validation is not null)
            {
                builder.Validate(validation);
            }

            return builder;
        }

        private OptionsBuilder<TOptions> _AddSetupAction(Action<TOptions, IServiceProvider>? setupAction)
        {
            if (setupAction is not null)
            {
                builder.Configure(setupAction);
            }

            return builder;
        }

        private OptionsBuilder<TOptions> _AddSetupAction(Action<TOptions>? setupAction)
        {
            if (setupAction is not null)
            {
                builder.Configure(setupAction);
            }

            return builder;
        }

        [RequiresUnreferencedCode(HostingTrimmingMessages.ConfigurationBinding)]
        [RequiresDynamicCode(HostingTrimmingMessages.ConfigurationBindingDynamicCode)]
        private OptionsBuilder<TOptions> _AddSetupBind(IConfiguration? config, Action<BinderOptions>? configureBinder)
        {
            if (config is not null)
            {
                builder.BindSection(config, configureBinder);
            }

            return builder;
        }

        #endregion
    }

    private static DefaultOptionValidatorDescriptors? _FindDefaultValidatorDescriptors(IServiceCollection services)
    {
        return services
                .FirstOrDefault(static d =>
                    !d.IsKeyedService && d.ServiceType == typeof(DefaultOptionValidatorDescriptors)
                )
                ?.ImplementationInstance as DefaultOptionValidatorDescriptors;
    }

    private static DefaultOptionValidatorDescriptors _GetDefaultValidatorDescriptors(IServiceCollection services)
    {
        if (_FindDefaultValidatorDescriptors(services) is not { } descriptors)
        {
            descriptors = new DefaultOptionValidatorDescriptors();
            services.AddSingleton(descriptors);
        }

        return descriptors;
    }

    private sealed class DefaultOptionValidatorDescriptors
    {
        public Dictionary<(Type ServiceType, Type ImplementationType), ServiceDescriptor> Entries { get; } = [];
    }

    private sealed class NoOpOptionsChangeTokenSource<TOptions>(string? name) : IOptionsChangeTokenSource<TOptions>
    {
        public string? Name { get; } = name;

        public IChangeToken GetChangeToken() => NoOpChangeToken.Instance;
    }

    private sealed class NoOpChangeToken : IChangeToken
    {
        public static readonly NoOpChangeToken Instance = new();

        public bool HasChanged => false;

        public bool ActiveChangeCallbacks => false;

        public IDisposable RegisterChangeCallback(Action<object?> callback, object? state) => EmptyDisposable.Instance;
    }

    private sealed class EmptyDisposable : IDisposable
    {
        public static readonly EmptyDisposable Instance = new();

        public void Dispose() { }
    }
}
