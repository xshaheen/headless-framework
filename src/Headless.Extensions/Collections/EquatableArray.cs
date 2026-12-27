// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;

namespace Headless.Collections;

/// <summary>An immutable, equatable array. This is equivalent to <see cref="Array"/> but with value equality support.</summary>
/// <typeparam name="T">The type of values in the array.</typeparam>
/// <remarks>
/// Initializes a new instance of the <see cref="EquatableArray{T}"/> struct. Two non-empty arrays are equal only when
/// their element comparers are equal (<see langword="null"/> means <see cref="EqualityComparer{T}.Default"/>). Any two
/// empty arrays (including <see langword="default"/> and a <see langword="null"/> backing array) are equal and have hash
/// code <c>0</c>.
/// </remarks>
/// <param name="array">The underlying array to wrap. The instance keeps a reference to it rather than copying it.</param>
/// <param name="equalityComparer">The comparer used for element equality and hashing, or <see langword="null"/> to use the default comparer for <typeparamref name="T"/>.</param>
[PublicAPI]
public readonly struct EquatableArray<T>(T[] array, IEqualityComparer<T>? equalityComparer = null)
    : IEquatable<EquatableArray<T>>,
        IEnumerable<T>
    where T : IEquatable<T>
{
    /// <summary>
    /// The underlying <typeparamref name="T"/> array.
    /// </summary>
    private readonly T[] _array = array;

    private readonly IEqualityComparer<T>? _equalityComparer = equalityComparer;

    /// <summary>Gets the number of elements in the array, or <c>0</c> if the underlying array is <see langword="null"/>.</summary>
    public int Count => _array?.Length ?? 0;

    /// <summary>Checks whether two <see cref="EquatableArray{T}"/> values are the same.</summary>
    /// <param name="left">The first <see cref="EquatableArray{T}"/> value.</param>
    /// <param name="right">The second <see cref="EquatableArray{T}"/> value.</param>
    /// <returns>Whether <paramref name="left"/> and <paramref name="right"/> are equal.</returns>
    public static bool operator ==(EquatableArray<T> left, EquatableArray<T> right)
    {
        return left.Equals(right);
    }

    /// <summary>Checks whether two <see cref="EquatableArray{T}"/> values are not the same.</summary>
    /// <param name="left">The first <see cref="EquatableArray{T}"/> value.</param>
    /// <param name="right">The second <see cref="EquatableArray{T}"/> value.</param>
    /// <returns>Whether <paramref name="left"/> and <paramref name="right"/> are not equal.</returns>
    public static bool operator !=(EquatableArray<T> left, EquatableArray<T> right)
    {
        return !left.Equals(right);
    }

    /// <inheritdoc/>
    public bool Equals(EquatableArray<T> other)
    {
        var left = AsSpan();
        var right = other.AsSpan();

        if (left.IsEmpty && right.IsEmpty)
        {
            return true;
        }

        if (left.Length != right.Length)
        {
            return false;
        }

        var leftComparer = _equalityComparer ?? EqualityComparer<T>.Default;
        var rightComparer = other._equalityComparer ?? EqualityComparer<T>.Default;

        if (!leftComparer.Equals(rightComparer))
        {
            return false;
        }

        return left.SequenceEqual(right, leftComparer);
    }

    /// <inheritdoc/>
    public override bool Equals(object? obj)
    {
        return obj is EquatableArray<T> array && Equals(array);
    }

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        if (_array is not { Length: > 0 } array)
        {
            return 0;
        }

        HashCode hashCode = default;

        foreach (var item in array)
        {
            hashCode.Add(item, _equalityComparer);
        }

        return hashCode.ToHashCode();
    }

    /// <summary>Returns a <see cref="ReadOnlySpan{T}"/> wrapping the current items.</summary>
    /// <returns>A <see cref="ReadOnlySpan{T}"/> wrapping the current items.</returns>
    public ReadOnlySpan<T> AsSpan()
    {
        return _array.AsSpan();
    }

    /// <summary>Returns the underlying wrapped array.</summary>
    /// <returns>The underlying array. This is <see langword="null"/> for a <see langword="default"/> instance that was never constructed with an array.</returns>
    public T[] AsArray()
    {
        return _array;
    }

    /// <summary>Returns an allocation-free enumerator over the underlying items (preferred by <see langword="foreach"/>).</summary>
    public ReadOnlySpan<T>.Enumerator GetEnumerator()
    {
        return AsSpan().GetEnumerator();
    }

    /// <inheritdoc/>
    IEnumerator<T> IEnumerable<T>.GetEnumerator()
    {
        return ((IEnumerable<T>)(_array ?? [])).GetEnumerator();
    }

    /// <inheritdoc/>
    IEnumerator IEnumerable.GetEnumerator()
    {
        return ((IEnumerable<T>)(_array ?? [])).GetEnumerator();
    }
}
