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

[PublicAPI]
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
            services.TryAddEnumerable(
                new ServiceDescriptor(typeof(IValidator<TOptions>), typeof(TValidator), lifetime)
            );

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
            services._TrackBoundSection<TOptions>(config, effectiveName, configureBinder);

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
            services._TrackBoundSection<TOptions>(config, name, configureBinder);

            return services;
        }

        /// <summary>
        /// Records the configuration section that binds <typeparamref name="TOptions"/> so FluentValidation
        /// errors report the configuration key (for example <c>Sms:Twilio:From</c>) and source instead of only
        /// the CLR type name, and so a key that no option reads stops the host's start. Prefer <see cref="BindOptions{TOptions}(IServiceCollection, IConfiguration, string?, Action{BinderOptions}?)"/>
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
        public IServiceCollection TrackOptionsConfigurationSection<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TOptions
        >(IConfiguration? configuration, string? name = null)
            where TOptions : class
        {
            Argument.IsNotNull(services);

            return services._TrackBoundSection<TOptions>(configuration, name, configureBinder: null);
        }

        /// <summary>
        /// Records the configuration section path that binds <typeparamref name="TOptions"/> so FluentValidation
        /// errors report the configuration key (for example <c>Sms:Twilio:From</c>) and source, and so a key that no
        /// option reads stops the host's start.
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
        public IServiceCollection TrackOptionsConfigurationSection<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TOptions
        >(string? sectionPath, string? name = null)
            where TOptions : class
        {
            Argument.IsNotNull(services);

            return services._TrackBoundSection<TOptions>(sectionPath, name, configureBinder: null);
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

            return services
                .AddUnknownConfigurationKeyCheck()
                .AddOptionValidator<TOptions, TOptionValidator>()
                .AddOptions<TOptions>(optionName)
                ._ValidateFunc(validation)
                .ValidateFluentValidation()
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
        /// Registers <see cref="IOptions{TOptions}"/> and <typeparamref name="TOption"/> to the services' container.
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
        /// Registers <see cref="IOptions{TOptions}"/> and <typeparamref name="TOption"/> bound to the
        /// <paramref name="sectionPath"/> section of DI's <see cref="IConfiguration"/>, with FluentValidation
        /// startup validation reporting the exact configuration key path.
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
        /// Registers <see cref="IOptions{TOptions}"/> and <typeparamref name="TOption"/> bound to the
        /// <paramref name="sectionPath"/> section of DI's <see cref="IConfiguration"/> when one is registered,
        /// with FluentValidation startup validation reporting the exact configuration key path. Unlike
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
        /// Registers <see cref="IOptions{TOptions}"/> and <typeparamref name="TOption"/> to the services container.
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
        /// Registers <see cref="IOptions{TOptions}"/> and <typeparamref name="TOption"/> to the services container.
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
        /// Registers <see cref="IOptions{TOptions}"/> and <typeparamref name="TOption"/> to the services container.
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
                .BindSection(config, configureBinder)
                ._ValidateFunc(validation)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            return services;
        }

        /// <summary>
        /// Registers <see cref="IOptions{TOptions}"/> and <typeparamref name="TOption"/> to the services container.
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
        /// Registers <see cref="IOptions{TOptions}"/> and <typeparamref name="TOption"/> to the services container.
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
        /// Registers <see cref="IOptions{TOptions}"/> and <typeparamref name="TOption"/> to the services container.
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
        /// Registers <see cref="IOptions{TOptions}"/> and <typeparamref name="TOption"/> to the services container.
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
        /// Registers <see cref="IOptions{TOptions}"/> and <typeparamref name="TOption"/> to the services container.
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
            builder.Services._TrackBoundSection<TOptions>(config, builder.Name, configureBinder);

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
            builder.Services._TrackBoundSection<TOptions>(configSectionPath, builder.Name, configureBinder);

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

            builder.Services._TrackBoundSection<TOptions>(configSectionPath, optionsName, configureBinder);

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

    /// <summary>
    /// Records the section path that names the keys below <paramref name="property"/> of <typeparamref name="TOptions"/> in
    /// a validation error, without declaring that the host reads the section. For options whose validator covers more
    /// than the host binds.
    /// </summary>
    internal static IServiceCollection NameOptionsConfigurationSection<TOptions>(
        this IServiceCollection services,
        string sectionPath,
        string property
    )
        where TOptions : class
    {
        return services.AddSingleton(
            new OptionsConfigurationSection<TOptions>(Options.Options.DefaultName, sectionPath, Section: null, property)
        );
    }

    /// <summary>
    /// Undoes one <c>TrackOptionsConfigurationSection</c> call for the default instance of <typeparamref name="TOptions"/>
    /// at <paramref name="sectionPath"/>, for a registration that stops reading a section an earlier one bound. An
    /// application that also binds the section keeps the record of its own call.
    /// </summary>
    internal static IServiceCollection UntrackOptionsConfigurationSection<TOptions>(
        this IServiceCollection services,
        string sectionPath
    )
        where TOptions : class
    {
        removeOne(instance =>
            instance is OptionsConfigurationSection<TOptions> { Name.Length: 0, Section: null } named
            && isAt(named.Path)
        );
        removeOne(instance =>
            instance is BoundConfigurationSection { Section: null } bound
            && bound.OptionsType == typeof(TOptions)
            && isAt(bound.Path)
        );

        return services;

        // The records of two calls are equal, so it does not matter whose is removed.
        void removeOne(Func<object?, bool> matches)
        {
            var descriptor = services.FirstOrDefault(descriptor =>
                !descriptor.IsKeyedService && matches(descriptor.ImplementationInstance)
            );

            if (descriptor is not null)
            {
                services.Remove(descriptor);
            }
        }

        bool isAt(string path) => string.Equals(path, sectionPath, StringComparison.OrdinalIgnoreCase);
    }

    private static IServiceCollection _TrackBoundSection<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TOptions
    >(
        this IServiceCollection services,
        IConfiguration? configuration,
        string? name,
        Action<BinderOptions>? configureBinder
    )
        where TOptions : class
    {
        // The configuration root has no path to name a key with.
        return configuration is IConfigurationSection { Path.Length: > 0 } section
            ? services._AddOptionsConfigurationSection<TOptions>(name, section.Path, section, configureBinder)
            : services;
    }

    private static IServiceCollection _TrackBoundSection<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TOptions
    >(this IServiceCollection services, string? sectionPath, string? name, Action<BinderOptions>? configureBinder)
        where TOptions : class
    {
        return string.IsNullOrWhiteSpace(sectionPath)
            ? services
            : services._AddOptionsConfigurationSection<TOptions>(name, sectionPath, section: null, configureBinder);
    }

    private static IServiceCollection _AddOptionsConfigurationSection<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TOptions
    >(
        this IServiceCollection services,
        string? name,
        string sectionPath,
        IConfigurationSection? section,
        Action<BinderOptions>? configureBinder
    )
        where TOptions : class
    {
        var binderOptions = new BinderOptions();
        configureBinder?.Invoke(binderOptions);

        services.AddSingleton(
            new OptionsConfigurationSection<TOptions>(name ?? Options.Options.DefaultName, sectionPath, section)
        );

        // A binder that also sets non-public properties reads keys the public ones do not declare.
        services.AddSingleton(
            new BoundConfigurationSection(
                sectionPath,
                section,
                binderOptions.BindNonPublicProperties ? null : typeof(TOptions)
            )
        );

        return services.AddUnknownConfigurationKeyCheck();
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
