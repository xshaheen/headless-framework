// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using Headless.Checks.Internal;

namespace Headless.Checks;

public static partial class Argument
{
    /// <summary>
    /// Throws an <see cref="ArgumentException" /> if <paramref name="value"/> is not within <paramref name="delta"/> of
    /// <paramref name="target"/> (that is, <c>|value - target| &gt; delta</c>).
    /// </summary>
    /// <typeparam name="T">A numeric type.</typeparam>
    /// <param name="value">The argument to check.</param>
    /// <param name="target">The value to compare against.</param>
    /// <param name="delta">The maximum allowed (inclusive) absolute distance between <paramref name="value"/> and <paramref name="target"/>. Should be non-negative.</param>
    /// <param name="message">A custom error message, or <see langword="null"/> to use the default error message.</param>
    /// <param name="paramName">The name of the parameter being checked. Captured automatically by the compiler.</param>
    /// <returns><paramref name="value" /> when it is within <paramref name="delta"/> of <paramref name="target"/>.</returns>
    /// <remarks>
    /// Use this for floating-point comparisons instead of <see cref="IsEqualTo{T}(T,T,string?,string?)"/> to avoid exact-equality
    /// pitfalls. Non-finite values (<see cref="double.NaN"/>, infinities) are treated as not close. Integer operands whose
    /// true distance exceeds the signed range of <typeparamref name="T"/> are also treated as not close (the wrapped distance
    /// is rejected), so there are no false positives at the extremes.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="value" /> is not within <paramref name="delta"/> of <paramref name="target"/>.</exception>
    [DebuggerStepThrough]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T IsCloseTo<T>(
        T value,
        T target,
        T delta,
        string? message = null,
        [CallerArgumentExpression(nameof(value))] string? paramName = null
    )
        where T : INumber<T>
    {
        return _IsWithinDelta(value, target, delta)
            ? value
            : _ThrowNotCloseTo(value, target, delta, message, paramName);
    }

    /// <summary>
    /// Throws an <see cref="ArgumentException" /> if <paramref name="value"/> is within <paramref name="delta"/> of
    /// <paramref name="target"/> (that is, <c>|value - target| &lt;= delta</c>).
    /// </summary>
    /// <typeparam name="T">A numeric type.</typeparam>
    /// <param name="value">The argument to check.</param>
    /// <param name="target">The value to compare against.</param>
    /// <param name="delta">The (inclusive) absolute distance considered "close". Should be non-negative.</param>
    /// <param name="message">A custom error message, or <see langword="null"/> to use the default error message.</param>
    /// <param name="paramName">The name of the parameter being checked. Captured automatically by the compiler.</param>
    /// <returns><paramref name="value" /> when it is not within <paramref name="delta"/> of <paramref name="target"/>.</returns>
    /// <remarks>Non-finite values (<see cref="double.NaN"/>, infinities) are treated as not close, so they pass this check.</remarks>
    /// <exception cref="ArgumentException"><paramref name="value" /> is within <paramref name="delta"/> of <paramref name="target"/>.</exception>
    [DebuggerStepThrough]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T IsNotCloseTo<T>(
        T value,
        T target,
        T delta,
        string? message = null,
        [CallerArgumentExpression(nameof(value))] string? paramName = null
    )
        where T : INumber<T>
    {
        return _IsWithinDelta(value, target, delta) ? _ThrowCloseTo(value, target, delta, message, paramName) : value;
    }

    /// <summary>
    /// Throws an <see cref="ArgumentException" /> if <paramref name="value"/> is not within <paramref name="delta"/> of
    /// <paramref name="target"/>. The unsigned <paramref name="delta"/> can express the full <see cref="int"/> distance range
    /// (up to <see cref="uint.MaxValue"/>) and is overflow-safe across the whole operand range.
    /// </summary>
    /// <param name="value">The argument to check.</param>
    /// <param name="target">The value to compare against.</param>
    /// <param name="delta">The maximum allowed (inclusive) absolute distance between <paramref name="value"/> and <paramref name="target"/>.</param>
    /// <param name="message">A custom error message, or <see langword="null"/> to use the default error message.</param>
    /// <param name="paramName">The name of the parameter being checked. Captured automatically by the compiler.</param>
    /// <returns><paramref name="value" /> when it is within <paramref name="delta"/> of <paramref name="target"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="value" /> is not within <paramref name="delta"/> of <paramref name="target"/>.</exception>
    [DebuggerStepThrough]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int IsCloseTo(
        int value,
        int target,
        uint delta,
        string? message = null,
        [CallerArgumentExpression(nameof(value))] string? paramName = null
    )
    {
        var difference = value >= target ? (uint)(value - target) : (uint)(target - value);

        if (difference > delta)
        {
            _ThrowNotCloseToBoxed(value, target, delta, message, paramName);
        }

        return value;
    }

    /// <inheritdoc cref="IsCloseTo(int,int,uint,string?,string?)"/>
    [DebuggerStepThrough]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long IsCloseTo(
        long value,
        long target,
        ulong delta,
        string? message = null,
        [CallerArgumentExpression(nameof(value))] string? paramName = null
    )
    {
        var difference = value >= target ? (ulong)(value - target) : (ulong)(target - value);

        if (difference > delta)
        {
            _ThrowNotCloseToBoxed(value, target, delta, message, paramName);
        }

        return value;
    }

    /// <inheritdoc cref="IsCloseTo(int,int,uint,string?,string?)"/>
    [DebuggerStepThrough]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static nint IsCloseTo(
        nint value,
        nint target,
        nuint delta,
        string? message = null,
        [CallerArgumentExpression(nameof(value))] string? paramName = null
    )
    {
        var difference = value >= target ? (nuint)(value - target) : (nuint)(target - value);

        if (difference > delta)
        {
            _ThrowNotCloseToBoxed(value, target, delta, message, paramName);
        }

        return value;
    }

    /// <summary>
    /// Throws an <see cref="ArgumentException" /> if <paramref name="value"/> is within <paramref name="delta"/> of
    /// <paramref name="target"/>. The unsigned <paramref name="delta"/> can express the full <see cref="int"/> distance range
    /// (up to <see cref="uint.MaxValue"/>) and is overflow-safe across the whole operand range.
    /// </summary>
    /// <param name="value">The argument to check.</param>
    /// <param name="target">The value to compare against.</param>
    /// <param name="delta">The (inclusive) absolute distance considered "close".</param>
    /// <param name="message">A custom error message, or <see langword="null"/> to use the default error message.</param>
    /// <param name="paramName">The name of the parameter being checked. Captured automatically by the compiler.</param>
    /// <returns><paramref name="value" /> when it is not within <paramref name="delta"/> of <paramref name="target"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="value" /> is within <paramref name="delta"/> of <paramref name="target"/>.</exception>
    [DebuggerStepThrough]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int IsNotCloseTo(
        int value,
        int target,
        uint delta,
        string? message = null,
        [CallerArgumentExpression(nameof(value))] string? paramName = null
    )
    {
        var difference = value >= target ? (uint)(value - target) : (uint)(target - value);

        if (difference <= delta)
        {
            _ThrowCloseToBoxed(value, target, delta, message, paramName);
        }

        return value;
    }

    /// <inheritdoc cref="IsNotCloseTo(int,int,uint,string?,string?)"/>
    [DebuggerStepThrough]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long IsNotCloseTo(
        long value,
        long target,
        ulong delta,
        string? message = null,
        [CallerArgumentExpression(nameof(value))] string? paramName = null
    )
    {
        var difference = value >= target ? (ulong)(value - target) : (ulong)(target - value);

        if (difference <= delta)
        {
            _ThrowCloseToBoxed(value, target, delta, message, paramName);
        }

        return value;
    }

    /// <inheritdoc cref="IsNotCloseTo(int,int,uint,string?,string?)"/>
    [DebuggerStepThrough]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static nint IsNotCloseTo(
        nint value,
        nint target,
        nuint delta,
        string? message = null,
        [CallerArgumentExpression(nameof(value))] string? paramName = null
    )
    {
        var difference = value >= target ? (nuint)(value - target) : (nuint)(target - value);

        if (difference <= delta)
        {
            _ThrowCloseToBoxed(value, target, delta, message, paramName);
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool _IsWithinDelta<T>(T value, T target, T delta)
        where T : INumber<T>
    {
        // Non-finite values (NaN, infinities) are never close, even with an infinite delta; a negative or NaN delta matches nothing.
        if (!T.IsFinite(value) || !T.IsFinite(target) || T.IsNaN(delta) || delta < T.Zero)
        {
            return false;
        }

        if (typeof(T) == typeof(decimal))
        {
            var decValue = Unsafe.As<T, decimal>(ref value);
            var decTarget = Unsafe.As<T, decimal>(ref target);
            var decDelta = Unsafe.As<T, decimal>(ref delta);
            var (lo, hi) = decValue <= decTarget ? (decValue, decTarget) : (decTarget, decValue);

            // Same-sign subtraction fits in decimal; opposite signs (lo < 0 <= hi) rewrite as hi - delta <= lo,
            // which stays within [decimal.MinValue, decimal.MaxValue] for all hi >= 0 and delta >= 0.
            return hi < 0m || lo >= 0m ? hi - lo <= decDelta : hi - decDelta <= lo;
        }

        var difference = value >= target ? value - target : target - value;

        // A negative result means the true distance overflowed T's signed range (for example int.MaxValue vs int.MinValue),
        // so the operands are far apart; reject it instead of treating the wrapped value as a small distance.
        return difference >= T.Zero && difference <= delta;
    }

    [DoesNotReturn]
    private static T _ThrowNotCloseTo<T>(T value, T target, T delta, string? message, string? paramName)
        where T : INumber<T>
    {
        throw new ArgumentException(
            message
                ?? $"The argument {paramName.ToAssertString()} = {value.ToInvariantString()} must be within {delta.ToInvariantString()} of {target.ToInvariantString()}.",
            paramName
        );
    }

    [DoesNotReturn]
    private static T _ThrowCloseTo<T>(T value, T target, T delta, string? message, string? paramName)
        where T : INumber<T>
    {
        throw new ArgumentException(
            message
                ?? $"The argument {paramName.ToAssertString()} = {value.ToInvariantString()} must not be within {delta.ToInvariantString()} of {target.ToInvariantString()}.",
            paramName
        );
    }

    [DoesNotReturn]
    private static void _ThrowNotCloseToBoxed(
        object value,
        object target,
        object delta,
        string? message,
        string? paramName
    )
    {
        throw new ArgumentException(
            message
                ?? $"The argument {paramName.ToAssertString()} = {value.ToInvariantString()} must be within {delta.ToInvariantString()} of {target.ToInvariantString()}.",
            paramName
        );
    }

    [DoesNotReturn]
    private static void _ThrowCloseToBoxed(
        object value,
        object target,
        object delta,
        string? message,
        string? paramName
    )
    {
        throw new ArgumentException(
            message
                ?? $"The argument {paramName.ToAssertString()} = {value.ToInvariantString()} must not be within {delta.ToInvariantString()} of {target.ToInvariantString()}.",
            paramName
        );
    }
}
