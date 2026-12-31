// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using Headless;
using Headless.FluentValidation;

namespace FluentValidation;

/// <summary>
/// FluentValidation extension rules for rejecting markup in free-text string properties.
/// </summary>
/// <remarks>
/// These rules are an input-hygiene aid, not a sanitizer or an XSS defense. Output must still be
/// encoded for the context it is rendered in; do not rely on them as the only barrier against markup
/// injection.
/// </remarks>
public static class HeadlessSafeTextValidators
{
    // NonBacktracking: a backtracking search rescans the rest of the text from every "<script" that no ">" follows.
    private static readonly Regex _OpeningScriptTag = new(
        pattern: @"<script\b[^>]*>",
        options: RegexOptions.NonBacktracking
            | RegexOptions.ExplicitCapture
            | RegexOptions.IgnoreCase
            | RegexOptions.CultureInvariant,
        matchTimeout: Regex.InfiniteMatchTimeout
    );

#nullable disable // keep the builder nullability-agnostic: binds to nullable and non-nullable properties, preserving the caller's nullability
    extension<T>(IRuleBuilder<T, string> rule)
    {
        /// <summary>
        /// Validates that the value contains no HTML <c>&lt;script&gt;</c> element or opening tag. Passes
        /// <see langword="null"/> through without failure.
        /// </summary>
        /// <returns>The rule builder options for chaining.</returns>
        public IRuleBuilderOptions<T, string> NoScripts()
        {
            return rule.Must(static value => value is null || !_OpeningScriptTag.IsMatch(value))
                .WithError(() => FluentValidatorErrors.ContainsScripts());
        }
    }
}
