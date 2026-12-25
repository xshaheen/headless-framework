// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using FluentValidation;
using Headless.Checks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.Extensions.Options;

/// <summary>
/// Extension methods that wire FluentValidation validators into the <see cref="OptionsBuilder{TOptions}"/> pipeline.
/// </summary>
[PublicAPI]
public static class OptionsBuilderFluentValidationExtensions
{
    extension<TOptions>(OptionsBuilder<TOptions> optionsBuilder)
        where TOptions : class
    {
        /// <summary>
        /// Registers an <see cref="IValidateOptions{TOptions}"/> that resolves an
        /// <c>IValidator&lt;TOptions&gt;</c> from DI and validates the options instance at startup (when
        /// chained with <c>ValidateOnStart()</c>).
        /// </summary>
        /// <returns>The <see cref="OptionsBuilder{TOptions}"/> so that additional calls can be chained.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="optionsBuilder"/> is <see langword="null"/>.</exception>
        public OptionsBuilder<TOptions> ValidateFluentValidation()
        {
            Argument.IsNotNull(optionsBuilder);

            optionsBuilder.Services.AddTransient<IValidateOptions<TOptions>>(
                provider => new FluentValidationValidateOptions<TOptions>(optionsBuilder.Name, provider)
            );

            return optionsBuilder;
        }
    }

    extension<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TOptions>(
        OptionsBuilder<TOptions> optionsBuilder
    )
        where TOptions : class
    {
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
            var validator = scope.ServiceProvider.GetService<IValidator<TOptions>>();

            if (validator is null)
            {
                // Surface a clear options-validation failure instead of letting a raw DI
                // InvalidOperationException escape through ValidateOnStart at host startup.
                return ValidateOptionsResult.Fail(
                    $"No '{typeof(IValidator<TOptions>).Name}' is registered to validate options '{typeof(TOptions).Name}'. "
                        + "Register the validator (for example via AddOptionValidator or the AddOptions<TOptions, TValidator> overload) before calling ValidateFluentValidation()."
                );
            }

            var validationResult = validator.Validate(options);

            if (validationResult.IsValid)
            {
                return ValidateOptionsResult.Success;
            }

            var optionTypeName = typeof(TOptions).Name;
            var binding = _ResolveBinding(name);
            var configuration = serviceProvider.GetService<IConfiguration>();
            var configurationRoot = configuration as IConfigurationRoot;
            var boundSection = binding?.Section
                ?? (binding is not null ? configuration?.GetSection(binding.Path) : null);

            var failures = new List<string>(validationResult.Errors.Count);

            foreach (var error in validationResult.Errors)
            {
                failures.Add(
                    OptionsConfigurationKeyFormatter.FormatFailure(
                        binding?.Holds(error.PropertyName) is true ? binding.Path : null,
                        boundSection,
                        configurationRoot,
                        optionTypeName,
                        name,
                        error.PropertyName,
                        error.ErrorMessage
                    )
                );
            }

            return ValidateOptionsResult.Fail(failures);
        }

        private OptionsConfigurationSection<TOptions>? _ResolveBinding(string? name)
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
}
