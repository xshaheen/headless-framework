// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.InteropServices;
using Headless.Checks;

namespace Headless.Tabular;

/// <summary>
/// Allocation-light typed cell value passed to <see cref="ITabularWriter" /> so numeric, date, boolean, and text cells
/// preserve their native Excel types and number formats without boxing.
/// </summary>
[PublicAPI]
[StructLayout(LayoutKind.Auto)]
public readonly record struct TabularCellValue
{
    private TabularCellValue(
        TabularCellKind kind,
        string? text = null,
        long int64 = 0,
        decimal @decimal = 0m,
        double @double = 0d,
        bool boolean = false,
        DateOnly dateOnly = default,
        DateTime dateTime = default,
        DateTimeOffset dateTimeOffset = default
    )
    {
        Kind = kind;
        TextValue = text;
        IntegerValue = int64;
        DecimalValue = @decimal;
        DoubleValue = @double;
        BooleanValue = boolean;
        DateOnlyValue = dateOnly;
        DateTimeValue = dateTime;
        DateTimeOffsetValue = dateTimeOffset;
    }

    /// <summary>Gets the empty / null cell value.</summary>
    public static TabularCellValue Empty => default;

    /// <summary>Gets the kind of value carried by this cell.</summary>
    public TabularCellKind Kind { get; }

    /// <summary>Gets whether the cell is empty.</summary>
    public bool IsEmpty => Kind == TabularCellKind.Null;

    /// <summary>
    /// Gets the text value when <see cref="Kind" /> is <see cref="TabularCellKind.Text" />, or the canonical formula
    /// expression (without a leading <c>'='</c>) when <see cref="Kind" /> is <see cref="TabularCellKind.Formula" />.
    /// </summary>
    public string? TextValue { get; }

    /// <summary>
    /// Gets the canonical Excel formula expression (without a leading <c>'='</c>) when <see cref="Kind" /> is
    /// <see cref="TabularCellKind.Formula" />, or <see langword="null" /> for non-formula cells.
    /// </summary>
    public string? FormulaValue => Kind == TabularCellKind.Formula ? TextValue : null;

    /// <summary>Gets the integer value when <see cref="Kind" /> is <see cref="TabularCellKind.Integer" />.</summary>
    public long IntegerValue { get; }

    /// <summary>Gets the decimal value when <see cref="Kind" /> is <see cref="TabularCellKind.Decimal" />.</summary>
    public decimal DecimalValue { get; }

    /// <summary>Gets the double value when <see cref="Kind" /> is <see cref="TabularCellKind.Double" />.</summary>
    public double DoubleValue { get; }

    /// <summary>Gets the boolean value when <see cref="Kind" /> is <see cref="TabularCellKind.Boolean" />.</summary>
    public bool BooleanValue { get; }

    /// <summary>Gets the date value when <see cref="Kind" /> is <see cref="TabularCellKind.DateOnly" />.</summary>
    public DateOnly DateOnlyValue { get; }

    /// <summary>Gets the date-time value when <see cref="Kind" /> is <see cref="TabularCellKind.DateTime" />.</summary>
    public DateTime DateTimeValue { get; }

    /// <summary>Gets the date-time-offset value when <see cref="Kind" /> is <see cref="TabularCellKind.DateTimeOffset" />.</summary>
    public DateTimeOffset DateTimeOffsetValue { get; }

    /// <summary>Creates a text cell, or <see cref="Empty" /> when <paramref name="value" /> is <see langword="null" />.</summary>
    public static TabularCellValue FromText(string? value) =>
        value is null ? Empty : new TabularCellValue(TabularCellKind.Text, text: value);

    /// <summary>Creates an integer cell.</summary>
    public static TabularCellValue FromInteger(long value) => new(TabularCellKind.Integer, int64: value);

    /// <summary>Creates a decimal cell.</summary>
    public static TabularCellValue FromDecimal(decimal value) => new(TabularCellKind.Decimal, @decimal: value);

    /// <summary>Creates a double cell.</summary>
    public static TabularCellValue FromDouble(double value) => new(TabularCellKind.Double, @double: value);

    /// <summary>Creates a boolean cell.</summary>
    public static TabularCellValue FromBoolean(bool value) => new(TabularCellKind.Boolean, boolean: value);

    /// <summary>Creates a <see cref="DateOnly" /> cell.</summary>
    public static TabularCellValue FromDate(DateOnly value) => new(TabularCellKind.DateOnly, dateOnly: value);

    /// <summary>Creates a <see cref="DateTime" /> cell.</summary>
    public static TabularCellValue FromDateTime(DateTime value) => new(TabularCellKind.DateTime, dateTime: value);

    /// <summary>Creates a <see cref="DateTimeOffset" /> cell.</summary>
    public static TabularCellValue FromDateTimeOffset(DateTimeOffset value) =>
        new(TabularCellKind.DateTimeOffset, dateTimeOffset: value);

    /// <summary>
    /// Creates an explicit Excel formula cell (for deliberate calculated columns in <c>.xlsx</c> templates). A leading
    /// <c>'='</c> is stripped automatically because OOXML <c>&lt;f&gt;</c> stores expressions without it. Plain
    /// <see cref="FromText" /> cells still never emit <c>&lt;f&gt;</c> elements and never prefix <c>'\''</c>.
    /// </summary>
    public static TabularCellValue Formula(string expression)
    {
        Argument.IsNotNullOrWhiteSpace(expression);
        var normalized = expression.Trim();
        if (normalized.StartsWith('=', StringComparison.Ordinal))
        {
            normalized = normalized[1..].TrimStart();
        }

        if (normalized.Length == 0)
        {
            throw new ArgumentException("Formula expression must not be empty.", nameof(expression));
        }

        return new(TabularCellKind.Formula, text: normalized);
    }

    public static TabularCellValue ToTabularCellValue(string? value) => FromText(value);

    public static TabularCellValue ToTabularCellValue(int value) => FromInteger(value);

    public static TabularCellValue ToTabularCellValue(int? value) => value.HasValue ? FromInteger(value.Value) : Empty;

    public static TabularCellValue ToTabularCellValue(long value) => FromInteger(value);

    public static TabularCellValue ToTabularCellValue(long? value) => value.HasValue ? FromInteger(value.Value) : Empty;

    public static TabularCellValue ToTabularCellValue(decimal value) => FromDecimal(value);

    public static TabularCellValue ToTabularCellValue(decimal? value) =>
        value.HasValue ? FromDecimal(value.Value) : Empty;

    public static TabularCellValue ToTabularCellValue(double value) => FromDouble(value);

    public static TabularCellValue ToTabularCellValue(double? value) =>
        value.HasValue ? FromDouble(value.Value) : Empty;

    public static TabularCellValue ToTabularCellValue(bool value) => FromBoolean(value);

    public static TabularCellValue ToTabularCellValue(bool? value) => value.HasValue ? FromBoolean(value.Value) : Empty;

    public static TabularCellValue ToTabularCellValue(DateOnly value) => FromDate(value);

    public static TabularCellValue ToTabularCellValue(DateOnly? value) =>
        value.HasValue ? FromDate(value.Value) : Empty;

    public static TabularCellValue ToTabularCellValue(DateTime value) => FromDateTime(value);

    public static TabularCellValue ToTabularCellValue(DateTime? value) =>
        value.HasValue ? FromDateTime(value.Value) : Empty;

    public static TabularCellValue ToTabularCellValue(DateTimeOffset value) => FromDateTimeOffset(value);

    public static TabularCellValue ToTabularCellValue(DateTimeOffset? value) =>
        value.HasValue ? FromDateTimeOffset(value.Value) : Empty;

    public static implicit operator TabularCellValue(string? value) => ToTabularCellValue(value);

    public static implicit operator TabularCellValue(int value) => ToTabularCellValue(value);

    public static implicit operator TabularCellValue(int? value) => ToTabularCellValue(value);

    public static implicit operator TabularCellValue(long value) => ToTabularCellValue(value);

    public static implicit operator TabularCellValue(long? value) => ToTabularCellValue(value);

    public static implicit operator TabularCellValue(decimal value) => ToTabularCellValue(value);

    public static implicit operator TabularCellValue(decimal? value) => ToTabularCellValue(value);

    public static implicit operator TabularCellValue(double value) => ToTabularCellValue(value);

    public static implicit operator TabularCellValue(double? value) => ToTabularCellValue(value);

    public static implicit operator TabularCellValue(bool value) => ToTabularCellValue(value);

    public static implicit operator TabularCellValue(bool? value) => ToTabularCellValue(value);

    public static implicit operator TabularCellValue(DateOnly value) => ToTabularCellValue(value);

    public static implicit operator TabularCellValue(DateOnly? value) => ToTabularCellValue(value);

    public static implicit operator TabularCellValue(DateTime value) => ToTabularCellValue(value);

    public static implicit operator TabularCellValue(DateTime? value) => ToTabularCellValue(value);

    public static implicit operator TabularCellValue(DateTimeOffset value) => ToTabularCellValue(value);

    public static implicit operator TabularCellValue(DateTimeOffset? value) => ToTabularCellValue(value);
}

/// <summary>Value kind stored in a <see cref="TabularCellValue" />.</summary>
#pragma warning disable CA1720 // Fix would make it worse: enum members intentionally name the exact .NET numeric cell kinds they represent.
[PublicAPI]
public enum TabularCellKind
{
    /// <summary>An empty / null cell.</summary>
    Null = 0,

    /// <summary>A plain text string (never written as a formula in <c>.xlsx</c>).</summary>
    Text = 1,

    /// <summary>A 64-bit signed integer.</summary>
    Integer = 2,

    /// <summary>A high-precision decimal number.</summary>
    Decimal = 3,

    /// <summary>A double-precision floating-point number.</summary>
    Double = 4,

    /// <summary>A boolean value.</summary>
    Boolean = 5,

    /// <summary>A calendar date without time of day.</summary>
    DateOnly = 6,

    /// <summary>A date and time value.</summary>
    DateTime = 7,

    /// <summary>A UTC-convertible date and time offset.</summary>
    DateTimeOffset = 8,

    /// <summary>An explicit opt-in Excel formula expression (never produced by <see cref="TabularCellValue.FromText" />).</summary>
    Formula = 9,
}
#pragma warning restore CA1720
