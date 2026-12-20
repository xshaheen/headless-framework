// Copyright (c) Mahmoud Shaheen. All rights reserved.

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
    /// <summary>
    /// Registers an <see cref="IValidateOptions{TOptions}"/> that resolves an
    /// <c>IValidator&lt;TOptions&gt;</c> from DI and validates the options instance at startup (when
    /// chained with <c>ValidateOnStart()</c>).
    /// </summary>
    /// <typeparam name="TOptions">The options type to be configured.</typeparam>
    /// <param name="optionsBuilder">The options builder to add the services to.</param>
    /// <returns>The <see cref="OptionsBuilder{TOptions}"/> so that additional calls can be chained.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="optionsBuilder"/> is <see langword="null"/>.</exception>
    public static OptionsBuilder<TOptions> ValidateFluentValidation<TOptions>(
        this OptionsBuilder<TOptions> optionsBuilder
    )
        where TOptions : class
    {
        Argument.IsNotNull(optionsBuilder);

        optionsBuilder.Services.AddTransient<IValidateOptions<TOptions>>(
            provider => new FluentValidationValidateOptions<TOptions>(optionsBuilder.Name, provider)
        );

        return optionsBuilder;
    }

    /// <summary>
    /// Records the configuration section path that binds this options instance so FluentValidation errors report
    /// the configuration key (for example <c>Sms:Twilio:From</c>) instead of only the CLR type name.
    /// </summary>
    /// <typeparam name="TOptions">The options type being bound.</typeparam>
    /// <param name="optionsBuilder">The options builder receiving the configuration binding.</param>
    /// <param name="configuration">
    /// The configuration passed to <c>Bind</c>. Only an <see cref="IConfigurationSection"/> with a non-empty
    /// <see cref="IConfigurationSection.Path"/> is recorded; a root <see cref="IConfiguration"/> or empty path is ignored.
    /// </param>
    /// <returns>The <see cref="OptionsBuilder{TOptions}"/> so that additional calls can be chained.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="optionsBuilder"/> is <see langword="null"/>.</exception>
    public static OptionsBuilder<TOptions> TrackConfigurationSection<TOptions>(
        this OptionsBuilder<TOptions> optionsBuilder,
        IConfiguration? configuration
    )
        where TOptions : class
    {
        Argument.IsNotNull(optionsBuilder);

        optionsBuilder.Services.TrackOptionsConfigurationSection<TOptions>(configuration, optionsBuilder.Name);

        return optionsBuilder;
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

            var builder = new ValidateOptionsResultBuilder();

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

            if (!validationResult.IsValid)
            {
                var optionTypeName = typeof(TOptions).Name;
                var sectionPath = _ResolveSectionPath(name);

                foreach (var error in validationResult.Errors)
                {
                    var memberName = OptionsConfigurationKeyFormatter.Format(
                        sectionPath,
                        optionTypeName,
                        error.PropertyName
                    );
                    builder.AddError(error.ErrorMessage, memberName);
                }
            }

            return builder.Build();
        }

        private string? _ResolveSectionPath(string? name)
        {
            var effectiveName = name ?? Options.DefaultName;
            string? matchedPath = null;

            foreach (var registration in serviceProvider.GetServices<OptionsConfigurationSection<TOptions>>())
            {
                if (string.Equals(registration.Name, effectiveName, StringComparison.Ordinal))
                {
                    matchedPath = registration.Path;
                }
            }

            return matchedPath;
        }
    }
}
