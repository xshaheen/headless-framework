// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Context;

namespace Headless.Primitives;

/// <summary>
/// Convenience extensions for picking a translation from <see cref="LocalizedText"/> using an explicit
/// <see cref="ICurrentLocale"/> instance.
/// </summary>
[PublicAPI]
public static class HeadlessLocalizedTextContextExtensions
{
    extension(LocalizedText text)
    {
        /// <summary>
        /// Picks a translation using the explicit <paramref name="locale"/>'s <see cref="ICurrentLocale.LocaleCulture"/>
        /// (falling back to <see cref="ICurrentLocale.Locale"/>, then <see cref="ICurrentLocale.Language"/> when
        /// invariant), walking its parent chain, then <paramref name="defaultCulture"/>, then optionally any stored
        /// translation.
        /// </summary>
        /// <param name="locale">The explicit locale service for the current scope.</param>
        /// <param name="defaultCulture">Optional fallback culture tag (for example <c>"en"</c>).</param>
        /// <param name="fallbackToAny">
        /// When <see langword="true"/> (default), falls back to the first translation in deterministic alphabetical
        /// culture-key order if neither <paramref name="locale"/> nor <paramref name="defaultCulture"/> matches.
        /// </param>
        /// <returns>The resolved translation, or <see langword="null"/> when no translation matches.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="text"/> or <paramref name="locale"/> is <see langword="null"/>.</exception>
        [Pure]
        public string? Pick(ICurrentLocale locale, string? defaultCulture = null, bool fallbackToAny = true)
        {
            Argument.IsNotNull(text);
            Argument.IsNotNull(locale);

            var cultureName = _ResolveCultureName(locale);

            if (cultureName is not null)
            {
                return text.Pick(cultureName, defaultCulture, fallbackToAny);
            }

            if (!string.IsNullOrWhiteSpace(defaultCulture))
            {
                return text.Pick(defaultCulture, defaultCulture: null, fallbackToAny: fallbackToAny);
            }

            return fallbackToAny && !text.IsEmpty ? text.Values.First() : null;
        }
    }

    private static string? _ResolveCultureName(ICurrentLocale locale)
    {
        if (!string.IsNullOrWhiteSpace(locale.LocaleCulture.Name))
        {
            return locale.LocaleCulture.Name;
        }

        if (!string.IsNullOrWhiteSpace(locale.Locale))
        {
            return locale.Locale;
        }

        // CultureInfo.InvariantCulture.TwoLetterISOLanguageName is "iv"; treat it as no locale rather than a tag.
        if (
            !string.IsNullOrWhiteSpace(locale.Language)
            && !string.Equals(locale.Language, "iv", StringComparison.OrdinalIgnoreCase)
        )
        {
            return locale.Language;
        }

        return null;
    }
}
