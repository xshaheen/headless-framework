// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.EntityFramework;

/// <summary>
/// Equality for loosely typed values stored inside a JSON column (a <c>StoredFile.Metadata</c> entry or an
/// <c>ExtraProperties</c> value): two values are equal when the column would store the same JSON for them.
/// </summary>
/// <remarks>
/// Values of the same simple CLR type compare by value without serializing, which is the common case on every
/// change-detection pass. A value read back from the column often has a different CLR type than the one the
/// application assigned (a stored <see cref="int"/> reads back as <see cref="long"/>, an object as
/// <see cref="JsonElement"/>), so differing types, and anything that is not a simple value, fall back to comparing
/// the serialized JSON, as the JSON comparer does. The options are those of the property's converter.
/// </remarks>
internal static class HeadlessJsonValueEquality
{
    public static bool AreEqual(object? left, object? right, JsonSerializerOptions options)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        if (left is JsonElement leftElement && right is JsonElement rightElement)
        {
            return JsonElement.DeepEquals(leftElement, rightElement);
        }

        if (left.GetType() == right.GetType() && _IsSimple(left))
        {
            return _SimpleEquals(left, right);
        }

        return string.Equals(
            JsonSerializer.Serialize(left, options),
            JsonSerializer.Serialize(right, options),
            StringComparison.Ordinal
        );
    }

    public static bool AreEqual(
        Dictionary<string, object?>? left,
        Dictionary<string, object?>? right,
        JsonSerializerOptions options
    )
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is null || right is null || left.Count != right.Count)
        {
            return false;
        }

        if (_IsOrdinalComparer(right.Comparer))
        {
            return _AreEqualAgainstOrdinalLookup(left, right, options);
        }

        if (_IsOrdinalComparer(left.Comparer))
        {
            return _AreEqualAgainstOrdinalLookup(right, left, options);
        }

        // Neither dictionary compares keys ordinally, so build an ordinal lookup to match stored JSON keys.
        var rightOrdinal = new Dictionary<string, object?>(right.Count, StringComparer.Ordinal);

        foreach (var (key, value) in right)
        {
            if (!rightOrdinal.TryAdd(key, value))
            {
                return false;
            }
        }

        return _AreEqualAgainstOrdinalLookup(left, rightOrdinal, options);
    }

    private static bool _IsOrdinalComparer(IEqualityComparer<string> comparer)
    {
#pragma warning disable MA0024 // False positive: checking whether a caller's dictionary uses the default ordinal comparer
        return ReferenceEquals(comparer, StringComparer.Ordinal)
            || ReferenceEquals(comparer, EqualityComparer<string>.Default);
#pragma warning restore MA0024
    }

    private static bool _AreEqualAgainstOrdinalLookup(
        Dictionary<string, object?> source,
        Dictionary<string, object?> ordinalLookup,
        JsonSerializerOptions options
    )
    {
        foreach (var (key, value) in source)
        {
            if (!ordinalLookup.TryGetValue(key, out var other) || !AreEqual(value, other, options))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Order-independent hash of the keys only: values that are equal across CLR types hash differently, so hashing
    /// them would break the equality contract.
    /// </summary>
    public static int GetHashCode(Dictionary<string, object?>? dictionary)
    {
        if (dictionary is null)
        {
            return 0;
        }

        var hash = dictionary.Count;

        foreach (var key in dictionary.Keys)
        {
            hash ^= StringComparer.Ordinal.GetHashCode(key);
        }

        return hash;
    }

    /// <summary>
    /// A copy whose later comparison detects an in-place edit of the original: simple values are immutable and kept,
    /// anything else is copied through a JSON round trip.
    /// </summary>
    public static object? Snapshot(object? value, JsonSerializerOptions options)
    {
        return value is null or JsonElement || _IsSimple(value)
            ? value
            : JsonSerializer.Deserialize<object>(JsonSerializer.Serialize(value, options), options);
    }

    // Equality must match the stored JSON, which keeps a DateTimeOffset's offset, a DateTime's kind, a decimal's scale
    // (1.0 and 1.00), and the sign of a floating-point zero (0 and -0). Their Equals ignores each of these, so such a
    // change alone would go unsaved.
    private static bool _SimpleEquals(object left, object right)
    {
        return left switch
        {
            DateTimeOffset offset => offset.EqualsExact((DateTimeOffset)right),
            DateTime date => date.Ticks == ((DateTime)right).Ticks && date.Kind == ((DateTime)right).Kind,
            decimal number => number == (decimal)right
                && number.Scale == ((decimal)right).Scale
                && decimal.IsNegative(number) == decimal.IsNegative((decimal)right),
            double number => number.Equals((double)right)
                && double.IsNegative(number) == double.IsNegative((double)right),
            float number => number.Equals((float)right) && float.IsNegative(number) == float.IsNegative((float)right),
            _ => left.Equals(right),
        };
    }

    private static bool _IsSimple(object value)
    {
        return value
            is string
                or bool
                or char
                or byte
                or sbyte
                or short
                or ushort
                or int
                or uint
                or long
                or ulong
                or float
                or double
                or decimal
                or DateTime
                or DateTimeOffset
                or DateOnly
                or TimeOnly
                or TimeSpan
                or Guid
                or Enum;
    }
}
