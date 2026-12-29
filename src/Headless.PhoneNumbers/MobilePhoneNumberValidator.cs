// Copyright (c) Mahmoud Shaheen. All rights reserved.

using PhoneNumbers;

namespace Headless.PhoneNumbers;

/// <summary>Validates mobile phone numbers using Google's libphonenumber.</summary>
public static class MobilePhoneNumberValidator
{
    /// <summary>Determines whether <paramref name="phoneNumber"/> is a possible mobile number for the given <paramref name="countryCode"/>.</summary>
    /// <param name="phoneNumber">The phone number to validate.</param>
    /// <param name="countryCode">The numeric country calling code used to resolve the parsing region.</param>
    /// <returns><see langword="true"/> when the number is a possible mobile number with calling code <paramref name="countryCode"/>; otherwise <see langword="false"/>. Unparseable or blank input, or a <c>+</c>-prefixed number from another calling code, returns <see langword="false"/>.</returns>
    public static bool IsValid(string phoneNumber, int countryCode)
    {
        if (string.IsNullOrWhiteSpace(phoneNumber))
        {
            return false;
        }

        var util = PhoneNumberUtil.GetInstance();

        PhoneNumber maybePhoneNumber;

        try
        {
            var region = util.GetRegionCodeForCountryCode(countryCode);
            maybePhoneNumber = util.Parse(phoneNumber, region);
        }
        catch (NumberParseException)
        {
            return false;
        }

        // A number written with a leading '+' carries its own country code and libphonenumber ignores the region,
        // so a number from another country would otherwise pass as this country's. Reject extensions because E.164
        // mobile numbers do not carry extensions.
        return !maybePhoneNumber.HasExtension
            && maybePhoneNumber.CountryCode == countryCode
            && util.IsPossibleNumberForType(maybePhoneNumber, PhoneNumberType.MOBILE);
    }

    /// <summary>Determines whether <paramref name="phoneNumber"/> is a possible mobile number for the given <paramref name="regionCode"/>.</summary>
    /// <param name="phoneNumber">The phone number to validate.</param>
    /// <param name="regionCode">The ISO 3166-1 alpha-2 region code used to parse <paramref name="phoneNumber"/>.</param>
    /// <returns><see langword="true"/> when the number is a possible mobile number with the calling code of <paramref name="regionCode"/>; otherwise <see langword="false"/>. Unparseable or blank input, extensions, or a <c>+</c>-prefixed number from another calling code return <see langword="false"/>.</returns>
    public static bool IsValid(string phoneNumber, string regionCode)
    {
        if (string.IsNullOrWhiteSpace(phoneNumber))
        {
            return false;
        }

        var util = PhoneNumberUtil.GetInstance();

        PhoneNumber maybePhoneNumber;

        try
        {
            maybePhoneNumber = util.Parse(phoneNumber, regionCode);
        }
        catch (NumberParseException)
        {
            return false;
        }

        // Compare calling codes rather than regions: regions that share a calling code (such as US and CA under +1)
        // cannot be told apart from a possible number alone, but a number from another calling code must not pass.
        return !maybePhoneNumber.HasExtension
            && maybePhoneNumber.CountryCode == util.GetCountryCodeForRegion(regionCode)
            && util.IsPossibleNumberForType(maybePhoneNumber, PhoneNumberType.MOBILE);
    }

    /// <summary>
    /// Determines whether <paramref name="internationalNumber"/> is a possible mobile number in E.164 international
    /// form and, when valid, returns its normalized <c>+&lt;countryCode&gt;&lt;nationalNumber&gt;</c> representation.
    /// </summary>
    /// <param name="internationalNumber">The international phone number, which must start with <c>+</c>.</param>
    /// <param name="normalizedNumber">When this method returns <see langword="true"/>, the normalized E.164 number; otherwise <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when the number is a possible mobile number without an extension; otherwise <see langword="false"/>. Unparseable, blank, or extension-bearing input returns <see langword="false"/>.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="internationalNumber"/> is non-blank but does not start with <c>+</c>.</exception>
    public static bool IsValid(string? internationalNumber, [NotNullWhen(true)] out string? normalizedNumber)
    {
        normalizedNumber = null;

        if (string.IsNullOrWhiteSpace(internationalNumber))
        {
            return false;
        }

        if (!internationalNumber.StartsWith('+', StringComparison.Ordinal))
        {
            throw new ArgumentException("International phone number must start with '+'", nameof(internationalNumber));
        }

        var util = PhoneNumberUtil.GetInstance();

        PhoneNumber maybePhoneNumber;

        try
        {
            maybePhoneNumber = util.Parse(internationalNumber, defaultRegion: null);
        }
        catch (NumberParseException)
        {
            return false;
        }

        if (maybePhoneNumber.HasExtension || !util.IsPossibleNumberForType(maybePhoneNumber, PhoneNumberType.MOBILE))
        {
            return false;
        }

        // E.164 keeps the leading zeros some regions dial as part of the subscriber number (Côte d'Ivoire's 07...),
        // which interpolating the ulong NationalNumber drops.
        normalizedNumber = util.Format(maybePhoneNumber, PhoneNumberFormat.E164);

        return true;
    }
}
