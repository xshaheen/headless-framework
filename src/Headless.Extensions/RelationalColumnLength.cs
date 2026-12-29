// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless;

/// <summary>Refuses a text value that does not fit its column, and names the option that sizes the column.</summary>
/// <remarks>
/// A database refuses such a value too, but its message names a column or only a type, never the option to raise. Inside
/// a caller's transaction on PostgreSQL, the refusal also ends that transaction.
/// </remarks>
public static class RelationalColumnLength
{
    /// <summary>Throws when <paramref name="value" /> cannot fit a column of <paramref name="maxLength" /> characters.</summary>
    /// <param name="value">The value to write. The message gives its length and never its text.</param>
    /// <param name="maxLength">The length of the column.</param>
    /// <param name="option">The option that sets the length, such as <c>PermissionsStorageOptions.PermissionGrantsProviderKeyMaxLength</c>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="value" /> or <paramref name="option" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxLength" /> is not positive.</exception>
    /// <exception cref="ArgumentException">The value has more characters than the column holds, or <paramref name="option" /> is blank.</exception>
    public static void EnsureFits(string value, int maxLength, string option)
    {
        Argument.IsNotNull(value);
        Argument.IsPositive(maxLength);
        Argument.IsNotNullOrWhiteSpace(option);

        // SQL Server counts UTF-16 units, as Length does, and PostgreSQL counts code points. A value that fits only by
        // the second count is the database's to accept or refuse.
        if (value.Length > maxLength && _CountCodePoints(value) > maxLength)
        {
            _Throw(value, maxLength, option);
        }
    }

    private static int _CountCodePoints(string value)
    {
        var count = 0;

        foreach (var _ in value.EnumerateRunes())
        {
            count++;
        }

        return count;
    }

    [DoesNotReturn]
    private static void _Throw(string value, int maxLength, string option)
    {
        throw new ArgumentException(
            string.Create(
                CultureInfo.InvariantCulture,
                $"A key of {value.Length} characters does not fit its column, which holds {maxLength}. Raise `{option}`, and widen the column in a database that already has the table."
            ),
            nameof(value)
        );
    }
}
