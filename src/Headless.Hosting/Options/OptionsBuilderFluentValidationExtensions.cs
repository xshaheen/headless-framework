// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using FluentValidation;
using Headless.Checks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.Extensions.Options;

/// <summary>
/// Extension methods that wire FluentValidation validators into the <see cref="OptionsBuilder{TOptions}"/> pipeline.
/// </summary>
public static class OptionsBuilderFluentValidationExtensions
{
    extension<TOptions>(OptionsBuilder<TOptions> optionsBuilder)
        where TOptions : class
    {
        /// <summary>
        /// Registers an <see cref="IValidateOptions{TOptions}"/> that resolves every registered
        /// <c>IValidator&lt;TOptions&gt;</c> from DI and validates the options instance at startup (when
        /// chained with <c>ValidateOnStart()</c>).
        /// </summary>
        /// <returns>The <see cref="OptionsBuilder{TOptions}"/> so that additional calls can be chained.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="optionsBuilder"/> is <see langword="null"/>.</exception>
        public OptionsBuilder<TOptions> ValidateFluentValidation()
        {
            Argument.IsNotNull(optionsBuilder);

            if (_GetRegistry<TOptions>(optionsBuilder.Services).TryAdd(optionsBuilder.Name, validatorType: null))
            {
                optionsBuilder.Services.AddTransient<IValidateOptions<TOptions>>(
                    provider => new FluentValidationValidateOptions<TOptions>(optionsBuilder.Name, provider)
                );
            }

            return optionsBuilder;
        }

        /// <summary>
        /// Records the configuration section bound to this options instance so FluentValidation errors report
        /// the configuration key (for example <c>Sms:Twilio:From</c>) and source instead of only the CLR type name.
        /// Prefer <c>BindSection</c> when binding and tracking together.
        /// </summary>
        /// <param name="configuration">
        /// The configuration passed to <c>Bind</c>. Only an <see cref="IConfigurationSection"/> with a non-empty
        /// <see cref="IConfigurationSection.Path"/> is recorded; a root <see cref="IConfiguration"/> or empty path is ignored.
        /// </param>
        /// <returns>The <see cref="OptionsBuilder{TOptions}"/> so that additional calls can be chained.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="optionsBuilder"/> is <see langword="null"/>.</exception>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public OptionsBuilder<TOptions> TrackConfigurationSection(IConfiguration? configuration)
        {
            Argument.IsNotNull(optionsBuilder);

            optionsBuilder.Services.TrackOptionsConfigurationSection<TOptions>(configuration, optionsBuilder.Name);

            return optionsBuilder;
        }

        /// <summary>
        /// Records the configuration section path bound to this options instance (for example after calling
        /// <c>BindConfiguration</c>) so FluentValidation errors report the configuration key and source.
        /// Prefer <c>BindSection</c> when binding and tracking together.
        /// </summary>
        /// <param name="sectionPath">
        /// The colon-delimited configuration section path (for example <c>Sms:Twilio</c>). Empty or whitespace
        /// paths are ignored.
        /// </param>
        /// <returns>The <see cref="OptionsBuilder{TOptions}"/> so that additional calls can be chained.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="optionsBuilder"/> is <see langword="null"/>.</exception>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public OptionsBuilder<TOptions> TrackConfigurationSection(string? sectionPath)
        {
            Argument.IsNotNull(optionsBuilder);

            optionsBuilder.Services.TrackOptionsConfigurationSection<TOptions>(sectionPath, optionsBuilder.Name);

            return optionsBuilder;
        }
    }

    internal static OptionsBuilder<TOptions> ValidateFluentValidationFor<TOptions, TOptionValidator>(
        OptionsBuilder<TOptions> optionsBuilder
    )
        where TOptions : class
        where TOptionValidator : class, IValidator<TOptions>
    {
        Argument.IsNotNull(optionsBuilder);

        if (_GetRegistry<TOptions>(optionsBuilder.Services).TryAdd(optionsBuilder.Name, typeof(TOptionValidator)))
        {
            optionsBuilder.Services.AddTransient<IValidateOptions<TOptions>>(
                provider => new TypedFluentValidationValidateOptions<TOptions, TOptionValidator>(
                    optionsBuilder.Name,
                    provider
                )
            );
        }

        return optionsBuilder;
    }

    private static RegisteredOptionValidators<TOptions> _GetRegistry<TOptions>(IServiceCollection services)
        where TOptions : class
    {
        if (
            services
                .FirstOrDefault(static d => d.ServiceType == typeof(RegisteredOptionValidators<TOptions>))
                ?.ImplementationInstance
            is not RegisteredOptionValidators<TOptions> registry
        )
        {
            registry = new RegisteredOptionValidators<TOptions>();
            services.AddSingleton(registry);
        }

        return registry;
    }

    private sealed class RegisteredOptionValidators<TOptions>
        where TOptions : class
    {
        private readonly HashSet<(string? Name, Type? ValidatorType)> _entries = [];

        public bool TryAdd(string? name, Type? validatorType) => _entries.Add((name, validatorType));
    }

    private sealed class FluentValidationValidateOptions<TOptions>(string? optionName, IServiceProvider serviceProvider)
        : IValidateOptions<TOptions>
        where TOptions : class
    {
        /// <summary>
        /// Validates a specific named options instance (or all when <paramref name="name"/> is null).
        /// </summary>
        /// <param name="name">The name of the options instance being validated.</param>
        /// <param name="options">The options instance.</param>
        /// <returns>The <see cref="ValidateOptionsResult"/> result.</returns>
        public ValidateOptionsResult Validate(string? name, TOptions options)
        {
            // Null name is used to configure all named options.
            if (optionName is not null && !string.Equals(optionName, name, StringComparison.Ordinal))
            {
                // Ignored if not validating this instance.
                return ValidateOptionsResult.Skip;
            }

            // Ensure options are provided to validate against
            Argument.IsNotNull(options);

            using var scope = serviceProvider.CreateScope();
            var validators = scope.ServiceProvider.GetServices<IValidator<TOptions>>().ToList();

            if (validators.Count == 0)
            {
                // Surface a clear options-validation failure instead of letting a raw DI
                // InvalidOperationException escape through ValidateOnStart at host startup.
                return ValidateOptionsResult.Fail(
                    $"No '{typeof(IValidator<TOptions>).Name}' is registered to validate options '{typeof(TOptions).Name}'. "
                        + "Register the validator (for example via AddOptionValidator or the AddOptions<TOptions, TValidator> overload) before calling ValidateFluentValidation()."
                );
            }

            return _RunValidators(serviceProvider, name, options, validators);
        }
    }

    private sealed class TypedFluentValidationValidateOptions<TOptions, TOptionValidator>(
        string? optionName,
        IServiceProvider serviceProvider
    ) : IValidateOptions<TOptions>
        where TOptions : class
        where TOptionValidator : class, IValidator<TOptions>
    {
        public ValidateOptionsResult Validate(string? name, TOptions options)
        {
            if (optionName is not null && !string.Equals(optionName, name, StringComparison.Ordinal))
            {
                return ValidateOptionsResult.Skip;
            }

            Argument.IsNotNull(options);

            using var scope = serviceProvider.CreateScope();
            var validator = scope.ServiceProvider.GetRequiredService<TOptionValidator>();

            return _RunValidators(serviceProvider, name, options, [validator]);
        }
    }

    private static ValidateOptionsResult _RunValidators<TOptions>(
        IServiceProvider serviceProvider,
        string? name,
        TOptions options,
        IReadOnlyList<IValidator<TOptions>> validators
    )
        where TOptions : class
    {
        List<string>? failures = null;
        string? optionTypeName = null;
        OptionsConfigurationSection<TOptions>? binding = null;
        IConfigurationRoot? configurationRoot = null;
        IConfigurationSection? boundSection = null;
        var resolvedContext = false;

        foreach (var validator in validators)
        {
            var validationResult = validator.Validate(options);

            if (validationResult.IsValid)
            {
                continue;
            }

            if (!resolvedContext)
            {
                optionTypeName = typeof(TOptions).Name;
                binding = _ResolveBinding<TOptions>(serviceProvider, name);
                var configuration = serviceProvider.GetService<IConfiguration>();
                configurationRoot = configuration as IConfigurationRoot;
                boundSection = binding?.Section
                    ?? (binding is not null ? configuration?.GetSection(binding.Path) : null);
                resolvedContext = true;
            }

            failures ??= [with(validationResult.Errors.Count)];

            foreach (var error in validationResult.Errors)
            {
                failures.Add(
                    OptionsConfigurationKeyFormatter.FormatFailure(
                        binding?.Path,
                        boundSection,
                        configurationRoot,
                        optionTypeName!,
                        name,
                        error.PropertyName,
                        error.ErrorMessage
                    )
                );
            }
        }

        return failures is null ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static OptionsConfigurationSection<TOptions>? _ResolveBinding<TOptions>(
        IServiceProvider serviceProvider,
        string? name
    )
        where TOptions : class
    {
        var effectiveName = name ?? Options.DefaultName;
        OptionsConfigurationSection<TOptions>? matched = null;

        foreach (var registration in serviceProvider.GetServices<OptionsConfigurationSection<TOptions>>())
        {
            if (string.Equals(registration.Name, effectiveName, StringComparison.Ordinal))
            {
                matched = registration;
            }
        }

        return matched;
    }
}
