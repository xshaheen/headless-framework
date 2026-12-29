// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Runtime.CompilerServices;
using Headless.Checks.Internal;

namespace Headless.Checks;

// ReSharper disable PossibleMultipleEnumeration
public static partial class Argument
{
    /// <summary>Throws an <see cref="ArgumentOutOfRangeException" /> when <paramref name="argument" /> is not less than or equal to <paramref name="expected"/>.</summary>
    /// <param name="argument">The argument to check.</param>
    /// <param name="expected">The value to compare with.</param>
    /// <param name="message">A custom error message, or <see langword="null"/> to use the default error message.</param>
    /// <param name="paramName">The name of the parameter being checked. Captured automatically by the compiler.</param>
    /// <returns><paramref name="argument" /> when the argument is less than or equal to <paramref name="expected"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="argument" /> is not less than or equal to <paramref name="expected"/>.</exception>
    [DebuggerStepThrough]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T IsLessThanOrEqualTo<T>(
        T argument,
        T expected,
        string? message = null,
        [CallerArgumentExpression(nameof(argument))] string? paramName = null
    )
        where T : IComparable, IComparable<T>
    {
        if (_IsUnordered(argument, expected) || argument.CompareTo(expected) > 0)
        {
            _ThrowForIsLessThanOrEqualTo(expected, message, paramName);
        }

        return argument;
    }

    /// <summary>Throws an <see cref="ArgumentOutOfRangeException" /> when <paramref name="argument" /> is not greater than or equal to <paramref name="expected"/>.</summary>
    /// <param name="argument">The argument to check.</param>
    /// <param name="expected">The value to compare with.</param>
    /// <param name="message">A custom error message, or <see langword="null"/> to use the default error message.</param>
    /// <param name="paramName">The name of the parameter being checked. Captured automatically by the compiler.</param>
    /// <returns><paramref name="argument" /> when the argument is greater than or equal to <paramref name="expected"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="argument" /> is not greater than or equal to <paramref name="expected"/>.</exception>
    [DebuggerStepThrough]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T IsGreaterThanOrEqualTo<T>(
        T argument,
        T expected,
        string? message = null,
        [CallerArgumentExpression(nameof(argument))] string? paramName = null
    )
        where T : IComparable, IComparable<T>
    {
        if (_IsUnordered(argument, expected) || argument.CompareTo(expected) < 0)
        {
            _ThrowForIsGreaterThanOrEqualTo(expected, message, paramName);
        }

        return argument;
    }

    /// <summary>Throws an <see cref="ArgumentOutOfRangeException" /> when <paramref name="argument" /> is not less than <paramref name="expected"/>.</summary>
    /// <param name="argument">The argument to check.</param>
    /// <param name="expected">The value to compare with.</param>
    /// <param name="message">A custom error message, or <see langword="null"/> to use the default error message.</param>
    /// <param name="paramName">The name of the parameter being checked. Captured automatically by the compiler.</param>
    /// <returns><paramref name="argument" /> when the argument is less than <paramref name="expected"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="argument" /> is not less than <paramref name="expected"/>.</exception>
    [DebuggerStepThrough]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T IsLessThan<T>(
        T argument,
        T expected,
        string? message = null,
        [CallerArgumentExpression(nameof(argument))] string? paramName = null
    )
        where T : IComparable, IComparable<T>
    {
        if (_IsUnordered(argument, expected) || argument.CompareTo(expected) >= 0)
        {
            _ThrowForIsLessThan(expected, message, paramName);
        }

        return argument;
    }

    /// <summary>Throws an <see cref="ArgumentOutOfRangeException" /> when <paramref name="argument" /> is not greater than <paramref name="expected"/>.</summary>
    /// <param name="argument">The argument to check.</param>
    /// <param name="expected">The value to compare with.</param>
    /// <param name="message">A custom error message, or <see langword="null"/> to use the default error message.</param>
    /// <param name="paramName">The name of the parameter being checked. Captured automatically by the compiler.</param>
    /// <returns><paramref name="argument" /> when the argument is greater than <paramref name="expected"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="argument" /> is not greater than <paramref name="expected"/>.</exception>
    [DebuggerStepThrough]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T IsGreaterThan<T>(
        T argument,
        T expected,
        string? message = null,
        [CallerArgumentExpression(nameof(argument))] string? paramName = null
    )
        where T : IComparable, IComparable<T>
    {
        if (_IsUnordered(argument, expected) || argument.CompareTo(expected) <= 0)
        {
            _ThrowForIsGreaterThan(expected, message, paramName);
        }

        return argument;
    }

    /// <summary>
    /// Throws an <see cref="ArgumentException" /> if <paramref name="minimumValue"/> is greater than <paramref name="maximumValue"/>.
    /// </summary>
    /// <param name="minimumValue">The minimum value of the range.</param>
    /// <param name="maximumValue">The maximum value of the range.</param>
    /// <param name="message">A custom error message, or <see langword="null"/> to use the default error message.</param>
    /// <param name="minimumValueParamName">The name of the parameter for <paramref name="minimumValue"/>. Captured automatically by the compiler.</param>
    /// <param name="maximumValueParamName">The name of the parameter for <paramref name="maximumValue"/>. Captured automatically by the compiler.</param>
    /// <exception cref="ArgumentException"><paramref name="minimumValue"/> is greater than <paramref name="maximumValue"/>.</exception>
    [DebuggerStepThrough]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Range<T>(
        T minimumValue,
        T maximumValue,
        string? message = null,
        [CallerArgumentExpression(nameof(minimumValue))] string? minimumValueParamName = null,
        [CallerArgumentExpression(nameof(maximumValue))] string? maximumValueParamName = null
    )
        where T : IComparable, IComparable<T>
    {
        if (_IsUnordered(minimumValue, maximumValue) || minimumValue.CompareTo(maximumValue) > 0)
        {
            _ThrowForRange(message, minimumValueParamName, maximumValueParamName);
        }
    }

    /// <summary>
    /// Throws an <see cref="ArgumentOutOfRangeException" /> if <paramref name="argument"/>
    /// is less than <paramref name="minimumValue"/> or greater than <paramref name="maximumValue"/>.
    /// </summary>
    /// <param name="argument">The argument to check.</param>
    /// <param name="minimumValue">The minimum valid value of the range.</param>
    /// <param name="maximumValue">The maximum valid value of the range.</param>
    /// <param name="message">A custom error message, or <see langword="null"/> to use the default error message.</param>
    /// <param name="argumentParamName">The name of the parameter for <paramref name="argument"/>. Captured automatically by the compiler.</param>
    /// <param name="minimumValueParamName">The name of the parameter for <paramref name="minimumValue"/>. Captured automatically by the compiler.</param>
    /// <param name="maximumValueParamName">The name of the parameter for <paramref name="maximumValue"/>. Captured automatically by the compiler.</param>
    /// <returns><paramref name="argument" /> when the value is in range.</returns>
    /// <exception cref="ArgumentException"><paramref name="minimumValue"/> is greater than <paramref name="maximumValue"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="argument" /> is out of range.</exception>
    [DebuggerStepThrough]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T IsInclusiveBetween<T>(
        T argument,
        T minimumValue,
        T maximumValue,
        string? message = null,
        [CallerArgumentExpression(nameof(argument))] string? argumentParamName = null,
        [CallerArgumentExpression(nameof(minimumValue))] string? minimumValueParamName = null,
        [CallerArgumentExpression(nameof(maximumValue))] string? maximumValueParamName = null
    )
        where T : IComparable, IComparable<T>
    {
        Range(minimumValue, maximumValue, message: null, minimumValueParamName, maximumValueParamName);

        if (
            _IsUnordered(argument, minimumValue)
            || argument.CompareTo(minimumValue) < 0
            || argument.CompareTo(maximumValue) > 0
        )
        {
            _ThrowForIsInclusiveBetween(argument, minimumValue, maximumValue, message, argumentParamName);
        }

        return argument;
    }

    /// <summary>
    /// Throws an <see cref="ArgumentOutOfRangeException" /> if <paramref name="argument"/>
    /// is less than or equal to <paramref name="minimumValue"/> or greater than or equal to <paramref name="maximumValue"/>.
    /// </summary>
    /// <param name="argument">The argument to check.</param>
    /// <param name="minimumValue">The minimum valid value of the range.</param>
    /// <param name="maximumValue">The maximum valid value of the range.</param>
    /// <param name="message">A custom error message, or <see langword="null"/> to use the default error message.</param>
    /// <param name="argumentParamName">The name of the parameter for <paramref name="argument"/>. Captured automatically by the compiler.</param>
    /// <param name="minimumValueParamName">The name of the parameter for <paramref name="minimumValue"/>. Captured automatically by the compiler.</param>
    /// <param name="maximumValueParamName">The name of the parameter for <paramref name="maximumValue"/>. Captured automatically by the compiler.</param>
    /// <returns><paramref name="argument" /> when the value is in range.</returns>
    /// <exception cref="ArgumentException"><paramref name="minimumValue"/> is greater than <paramref name="maximumValue"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="argument" /> is out of range.</exception>
    [DebuggerStepThrough]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T IsExclusiveBetween<T>(
        T argument,
        T minimumValue,
        T maximumValue,
        string? message = null,
        [CallerArgumentExpression(nameof(argument))] string? argumentParamName = null,
        [CallerArgumentExpression(nameof(minimumValue))] string? minimumValueParamName = null,
        [CallerArgumentExpression(nameof(maximumValue))] string? maximumValueParamName = null
    )
        where T : IComparable, IComparable<T>
    {
        Range(minimumValue, maximumValue, message: null, minimumValueParamName, maximumValueParamName);

        if (
            _IsUnordered(argument, minimumValue)
            || argument.CompareTo(minimumValue) <= 0
            || argument.CompareTo(maximumValue) >= 0
        )
        {
            _ThrowForIsExclusiveBetween(argument, minimumValue, maximumValue, message, argumentParamName);
        }

        return argument;
    }

    /// <summary>
    /// Throws an <see cref="ArgumentOutOfRangeException" /> if <paramref name="argument"/>
    /// is less than or equal to <paramref name="minimumValue"/> or greater than <paramref name="maximumValue"/>.
    /// </summary>
    /// <param name="argument">The argument to check.</param>
    /// <param name="minimumValue">The minimum valid value of the range.</param>
    /// <param name="maximumValue">The maximum valid value of the range.</param>
    /// <param name="message">A custom error message, or <see langword="null"/> to use the default error message.</param>
    /// <param name="argumentParamName">The name of the parameter for <paramref name="argument"/>. Captured automatically by the compiler.</param>
    /// <param name="minimumValueParamName">The name of the parameter for <paramref name="minimumValue"/>. Captured automatically by the compiler.</param>
    /// <param name="maximumValueParamName">The name of the parameter for <paramref name="maximumValue"/>. Captured automatically by the compiler.</param>
    /// <returns><paramref name="argument" /> when the value is in range.</returns>
    /// <exception cref="ArgumentException"><paramref name="minimumValue"/> is greater than <paramref name="maximumValue"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="argument" /> is out of range.</exception>
    [DebuggerStepThrough]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T IsLeftOpenedBetween<T>(
        T argument,
        T minimumValue,
        T maximumValue,
        string? message = null,
        [CallerArgumentExpression(nameof(argument))] string? argumentParamName = null,
        [CallerArgumentExpression(nameof(minimumValue))] string? minimumValueParamName = null,
        [CallerArgumentExpression(nameof(maximumValue))] string? maximumValueParamName = null
    )
        where T : IComparable, IComparable<T>
    {
        Range(minimumValue, maximumValue, message: null, minimumValueParamName, maximumValueParamName);

        if (
            _IsUnordered(argument, minimumValue)
            || argument.CompareTo(minimumValue) <= 0
            || argument.CompareTo(maximumValue) > 0
        )
        {
            _ThrowForIsLeftOpenedBetween(argument, minimumValue, maximumValue, message, argumentParamName);
        }

        return argument;
    }

    /// <summary>
    /// Throws an <see cref="ArgumentOutOfRangeException" /> if <paramref name="argument"/>
    /// is less than <paramref name="minimumValue"/> or greater than or equal to <paramref name="maximumValue"/>.
    /// </summary>
    /// <param name="argument">The argument to check.</param>
    /// <param name="minimumValue">The minimum valid value of the range.</param>
    /// <param name="maximumValue">The maximum valid value of the range.</param>
    /// <param name="message">A custom error message, or <see langword="null"/> to use the default error message.</param>
    /// <param name="argumentParamName">The name of the parameter for <paramref name="argument"/>. Captured automatically by the compiler.</param>
    /// <param name="minimumValueParamName">The name of the parameter for <paramref name="minimumValue"/>. Captured automatically by the compiler.</param>
    /// <param name="maximumValueParamName">The name of the parameter for <paramref name="maximumValue"/>. Captured automatically by the compiler.</param>
    /// <returns><paramref name="argument" /> when the value is in range.</returns>
    /// <exception cref="ArgumentException"><paramref name="minimumValue"/> is greater than <paramref name="maximumValue"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="argument" /> is out of range.</exception>
    [DebuggerStepThrough]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T IsRightOpenedBetween<T>(
        T argument,
        T minimumValue,
        T maximumValue,
        string? message = null,
        [CallerArgumentExpression(nameof(argument))] string? argumentParamName = null,
        [CallerArgumentExpression(nameof(minimumValue))] string? minimumValueParamName = null,
        [CallerArgumentExpression(nameof(maximumValue))] string? maximumValueParamName = null
    )
        where T : IComparable, IComparable<T>
    {
        Range(minimumValue, maximumValue, message: null, minimumValueParamName, maximumValueParamName);

        if (
            _IsUnordered(argument, minimumValue)
            || argument.CompareTo(minimumValue) < 0
            || argument.CompareTo(maximumValue) >= 0
        )
        {
            _ThrowForIsRightOpenedBetween(argument, minimumValue, maximumValue, message, argumentParamName);
        }

        return argument;
    }

    /// <summary>
    /// Throws an <see cref="ArgumentOutOfRangeException" /> if any <paramref name="argument"/>'s item is less than
    /// <paramref name="minimumValue"/> or greater than <paramref name="maximumValue"/>.
    /// </summary>
    /// <param name="argument">The argument to check.</param>
    /// <param name="minimumValue">The minimum valid value of the range.</param>
    /// <param name="maximumValue">The maximum valid value of the range.</param>
    /// <param name="message">A custom error message, or <see langword="null"/> to use the default error message.</param>
    /// <param name="argumentParamName">The name of the parameter for <paramref name="argument"/>. Captured automatically by the compiler.</param>
    /// <param name="minimumValueParamName">The name of the parameter for <paramref name="minimumValue"/>. Captured automatically by the compiler.</param>
    /// <param name="maximumValueParamName">The name of the parameter for <paramref name="maximumValue"/>. Captured automatically by the compiler.</param>
    /// <returns><paramref name="argument" /> when every item is within range.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="argument"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="minimumValue"/> is greater than <paramref name="maximumValue"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Any item in <paramref name="argument" /> is out of range.</exception>
    [DebuggerStepThrough]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static IEnumerable<T> HaveAllItemsInRange<T>(
        IEnumerable<T> argument,
        T minimumValue,
        T maximumValue,
        string? message = null,
        [CallerArgumentExpression(nameof(argument))] string? argumentParamName = null,
        [CallerArgumentExpression(nameof(minimumValue))] string? minimumValueParamName = null,
        [CallerArgumentExpression(nameof(maximumValue))] string? maximumValueParamName = null
    )
        where T : IComparable, IComparable<T>
    {
        IsNotNull(argument, message, argumentParamName);
        Range(minimumValue, maximumValue, message: null, minimumValueParamName, maximumValueParamName);

        if (
            argument.Any(x =>
                _IsUnordered(x, minimumValue) || x.CompareTo(minimumValue) < 0 || x.CompareTo(maximumValue) > 0
            )
        )
        {
            _ThrowForHaveAllItemsInRange(minimumValue, maximumValue, message, argumentParamName);
        }

        return argument;
    }

    [DoesNotReturn]
    private static void _ThrowForIsLessThanOrEqualTo<T>(T expected, string? message, string? paramName)
    {
        throw new ArgumentOutOfRangeException(
            paramName,
            message
                ?? $"The argument {paramName.ToAssertString()} must be less than or equal to {expected.ToInvariantString()}."
        );
    }

    [DoesNotReturn]
    private static void _ThrowForIsGreaterThanOrEqualTo<T>(T expected, string? message, string? paramName)
    {
        throw new ArgumentOutOfRangeException(
            paramName,
            message
                ?? $"The argument {paramName.ToAssertString()} must be greater than or equal to {expected.ToInvariantString()}."
        );
    }

    [DoesNotReturn]
    private static void _ThrowForIsLessThan<T>(T expected, string? message, string? paramName)
    {
        throw new ArgumentOutOfRangeException(
            paramName,
            message ?? $"The argument {paramName.ToAssertString()} must be less than {expected.ToInvariantString()}."
        );
    }

    [DoesNotReturn]
    private static void _ThrowForIsGreaterThan<T>(T expected, string? message, string? paramName)
    {
        throw new ArgumentOutOfRangeException(
            paramName,
            message ?? $"The argument {paramName.ToAssertString()} must be greater than {expected.ToInvariantString()}."
        );
    }

    [DoesNotReturn]
    private static void _ThrowForRange(string? message, string? minimumValueParamName, string? maximumValueParamName)
    {
        throw new ArgumentException(
            message
                ?? $"The argument {minimumValueParamName.ToAssertString()} should be less or equal than {maximumValueParamName.ToAssertString()}.",
            minimumValueParamName
        );
    }

    [DoesNotReturn]
    private static void _ThrowForIsInclusiveBetween<T>(
        T argument,
        T minimumValue,
        T maximumValue,
        string? message,
        string? argumentParamName
    )
    {
        throw new ArgumentOutOfRangeException(
            argumentParamName,
            message
                ?? $"The argument {argumentParamName} = {argument.ToInvariantString()} must be between {minimumValue.ToInvariantString()} and {maximumValue.ToInvariantString()} inclusively ({minimumValue.ToInvariantString()}, {maximumValue.ToInvariantString()})."
        );
    }

    [DoesNotReturn]
    private static void _ThrowForIsExclusiveBetween<T>(
        T argument,
        T minimumValue,
        T maximumValue,
        string? message,
        string? argumentParamName
    )
    {
        throw new ArgumentOutOfRangeException(
            argumentParamName,
            message
                ?? $"The argument {argumentParamName} = {argument.ToInvariantString()} must be between {minimumValue.ToInvariantString()} and {maximumValue.ToInvariantString()} exclusively ({minimumValue.ToInvariantString()}, {maximumValue.ToInvariantString()})."
        );
    }

    [DoesNotReturn]
    private static void _ThrowForIsLeftOpenedBetween<T>(
        T argument,
        T minimumValue,
        T maximumValue,
        string? message,
        string? argumentParamName
    )
    {
        throw new ArgumentOutOfRangeException(
            argumentParamName,
            message
                ?? $"The argument {argumentParamName} = {argument.ToInvariantString()} must be between {minimumValue.ToInvariantString()} and {maximumValue.ToInvariantString()} ({minimumValue.ToInvariantString()}, {maximumValue.ToInvariantString()}]."
        );
    }

    [DoesNotReturn]
    private static void _ThrowForIsRightOpenedBetween<T>(
        T argument,
        T minimumValue,
        T maximumValue,
        string? message,
        string? argumentParamName
    )
    {
        throw new ArgumentOutOfRangeException(
            argumentParamName,
            message
                ?? $"The argument {argumentParamName} = {argument.ToInvariantString()} must be between {minimumValue.ToInvariantString()} and {maximumValue.ToInvariantString()} [{minimumValue.ToInvariantString()}, {maximumValue.ToInvariantString()})."
        );
    }

    [DoesNotReturn]
    private static void _ThrowForHaveAllItemsInRange<T>(
        T minimumValue,
        T maximumValue,
        string? message,
        string? argumentParamName
    )
    {
        throw new ArgumentOutOfRangeException(
            argumentParamName,
            message
                ?? $"The argument {argumentParamName.ToAssertString()} had out of range item(s). (Range [{minimumValue.ToInvariantString()}, {maximumValue.ToInvariantString()}])"
        );
    }

    // IComparable orders NaN below every number, so NaN would pass the "less than" guards while failing the
    // "greater than" ones. A comparison with NaN has no answer, so every comparison guard refuses it.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool _IsUnordered<T>(T argument, T expected)
    {
        return argument switch
        {
            double d => double.IsNaN(d) || (expected is double e && double.IsNaN(e)),
            float f => float.IsNaN(f) || (expected is float e && float.IsNaN(e)),
            Half h => Half.IsNaN(h) || (expected is Half e && Half.IsNaN(e)),
            _ => false,
        };
    }
}
