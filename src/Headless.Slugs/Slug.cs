// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Slugs;

/// <summary>Entry point for URL-slug generation.</summary>
public static class Slug
{
    // The parameterless overload used to construct default options per call; the default is immutable by
    // shape, so one shared instance serves every caller that does not customize.
    private static readonly SlugOptions _DefaultOptions = new();

    /// <summary>
    /// Converts <paramref name="text"/> to a URL-friendly slug using the supplied options.
    /// </summary>
    /// <param name="text">The source text to slugify. Returns <see langword="null"/> when <see langword="null"/>.</param>
    /// <param name="options">
    /// Slug generation options. When <see langword="null"/>, a default <see cref="SlugOptions"/> instance is used
    /// (lower-case, hyphen separator, 80-character limit, Latin + Arabic allowed ranges).
    /// </param>
    /// <returns>
    /// The slugified string in Unicode NFC form, or <see langword="null"/> when <paramref name="text"/> is
    /// <see langword="null"/>.
    /// </returns>
    /// <remarks>
    /// The method normalizes the input to NFD before processing so that diacritic marks can be stripped as
    /// non-spacing marks. Replacement pairs in <see cref="SlugOptions.Replacements"/> are applied next, before
    /// any character is filtered (for example, <c>&amp;</c> becomes <c> and </c>); their keys are stored in NFD,
    /// so a composed key such as <c>ä</c> matches composed and decomposed input alike. Characters outside
    /// <see cref="SlugOptions.AllowedRanges"/> are collapsed to a single separator. The result is truncated
    /// to at most <see cref="SlugOptions.MaximumLength"/> UTF-16 code units, one fewer when the cut would split a
    /// surrogate pair, and trailing separators are removed unless
    /// <see cref="SlugOptions.CanEndWithSeparator"/> is <see langword="true"/>.
    /// </remarks>
    [return: NotNullIfNotNull(nameof(text))]
    public static string? Create(string? text, SlugOptions? options = null)
    {
        if (text is null)
        {
            return null;
        }

        options ??= _DefaultOptions;

        // IsNormalized and Normalize throw on a lone surrogate, and a slug has no use for one, so drop it first.
        text = _RemoveLoneSurrogates(text);

        // Normalizing to NFD lets diacritic marks be stripped as non-spacing marks below. Skip the allocation
        // when the input is already NFD (the common ASCII case) — IsNormalized is much cheaper than Normalize.
        if (!text.IsNormalized(NormalizationForm.FormD))
        {
            text = text.Normalize(NormalizationForm.FormD);
        }

        var replaced = false;

        foreach (var (value, replacement) in options.Replacements)
        {
            // string.Replace allocates a new string even when the token is absent; most inputs contain none
            // of the replacement tokens, so guard the (cheaper) Contains scan first.
            if (text.Contains(value, StringComparison.Ordinal))
            {
                text = text.Replace(value, replacement, StringComparison.Ordinal);
                replaced = true;
            }
        }

        if (replaced)
        {
            text = _RemoveLoneSurrogates(text);
        }

        var textLength = options.MaximumLength > 0 ? Math.Min(text.Length, options.MaximumLength) : text.Length;
        var sb = new StringBuilder(textLength);
        var hasPreviousDash = false;
        var span = text.AsSpan();
        var index = 0;
        var skipCombiningDotAt = -1;

        while (index < span.Length)
        {
            var currentIndex = index;
            _ = Rune.DecodeFromUtf16(span[index..], out var rune, out var charsConsumed);
            index += charsConsumed;

            if (currentIndex == skipCombiningDotAt)
            {
                skipCombiningDotAt = -1;

                continue;
            }

            if (options.IsAllowed(rune))
            {
                // NFD splits 'İ' (U+0130) into 'I' + combining dot above (U+0307). In Turkic cultures lowercasing
                // the bare 'I' would produce dotless 'ı'; restore U+0130 and consume that U+0307 so empty
                // AllowedRanges does not emit a duplicate combining dot.
                var runeToTransform = rune;

                if (
                    options.CasingTransformation == CasingTransformation.ToLowerCase
                    && options.Culture is not null
                    && rune.Value == 'I'
                    && Rune.ToLower(rune, options.Culture) != new Rune('i')
                    && _TryFindFollowingCombiningDotAbove(span, index, out var dotIndex)
                )
                {
                    runeToTransform = new Rune('\u0130');
                    skipCombiningDotAt = dotIndex;
                }

                var transformed = options.CasingTransformation switch
                {
                    CasingTransformation.ToLowerCase => options.Culture is null
                        ? Rune.ToLowerInvariant(runeToTransform)
                        : Rune.ToLower(runeToTransform, options.Culture),
                    CasingTransformation.ToUpperCase => options.Culture is null
                        ? Rune.ToUpperInvariant(runeToTransform)
                        : Rune.ToUpper(runeToTransform, options.Culture),
                    _ => runeToTransform,
                };
                sb.Append(transformed);
                hasPreviousDash = false;
            }
            // GetUnicodeCategory is only needed for disallowed runes, so compute it lazily here (not per rune).
            else if (
                CharUnicodeInfo.GetUnicodeCategory(rune.Value) != UnicodeCategory.NonSpacingMark
                && options.Separator is not null
                && !_EndsWith(sb, options.Separator)
            )
            {
                if (!hasPreviousDash && sb.Length > 0)
                {
                    sb.Append(options.Separator);
                    hasPreviousDash = true;
                }
            }
        }

        text = sb.ToString();

        if (options.MaximumLength > 0 && text.Length > options.MaximumLength)
        {
            // Cut on a rune boundary: a lone high surrogate is invalid UTF-16, and IsNormalized below throws on it.
            var cut = char.IsHighSurrogate(text[options.MaximumLength - 1])
                ? options.MaximumLength - 1
                : options.MaximumLength;

            text = text[..cut];
        }

        if (options is { CanEndWithSeparator: false, Separator: not null })
        {
            while (text.EndsWith(options.Separator, StringComparison.Ordinal))
            {
                text = text[..^options.Separator.Length];
            }
        }

        // A custom Separator may contain a lone surrogate; drop any before IsNormalized/Normalize.
        text = _RemoveLoneSurrogates(text);

        // Skip the final NFC allocation when the result is already NFC (the common case once disallowed
        // characters have been collapsed); IsNormalized short-circuits to the identical result.
        return text.IsNormalized(NormalizationForm.FormC) ? text : text.Normalize(NormalizationForm.FormC);
    }

    private static bool _TryFindFollowingCombiningDotAbove(ReadOnlySpan<char> span, int start, out int dotIndex)
    {
        var i = start;

        while (i < span.Length)
        {
            var runeStart = i;
            _ = Rune.DecodeFromUtf16(span[i..], out var next, out var consumed);
            i += consumed;

            if (next.Value == '\u0307')
            {
                dotIndex = runeStart;

                return true;
            }

            if (CharUnicodeInfo.GetUnicodeCategory(next.Value) != UnicodeCategory.NonSpacingMark)
            {
                break;
            }
        }

        dotIndex = -1;

        return false;
    }

    private static bool _EndsWith(StringBuilder stringBuilder, string suffix)
    {
        if (stringBuilder.Length < suffix.Length)
        {
            return false;
        }

        for (var index = 0; index < suffix.Length; index++)
        {
            if (stringBuilder[stringBuilder.Length - 1 - index] != suffix[suffix.Length - 1 - index])
            {
                return false;
            }
        }

        return true;
    }

    private static string _RemoveLoneSurrogates(string text)
    {
        var span = text.AsSpan();
        var firstLone = _IndexOfLoneSurrogate(span, 0);

        if (firstLone < 0)
        {
            return text;
        }

        var builder = new StringBuilder(text.Length);
        var start = 0;

        while (firstLone >= 0)
        {
            builder.Append(span[start..firstLone]);
            start = firstLone + 1;
            firstLone = _IndexOfLoneSurrogate(span, start);
        }

        builder.Append(span[start..]);

        return builder.ToString();
    }

    private static int _IndexOfLoneSurrogate(ReadOnlySpan<char> span, int start)
    {
        for (var i = start; i < span.Length; i++)
        {
            var c = span[i];

            if (char.IsHighSurrogate(c) && i + 1 < span.Length && char.IsLowSurrogate(span[i + 1]))
            {
                i++;
                continue;
            }

            if (char.IsSurrogate(c))
            {
                return i;
            }
        }

        return -1;
    }
}
