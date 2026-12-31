// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;

namespace Headless.Tabular.Xlsx;

/// <summary>What the readers need to know about the number format of a cell.</summary>
/// <param name="IsDate">Whether the format shows a day, month, or year.</param>
/// <param name="PaddedDigits">The digits a whole number is padded to with zeros, or 0 when it is not padded.</param>
internal readonly record struct XlsxNumberFormat(bool IsDate, int PaddedDigits)
{
    // Excel's own maximum. It also stops a forged format from making each cell huge.
    private const int _MaxCodeLength = 255;

    private static readonly SearchValues<char> _ElapsedTimeChars = SearchValues.Create("hHmMsS");

    /// <summary>Gets the ids of the built-in formats that show a date. No built-in format pads with zeros.</summary>
    public static ReadOnlySpan<int> BuiltInDateIds => [14, 15, 16, 17, 22];

    /// <summary>Returns whether <paramref name="id" /> names a built-in format, which a workbook cannot redefine.</summary>
    public static bool IsBuiltIn(int id) =>
        id is (>= 0 and <= 4) or (>= 9 and <= 11) or (>= 14 and <= 22) or 35 or (>= 37 and <= 40) or (>= 45 and <= 49);

    public static XlsxNumberFormat Parse(string code) =>
        new(
            _IsDateCode(code),
            code.Length is >= 2 and <= _MaxCodeLength && !code.AsSpan().ContainsAnyExcept('0') ? code.Length : 0
        );

    private static bool _IsDateCode(string format)
    {
        var hasMonth = false;
        var hasTime = false;

        for (var i = 0; i < format.Length; i++)
        {
            switch (format[i])
            {
                case '"':
                case '[':
                    var rest = format.AsSpan(i + 1);
                    var length = rest.IndexOf(format[i] == '"' ? '"' : ']');

                    // "[h]", "[mm]" and "[s]" are elapsed time; other brackets are colors, conditions or locales.
                    if (format[i] == '[' && length > 0 && !rest[..length].ContainsAnyExcept(_ElapsedTimeChars))
                    {
                        hasTime = true;
                    }

                    i = length < 0 ? format.Length : i + 1 + length;
                    break;
                // "\x" is a literal x, "_x" pads by the width of x, and "*x" repeats x.
                case '\\':
                case '_':
                case '*':
                    i++;
                    break;
                // The sections after the first format negative numbers, zero and text, never a date serial.
                case ';':
                    i = format.Length;
                    break;
                // Digit placeholders that no date format uses, so "#,##0 AED" stays a number.
                case '#' or '?':
                    return false;
                case 'd' or 'D' or 'y' or 'Y':
                    return true;
                case 'm' or 'M':
                    hasMonth = true;
                    break;
                case 'h' or 'H' or 's' or 'S' or ':':
                    hasTime = true;
                    break;
                default:
                    break;
            }
        }

        // "m" means minutes beside hours or seconds, and a month on its own.
        return hasMonth && !hasTime;
    }
}
