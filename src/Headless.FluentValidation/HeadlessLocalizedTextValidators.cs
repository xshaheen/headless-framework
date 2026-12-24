// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Checks;
using Headless.FluentValidation;
using Headless.Primitives;

namespace FluentValidation;

/// <summary>FluentValidation extension rules for <see cref="LocalizedText"/> properties.</summary>
[PublicAPI]
public static class HeadlessLocalizedTextValidators
{
#nullable disable // keep the builder nullability-agnostic: binds to nullable and non-nullable properties, preserving the caller's nullability
    extension<T>(IRuleBuilder<T, LocalizedText> builder)
    {
        /// <summary>Validates that the <see cref="LocalizedText"/> contains at least one translation.</summary>
        public IRuleBuilderOptions<T, LocalizedText> HasAnyTranslation()
        {
            return builder
                .Must(static value => value is null || !value.IsEmpty)
                .WithErrorDescriptor(static () => FluentValidatorErrors.MissingTranslation());
        }

        /// <summary>Validates that the <see cref="LocalizedText"/> contains a translation for <paramref name="culture"/>.</summary>
        /// <param name="culture">The required BCP-47 culture tag (for example <c>"ar"</c> or <c>"en"</c>).</param>
        /// <exception cref="ArgumentException"><paramref name="culture"/> is blank or malformed.</exception>
        public IRuleBuilderOptions<T, LocalizedText> HasTranslation(string culture)
        {
            var normalized = LocalizedText.NormalizeCultureKey(culture, nameof(culture));

            return builder
                .Must(
                    (_, value, context) =>
                    {
                        if (value is null || value.ContainsKey(normalized))
                        {
                            return true;
                        }

                        context.MessageFormatter.AppendArgument("Culture", normalized);

                        return false;
                    }
                )
                .WithErrorDescriptor(static () => FluentValidatorErrors.MissingRequiredCulture());
        }

        /// <summary>Validates that the <see cref="LocalizedText"/> contains translations for every culture in <paramref name="cultures"/>.</summary>
        /// <param name="cultures">The required BCP-47 culture tags.</param>
        /// <exception cref="ArgumentNullException"><paramref name="cultures"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="cultures"/> is empty or contains a malformed culture tag.</exception>
        public IRuleBuilderOptions<T, LocalizedText> HasRequiredCultures(params IEnumerable<string> cultures)
        {
            Argument.IsNotNull(cultures);

            var required = _NormalizeCultures(cultures, nameof(cultures));

            return builder
                .Must(
                    (_, value, context) =>
                    {
                        if (value is null)
                        {
                            return true;
                        }

                        List<string> missing = null;

                        for (var i = 0; i < required.Length; i++)
                        {
                            if (!value.ContainsKey(required[i]))
                            {
                                missing ??= [];
                                missing.Add(required[i]);
                            }
                        }

                        if (missing is null)
                        {
                            return true;
                        }

                        context.MessageFormatter.AppendArgument("MissingCultures", string.Join(", ", missing));

                        return false;
                    }
                )
                .WithErrorDescriptor(static () => FluentValidatorErrors.MissingRequiredCultures());
        }

        /// <summary>Validates that every stored translation has length at most <paramref name="maxLength"/>.</summary>
        /// <param name="maxLength">The maximum character length per translation. Must be positive.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxLength"/> is not positive.</exception>
        public IRuleBuilderOptions<T, LocalizedText> MaxTranslationLength(int maxLength)
        {
            Argument.IsPositive(maxLength);

            return builder
                .Must(
                    (_, value, context) =>
                    {
                        if (value is null)
                        {
                            return true;
                        }

                        foreach (var (culture, text) in value)
                        {
                            if (text.Length > maxLength)
                            {
                                context
                                    .MessageFormatter.AppendArgument("Culture", culture)
                                    .AppendArgument("MaxLength", maxLength)
                                    .AppendArgument("TotalLength", text.Length);

                                return false;
                            }
                        }

                        return true;
                    }
                )
                .WithErrorDescriptor(static () => FluentValidatorErrors.TranslationMaxLength());
        }

        /// <summary>Validates that every stored translation has length at least <paramref name="minLength"/>.</summary>
        /// <param name="minLength">The minimum character length per translation. Must be zero or positive.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="minLength"/> is negative.</exception>
        public IRuleBuilderOptions<T, LocalizedText> MinTranslationLength(int minLength)
        {
            Argument.IsPositiveOrZero(minLength);

            return builder
                .Must(
                    (_, value, context) =>
                    {
                        if (value is null)
                        {
                            return true;
                        }

                        foreach (var (culture, text) in value)
                        {
                            if (text.Length < minLength)
                            {
                                context
                                    .MessageFormatter.AppendArgument("Culture", culture)
                                    .AppendArgument("MinLength", minLength)
                                    .AppendArgument("TotalLength", text.Length);

                                return false;
                            }
                        }

                        return true;
                    }
                )
                .WithErrorDescriptor(static () => FluentValidatorErrors.TranslationMinLength());
        }

        /// <summary>Validates that every culture key in the <see cref="LocalizedText"/> is in <paramref name="allowedCultures"/>.</summary>
        /// <param name="allowedCultures">The permitted BCP-47 culture tags.</param>
        /// <exception cref="ArgumentNullException"><paramref name="allowedCultures"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="allowedCultures"/> is empty or contains a malformed culture tag.</exception>
        public IRuleBuilderOptions<T, LocalizedText> AllowedCultures(params IEnumerable<string> allowedCultures)
        {
            Argument.IsNotNull(allowedCultures);

            var normalized = _NormalizeCultures(allowedCultures, nameof(allowedCultures));
            var allowedSet = new HashSet<string>(normalized, StringComparer.OrdinalIgnoreCase);
            var allowedDisplay = string.Join(", ", normalized);

            return builder
                .Must(
                    (_, value, context) =>
                    {
                        if (value is null)
                        {
                            return true;
                        }

                        foreach (var culture in value.Keys)
                        {
                            if (!allowedSet.Contains(culture))
                            {
                                context
                                    .MessageFormatter.AppendArgument("Culture", culture)
                                    .AppendArgument("AllowedCultures", allowedDisplay);

                                return false;
                            }
                        }

                        return true;
                    }
                )
                .WithErrorDescriptor(static () => FluentValidatorErrors.DisallowedCulture());
        }

        /// <summary>
        /// Validates that every culture key in the <see cref="LocalizedText"/> resolves to a real runtime culture via
        /// <see cref="CultureHelper.IsValidCultureCode"/> (rejecting synthesized unknown tags such as <c>"xx-XX"</c>).
        /// </summary>
        public IRuleBuilderOptions<T, LocalizedText> ValidCultures()
        {
            return builder
                .Must(
                    (_, value, context) =>
                    {
                        if (value is null)
                        {
                            return true;
                        }

                        foreach (var culture in value.Keys)
                        {
                            if (!CultureHelper.IsValidCultureCode(culture))
                            {
                                context.MessageFormatter.AppendArgument("Culture", culture);

                                return false;
                            }
                        }

                        return true;
                    }
                )
                .WithErrorDescriptor(static () => FluentValidatorErrors.InvalidLocalizedCulture());
        }
    }

#nullable restore

    private static string[] _NormalizeCultures(IEnumerable<string> cultures, string paramName)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();

        foreach (var culture in cultures)
        {
            var normalized = LocalizedText.NormalizeCultureKey(culture, paramName);

            if (seen.Add(normalized))
            {
                list.Add(normalized);
            }
        }

        Argument.IsNotEmpty(list, "At least one culture must be specified.", paramName);

        return [.. list];
    }
}
