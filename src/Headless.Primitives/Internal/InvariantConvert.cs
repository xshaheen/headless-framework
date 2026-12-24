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
                    return _ParseDecimal(number.ToString(CultureInfo.InvariantCulture));

                case float number when float.IsFinite(number):
                    return _ParseDecimal(number.ToString(CultureInfo.InvariantCulture));
            }
        }

        return Convert.ChangeType(value, conversionType, CultureInfo.InvariantCulture);
    }

    private static decimal _ParseDecimal(string text)
    {
        // Float allows the exponent a very large or very small number is written with.
        return decimal.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
    }
}
