// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Primitives;

/// <summary>
/// Helpers for Unicode bidirectional (bidi) isolation so left-to-right tokens such as dates, negative amounts, phone
/// numbers, and hyphenated codes do not reverse when embedded inside right-to-left (Arabic, Hebrew) prose.
/// </summary>
[PublicAPI]
public static class BidiText
{
    /// <summary>Left-to-Right Isolate (<c>U+2066</c>, LRI).</summary>
    public const char LtrIsolate = '\u2066';

    /// <summary>Right-to-Left Isolate (<c>U+2067</c>, RLI).</summary>
    public const char RtlIsolate = '\u2067';

    /// <summary>First Strong Isolate (<c>U+2068</c>, FSI).</summary>
    public const char FirstStrongIsolate = '\u2068';

    /// <summary>Pop Directional Isolate (<c>U+2069</c>, PDI).</summary>
    public const char PopDirectionalIsolate = '\u2069';

    /// <summary>Arabic Letter Mark (<c>U+061C</c>, ALM).</summary>
    public const char ArabicLetterMark = '\u061C';

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="culture"/> (or <see cref="CultureInfo.CurrentUICulture"/>)
    /// writes right to left.
    /// </summary>
    [Pure]
    public static bool IsRightToLeft(CultureInfo? culture = null) =>
        (culture ?? CultureInfo.CurrentUICulture).TextInfo.IsRightToLeft;

    /// <summary>
    /// Wraps <paramref name="value"/> in Unicode LTR isolate marks (<c>U+2066</c>..<c>U+2069</c>).
    /// Empty strings are returned unchanged.
    /// </summary>
    [Pure]
    public static string IsolateLtr(string value)
    {
        Argument.IsNotNull(value);

        return value.Length == 0 ? value : string.Concat(LtrIsolate, value, PopDirectionalIsolate);
    }

    /// <summary>
    /// Wraps <paramref name="value"/> in Unicode LTR isolate marks when <paramref name="uiCulture"/>
    /// (or <see cref="CultureInfo.CurrentUICulture"/>) is right-to-left; otherwise returns <paramref name="value"/>
    /// unchanged.
    /// </summary>
    [Pure]
    public static string IsolateLtrIfRtl(string value, CultureInfo? uiCulture = null)
    {
        Argument.IsNotNull(value);

        if (value.Length == 0 || !IsRightToLeft(uiCulture))
        {
            return value;
        }

        return string.Concat(LtrIsolate, value, PopDirectionalIsolate);
    }

    /// <summary>
    /// Formats <paramref name="value"/> using <paramref name="formatCulture"/> (or <see cref="CultureInfo.CurrentCulture"/>)
    /// and wraps the result in Unicode LTR isolate marks when <paramref name="uiCulture"/>
    /// (or <see cref="CultureInfo.CurrentUICulture"/>) is right-to-left.
    /// </summary>
    [Pure]
    public static string IsolateLtrIfRtl<T>(T value, CultureInfo? uiCulture = null, CultureInfo? formatCulture = null)
    {
        var formatted = string.Create(formatCulture ?? CultureInfo.CurrentCulture, $"{value}");

        return IsolateLtrIfRtl(formatted, uiCulture);
    }

    /// <summary>
    /// Wraps <paramref name="value"/> in Unicode RTL isolate marks (<c>U+2067</c>..<c>U+2069</c>).
    /// Empty strings are returned unchanged.
    /// </summary>
    [Pure]
    public static string IsolateRtl(string value)
    {
        Argument.IsNotNull(value);

        return value.Length == 0 ? value : string.Concat(RtlIsolate, value, PopDirectionalIsolate);
    }

    /// <summary>
    /// Wraps <paramref name="value"/> in Unicode First-Strong Isolate marks (<c>U+2068</c>..<c>U+2069</c>).
    /// Empty strings are returned unchanged.
    /// </summary>
    [Pure]
    public static string IsolateAuto(string value)
    {
        Argument.IsNotNull(value);

        return value.Length == 0 ? value : string.Concat(FirstStrongIsolate, value, PopDirectionalIsolate);
    }
}
