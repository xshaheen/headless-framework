// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs.SourceGenerator.Validation;

internal static class CronValidator
{
    // Format with seconds (6 parts only): seconds, minutes, hours, day, month, day-of-week
    private static readonly int[] _MinValues = [0, 0, 0, 1, 1, 0];
    private static readonly int[] _MaxValues = [59, 59, 23, 31, 12, 6];

    // The scheduler parses with NCrontab, which takes any leading part of an English month or day name in any case:
    // "JAN", "January", "Thurs", even "M". A part two names share resolves to the earlier one ("MA" is March), so the
    // order is the calendar's. A name's value is its field's minimum plus its index.
    private static readonly string[] _MonthNames =
    [
        "JANUARY",
        "FEBRUARY",
        "MARCH",
        "APRIL",
        "MAY",
        "JUNE",
        "JULY",
        "AUGUST",
        "SEPTEMBER",
        "OCTOBER",
        "NOVEMBER",
        "DECEMBER",
    ];

    private static readonly string[] _DayNames =
    [
        "SUNDAY",
        "MONDAY",
        "TUESDAY",
        "WEDNESDAY",
        "THURSDAY",
        "FRIDAY",
        "SATURDAY",
    ];

    private static readonly string[]?[] _Names = [null, null, null, null, _MonthNames, _DayNames];

    // Performance constants
    private const int _RequiredPartsCount = 6;

    public static bool IsValidCronExpression(string expression)
    {
        if (string.IsNullOrEmpty(expression))
        {
            return false;
        }

        // Use Span for efficient string splitting without allocations
        var expressionSpan = expression.AsSpan();
        var parts = new string[_RequiredPartsCount];
        var partCount = _SplitIntoSpan(expressionSpan, parts);

        // Only support 6-part cron expressions with seconds
        if (partCount != _RequiredPartsCount)
        {
            return false;
        }

        // Validate each part with corresponding min/max values
        ReadOnlySpan<int> minSpan = _MinValues;
        ReadOnlySpan<int> maxSpan = _MaxValues;

        for (var i = 0; i < _RequiredPartsCount; i++)
        {
            if (!_ValidatePart(parts[i], minSpan[i], maxSpan[i], _Names[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Efficiently splits a ReadOnlySpan into parts without allocating intermediate arrays.
    /// </summary>
    private static int _SplitIntoSpan(ReadOnlySpan<char> input, Span<string> output)
    {
        var partIndex = 0;
        var start = 0;

        for (var i = 0; i < input.Length; i++)
        {
            if (input[i] == ' ')
            {
                if (i > start) // Avoid empty parts
                {
                    if (partIndex < output.Length)
                    {
                        output[partIndex] = input.Slice(start, i - start).ToString();
                    }

                    partIndex++;
                }

                start = i + 1;
            }
        }

        // Add the last part if there's remaining content
        if (start < input.Length)
        {
            if (partIndex < output.Length)
            {
                output[partIndex] = input.Slice(start).ToString();
            }

            partIndex++;
        }

        return partIndex;
    }

    private static bool _ValidatePart(string part, int min, int max, string[]? names)
    {
        // Fast path for wildcard
        if (part.Length == 1 && part[0] == '*')
        {
            return true; // wildcard
        }

        var span = part.AsSpan();
        var values = new HashSet<int>();
        var i = 0;

        while (i < span.Length)
        {
            int num1;
            var num2 = -1;
            var step = 1;

            var isWildcard = false;

            // first value or '*'
            if (span[i] == '*')
            {
                isWildcard = true;
                num1 = min;
                num2 = max;
                i++;
            }
            else
            {
                num1 = _ReadValue(span, ref i, min, names);
                if (num1 == -1)
                {
                    return false; // Invalid number or name
                }
            }

            // optional range "-" (not valid after '*')
            if (!isWildcard && i < span.Length && span[i] == '-')
            {
                i++;
                num2 = _ReadValue(span, ref i, min, names);
                if (num2 == -1)
                {
                    return false; // Invalid number or name
                }
            }

            // optional step "/", always a number
            if (i < span.Length && span[i] == '/')
            {
                i++;
                if (i < span.Length && span[i] >= '0' && span[i] <= '9')
                {
                    step = _ReadNumber(span, ref i);
                    if (step == -1)
                    {
                        return false; // Invalid number
                    }
                }
                else
                {
                    return false;
                }
            }

            if (num2 == -1)
            {
                num2 = num1;
            }

            // validate bounds
            if (num1 < min || num2 > max || num1 > num2 || step < 1 || step > max)
            {
                return false;
            }

            // collect values
            for (var v = num1; v <= num2; v += step)
            {
                values.Add(v);
            }

            // An item ends the part or is followed by a comma and another item. Anything else, such as "MON1", "5*",
            // or a trailing comma, is a token the scheduler refuses.
            if (i < span.Length)
            {
                if (span[i] != ',' || i == span.Length - 1)
                {
                    return false;
                }

                i++;
            }
        }

        return values.Count > 0;
    }

    /// <summary>
    /// Reads a number, or a month or day name when the field has names, and returns its value or -1 when the token is
    /// neither.
    /// </summary>
    private static int _ReadValue(ReadOnlySpan<char> span, ref int index, int min, string[]? names)
    {
        if (index >= span.Length)
        {
            return -1;
        }

        if (span[index] is >= '0' and <= '9')
        {
            return _ReadNumber(span, ref index);
        }

        if (names is null)
        {
            return -1;
        }

        var start = index;

        while (index < span.Length && _IsAsciiLetter(span[index]))
        {
            index++;
        }

        var token = span.Slice(start, index - start);

        if (token.IsEmpty)
        {
            return -1;
        }

        for (var n = 0; n < names.Length; n++)
        {
            if (_IsLeadingPartIgnoringCase(token, names[n]))
            {
                return min + n;
            }
        }

        return -1;
    }

    private static bool _IsAsciiLetter(char c) => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z');

    // The token holds ASCII letters only and the names are upper case, so clearing the lower-case bit compares them
    // without a culture.
    private static bool _IsLeadingPartIgnoringCase(ReadOnlySpan<char> token, string name)
    {
        if (token.Length > name.Length)
        {
            return false;
        }

        for (var k = 0; k < token.Length; k++)
        {
            if ((char)(token[k] & ~0x20) != name[k])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Efficiently reads a number from a ReadOnlySpan with bounds checking.
    /// Optimized to avoid char.IsDigit() calls by using direct ASCII range checks.
    /// </summary>
    private static int _ReadNumber(ReadOnlySpan<char> span, ref int index)
    {
        var num = 0;
        var startIndex = index;

        // Use direct ASCII range check instead of char.IsDigit() for better performance
        while (index < span.Length && span[index] >= '0' && span[index] <= '9')
        {
            var digit = span[index] - '0';

            // Overflow protection for cron values (max expected is 59)
            if (num > (int.MaxValue - digit) / 10)
            {
                break;
            }

            num = (num * 10) + digit;
            index++;
        }

        // Return -1 if no digits were read (invalid number)
        return index > startIndex ? num : -1;
    }
}
