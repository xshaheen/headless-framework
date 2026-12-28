// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using Headless.Checks;

namespace System;

/// <summary>Range-test extensions for any <see cref="IComparable{T}"/> value.</summary>
public static class HeadlessComparableExtensions
{
    /// <summary>
    /// Checks whether the value lies strictly between the two specified bounds (both bounds excluded).
    /// Returns <see langword="false"/> when any argument is a floating-point <c>NaN</c>.
    /// </summary>
    /// <typeparam name="T">The comparable type of the value and bounds.</typeparam>
    /// <param name="value">The value to be checked</param>
    /// <param name="minValue">Minimum (exclusive) value</param>
    /// <param name="maxValue">Maximum (exclusive) value</param>
    /// <returns>
    /// <see langword="true"/> if <paramref name="value"/> is greater than <paramref name="minValue"/> and less than
    /// <paramref name="maxValue"/>; otherwise <see langword="false"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="value"/> is <see langword="null"/>.</exception>
    public static bool ExclusiveBetween<T>(this T value, T minValue, T maxValue)
        where T : IComparable<T>
    {
        Argument.IsNotNull(value);

        if (_IsUnordered(value, minValue, maxValue))
        {
            return false;
        }

        return value.CompareTo(minValue) > 0 && value.CompareTo(maxValue) < 0;
    }

    /// <summary>
    /// Checks whether the value lies within the two specified bounds (both bounds included).
    /// Returns <see langword="false"/> when any argument is a floating-point <c>NaN</c>.
    /// </summary>
    /// <typeparam name="T">The comparable type of the value and bounds.</typeparam>
    /// <param name="value">The value to be checked</param>
    /// <param name="minValue">Minimum (inclusive) value</param>
    /// <param name="maxValue">Maximum (inclusive) value</param>
    /// <returns>
    /// <see langword="true"/> if <paramref name="value"/> is greater than or equal to <paramref name="minValue"/> and
    /// less than or equal to <paramref name="maxValue"/>; otherwise <see langword="false"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="value"/> is <see langword="null"/>.</exception>
    public static bool InclusiveBetween<T>(this T value, T minValue, T maxValue)
        where T : IComparable<T>
    {
        Argument.IsNotNull(value);

        if (_IsUnordered(value, minValue, maxValue))
        {
            return false;
        }

        return value.CompareTo(minValue) >= 0 && value.CompareTo(maxValue) <= 0;
    }

    // IComparable<T> total-orders NaN below every number, so CompareTo would treat NaN as a valid lower bound or
    // in-range value. Unordered floating-point arguments can never satisfy a range check.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool _IsUnordered<T>(T value, T minValue, T maxValue)
    {
        return value switch
        {
            double d => double.IsNaN(d)
                || (minValue is double min && double.IsNaN(min))
                || (maxValue is double max && double.IsNaN(max)),
            float f => float.IsNaN(f)
                || (minValue is float min && float.IsNaN(min))
                || (maxValue is float max && float.IsNaN(max)),
            Half h => Half.IsNaN(h)
                || (minValue is Half min && Half.IsNaN(min))
                || (maxValue is Half max && Half.IsNaN(max)),
            _ => false,
        };
    }
}
