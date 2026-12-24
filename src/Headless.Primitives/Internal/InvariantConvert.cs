// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;

namespace Headless.Primitives.Internal;

/// <summary>
/// Culture-invariant conversion between the types a loosely typed value can hold, such as a property-bag entry or a
/// cached number. Packages that do not see this assembly's internals compile this file as a link.
/// </summary>
internal static class InvariantConvert
{
    /// <summary>
    /// Converts <paramref name="value" /> as <see cref="Convert.ChangeType(object, Type, IFormatProvider)" /> does,
    /// except that a <see cref="double" /> or a <see cref="float" /> becomes the <see cref="decimal" /> its shortest
    /// round-trip text spells: <c>0.1</c>, not <c>0.1000000000000000055511151231</c>.
    /// </summary>
    [return: NotNullIfNotNull(nameof(value))]
    public static object? ChangeType(object? value, Type conversionType)
    {
        if (conversionType == typeof(decimal))
        {
            // Convert.ToDecimal keeps the exact binary value, which no caller wrote and no JSON store reads back. NaN and
            // the infinities have no digits to parse, so they stay with Convert, which throws OverflowException.
            switch (value)
            {
                case double number when double.IsFinite(number):
                    return _ToDecimal(number);

                case float number when float.IsFinite(number):
                    return _ParseText(number);
            }
        }

        return Convert.ChangeType(value, conversionType, CultureInfo.InvariantCulture);
    }

    // Each power is an exact double, so dividing by it rounds only once.
    private static ReadOnlySpan<double> PowersOfTen => [1, 10, 100, 1_000, 10_000, 100_000, 1_000_000];

    private static decimal _ToDecimal(double number)
    {
        // Text costs over ten times this search, and most numbers have only a few decimal places. No two numbers of up to
        // 15 digits share a double, so the first scale whose digits divide back to the number gives its shortest text.
        const double digitsLimit = 1e15;
        var magnitude = Math.Abs(number);

        for (var scale = 0; scale < PowersOfTen.Length; scale++)
        {
            var digits = Math.Round(magnitude * PowersOfTen[scale], MidpointRounding.ToEven);

            if (digits >= digitsLimit)
            {
                break;
            }

            if ((digits / PowersOfTen[scale]).Equals(magnitude))
            {
                var bits = (ulong)digits;

                return new decimal(
                    lo: unchecked((int)bits),
                    mid: (int)(bits >> 32),
                    hi: 0,
                    isNegative: double.IsNegative(number),
                    scale: (byte)scale
                );
            }
        }

        return _ParseText(number);
    }

    private static decimal _ParseText<T>(T number)
        where T : ISpanFormattable
    {
        // The longest text of a double is 24 characters.
        Span<char> text = stackalloc char[32];
        _ = number.TryFormat(text, out var length, format: default, CultureInfo.InvariantCulture);

        // Float allows the exponent a very large or very small number is written with.
        return decimal.Parse(text[..length], NumberStyles.Float, CultureInfo.InvariantCulture);
    }
}
