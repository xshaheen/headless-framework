// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tabular.Xlsx;

/// <summary>Turns stored cell values into the text the readers return.</summary>
internal static class XlsxCellText
{
    private const long _TicksPerMillisecond = TimeSpan.TicksPerMillisecond;

    // 9999-12-31 is the last day, and the next serial number is outside the calendar.
    private const double _SerialLimit = 2_958_466;

    private static readonly DateTime _Epoch1900 = new(1899, 12, 30, 0, 0, 0, DateTimeKind.Unspecified);
    private static readonly DateTime _Epoch1904 = new(1904, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);

    /// <summary>Returns the text of a cell that is not an error, or <see langword="null" /> when it has none.</summary>
    /// <exception cref="FormatException">The stored value does not match the type of the cell.</exception>
    public static string? Read(
        XlsxWorksheetReader sheet,
        XlsxCell cell,
        XlsxWorkbook workbook,
        TabularReadOptions options
    )
    {
        var text = sheet.GetText(cell);

        return cell.Type switch
        {
            XlsxCellType.Empty => null,
            XlsxCellType.Number => _ReadNumber(text, workbook.GetFormat(cell.StyleIndex), workbook, options),
            XlsxCellType.Boolean => _ReadBoolean(text, options.UppercaseBooleans),
            XlsxCellType.Date => _ReadDate(text),
            XlsxCellType.SharedText => _EmptyToNull(
                workbook.SharedStrings.Get(int.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture))
            ),
            _ => _EmptyToNull(text.ToString()),
        };
    }

    private static string? _EmptyToNull(string text) => text.Length == 0 ? null : text;

    private static string _ReadBoolean(ReadOnlySpan<char> text, bool uppercase)
    {
        if (text.Length != 1)
        {
            throw new FormatException("A boolean cell holds more than one character.");
        }

        return text[0] == '0'
            ? uppercase
                ? "FALSE"
                : "false"
            : uppercase
                ? "TRUE"
                : "true";
    }

    private static string _ReadDate(ReadOnlySpan<char> text)
    {
        // An offset is converted to UTC, and a value without one stays unspecified.
        var date = DateTime.Parse(
            text,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.NoCurrentDateDefault
        );

        // A time without a day has no date to write.
        if (date.Year == 1)
        {
            return text.ToString();
        }

        return _RoundToMilliseconds(date.Ticks) is { } ticks
            ? _FormatDate(new DateTime(ticks, date.Kind))
            : throw new FormatException("A date cell is outside the calendar.");
    }

    // Excel stores a date as a serial number and only the cell's number format says that it is one.
    private static string _ReadNumber(
        ReadOnlySpan<char> text,
        XlsxNumberFormat format,
        XlsxWorkbook workbook,
        TabularReadOptions options
    )
    {
        var number = double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (format.IsDate && _ToDate(number, workbook.Uses1904Dates) is { } date)
        {
            return _FormatDate(date);
        }

        return options.FormatNumbers
            ? _FormatNumber(text.Trim(), number, format.PaddedDigits, options.Culture)
            : number.ToString("G", options.Culture);
    }

    // A serial outside the calendar, such as -1, or 60 (the 1900-02-29 that did not exist), is not a date.
    private static DateTime? _ToDate(double serial, bool uses1904Dates)
    {
        if (!double.IsFinite(serial) || serial < 0 || serial >= _SerialLimit)
        {
            return null;
        }

        var epoch = _Epoch1904;
        if (!uses1904Dates)
        {
            if (serial is < 1 or (>= 60 and < 61))
            {
                return null;
            }

            epoch = serial < 60 ? _Epoch1900.AddDays(1) : _Epoch1900;
        }

        var ticks = epoch.Ticks + (long)(serial * TimeSpan.TicksPerDay);

        return _RoundToMilliseconds(ticks) is { } rounded ? new DateTime(rounded, DateTimeKind.Unspecified) : null;
    }

    private static long? _RoundToMilliseconds(long ticks)
    {
        var rounded = (ticks + (_TicksPerMillisecond / 2)) / _TicksPerMillisecond * _TicksPerMillisecond;

        return rounded > DateTime.MaxValue.Ticks ? null : rounded;
    }

    // ISO-8601 whatever the read culture is: a culture with another calendar would write a different year.
    private static string _FormatDate(DateTime date) =>
        date.ToString(
            // A UTC or offset value keeps its zone marker even at midnight.
            date is { Kind: DateTimeKind.Unspecified, TimeOfDay.Ticks: 0 }
                ? "yyyy-MM-dd"
                : "O",
            CultureInfo.InvariantCulture
        );

    private static string _FormatNumber(ReadOnlySpan<char> text, double number, int paddedDigits, CultureInfo culture)
    {
        // Digits go through as text, because a binary number keeps only about 17 of them.
        var digits = text.TrimStart("+-");
        if (digits.Length > 0 && !digits.ContainsAnyExceptInRange('0', '9'))
        {
            return _FormatDigits(digits, text[0] == '-', paddedDigits, culture);
        }

        // A whole number in another form, such as 1E+20 or 5.0. Zero is refused when only the rounding made it zero.
        if (
            decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var exact)
            && exact == decimal.Truncate(exact)
            && (exact != 0 || number == 0)
        )
        {
            return _FormatWhole(exact, paddedDigits, culture);
        }

        // Excel keeps 15 significant digits. Only numbers close to zero need an exponent then.
        var rounded = number.ToString("G15", CultureInfo.InvariantCulture);
        if (
            Math.Abs(number) >= 1e-9
            && decimal.TryParse(rounded, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
        )
        {
            return value == decimal.Truncate(value)
                ? _FormatWhole(value, paddedDigits, culture)
                : value.ToString("G", culture);
        }

        return number.ToString("G15", culture);
    }

    private static string _FormatWhole(decimal value, int paddedDigits, CultureInfo culture) =>
        _FormatDigits(Math.Abs(value).ToString("F0", CultureInfo.InvariantCulture), value < 0, paddedDigits, culture);

    private static string _FormatDigits(
        ReadOnlySpan<char> digits,
        bool isNegative,
        int paddedDigits,
        CultureInfo culture
    )
    {
        var significant = digits.TrimStart('0');
        var text = (significant.IsEmpty ? "0" : significant).ToString().PadLeft(paddedDigits, '0');

        return isNegative && !significant.IsEmpty ? culture.NumberFormat.NegativeSign + text : text;
    }
}
