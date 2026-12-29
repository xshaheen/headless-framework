// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Text;

/// <summary>
/// Normalizes user names, emails, and phone numbers into a canonical form suitable for case-insensitive lookups
/// and uniqueness checks (for example as normalized index keys).
/// </summary>
public static class LookupNormalizer
{
    /// <summary>
    /// Normalizes a user name by removing invisible formatting marks
    /// (<see cref="HeadlessStringExtensions.RemoveInvisibleFormattingMarks"/>), trimming whitespace, applying Unicode
    /// normalization, and uppercasing it using the invariant culture.
    /// </summary>
    /// <param name="name">The user name to normalize.</param>
    /// <returns>
    /// The normalized user name, <see cref="string.Empty"/> when <paramref name="name"/> holds only whitespace and
    /// invisible marks, or <see langword="null"/> when <paramref name="name"/> is <see langword="null"/>.
    /// </returns>
    [return: NotNullIfNotNull(nameof(name))]
    public static string? NormalizeUserName(string? name)
    {
        return name?.RemoveInvisibleFormattingMarks().Trim().Normalize().ToUpperInvariant();
    }

    /// <summary>
    /// Normalizes an email address using the same rules as <see cref="NormalizeUserName"/> (remove invisible marks,
    /// trim, Unicode normalize, uppercase invariant).
    /// </summary>
    /// <param name="email">The email address to normalize.</param>
    /// <returns>
    /// The normalized email, <see cref="string.Empty"/> when <paramref name="email"/> holds only whitespace and
    /// invisible marks, or <see langword="null"/> when <paramref name="email"/> is <see langword="null"/>.
    /// </returns>
    [return: NotNullIfNotNull(nameof(email))]
    public static string? NormalizeEmail(string? email)
    {
        return NormalizeUserName(email);
    }

    /// <summary>
    /// Normalizes a phone number by removing invisible formatting marks
    /// (<see cref="HeadlessStringExtensions.RemoveInvisibleFormattingMarks"/>), trimming whitespace, removing spaces,
    /// and converting digits to their invariant (ASCII) form. Every digit is kept: dropping a national trunk prefix
    /// needs the number's region, so parse it with <c>Headless.PhoneNumbers</c> first.
    /// </summary>
    /// <param name="number">The phone number to normalize.</param>
    /// <returns>
    /// The normalized phone number, <see cref="string.Empty"/> when <paramref name="number"/> holds only whitespace
    /// and invisible marks, or <see langword="null"/> when <paramref name="number"/> is <see langword="null"/>.
    /// </returns>
    [return: NotNullIfNotNull(nameof(number))]
    public static string? NormalizePhoneNumber(string? number)
    {
        return number?.RemoveInvisibleFormattingMarks().Trim().RemoveCharacter(' ').ToInvariantDigits();
    }
}
