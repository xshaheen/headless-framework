// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.PhoneNumbers;
using Headless.Primitives;

namespace Tests;

public sealed class PhoneNumberExtensionsTests
{
    [Fact]
    public void should_return_correct_format_when_normalize()
    {
        // given
        const int countryCode = 20;
        const string number = "1018541323";

        // when
        var normalized = PhoneNumber.Normalize(countryCode, number);

        // then
        normalized.Should().Be("+201018541323");
    }

    [Fact]
    public void should_return_valid_region_when_get_region_codes()
    {
        // given
        var phoneNumber = new PhoneNumber(20, "1018541323");

        // when
        var result = phoneNumber.GetRegionCodes();

        // then
        result.Should().Be("EG");
    }

    [Theory]
    [InlineData(20, "1018541323", "+201018541323")]
    [InlineData(20, "01018541323", "+201018541323")]
    [InlineData(20, "010 18541 323", "+201018541323")]
    public void should_return_correct_format_when_normalize_single_string(int code, string number, string expected)
    {
        // when
        var normalized = PhoneNumber.Normalize(code, number);

        // then
        normalized.Should().Be(expected);
    }

    [Fact]
    public void should_return_valid_phone_number_when_from_international_format()
    {
        // given
        const string internationalNumber = "+20 101-854-1323";

        // when
        var phoneNumber = PhoneNumber.FromInternationalFormat(internationalNumber);

        // then
        phoneNumber.Should().NotBeNull();
        phoneNumber.CountryCode.Should().Be(20);
        phoneNumber.Number.Should().Be("1018541323");
    }

    [Theory]
    [InlineData("+39 06 1234 5678", 39, "0612345678", "+39 06 1234 5678")] // Italy: the leading 0 is part of the number
    [InlineData("+225 01 23 45 67 89", 225, "0123456789", "+225 01 23 45 6789")] // Côte d'Ivoire
    public void should_keep_the_leading_zero_when_from_international_format_and_the_region_dials_it(
        string internationalNumber,
        int countryCode,
        string nationalNumber,
        string internationalFormat
    )
    {
        // when
        var phoneNumber = PhoneNumber.FromInternationalFormat(internationalNumber);

        // then: the number round-trips instead of becoming a different subscriber without its leading zero
        phoneNumber.CountryCode.Should().Be(countryCode);
        phoneNumber.Number.Should().Be(nationalNumber);
        phoneNumber.GetInternationalFormat().Should().Be(internationalFormat);
    }

    [Fact]
    public void should_return_null_for_invalid_number_when_get_international_and_national_format()
    {
        // given - a digits-only value that is not a valid national number for calling code +1
        var phoneNumber = new PhoneNumber(1, "1");

        // when
        var resultGetInternationalFormat = phoneNumber.GetInternationalFormat();
        var resultGetNationalFormat = phoneNumber.GetNationalFormat();

        // then
        resultGetInternationalFormat.Should().BeNull();
        resultGetNationalFormat.Should().BeNull();
    }

    [Fact]
    public void should_work_as_expected_when_get_international_format()
    {
        var phoneNumber = new PhoneNumber(20, "01018541323");

        var result = phoneNumber.GetInternationalFormat();

        result.Should().Be("+20 10 18541323");
    }

    [Fact]
    public void should_work_as_expected_when_get_national_format()
    {
        var phoneNumber = new PhoneNumber(20, "1018541323");

        var result = phoneNumber.GetNationalFormat();

        result.Should().Be("010 18541323");
    }

    [Theory]
    [InlineData(1, "5555555555", "(555) 555-5555")] // US
    [InlineData(44, "2079460958", "020 7946 0958")] // UK
    [InlineData(20, "1001234567", "010 01234567")] // Egypt
    public void should_get_national_format(int countryCode, string number, string expectedNational)
    {
        // given
        var phoneNumber = new PhoneNumber(countryCode, number);

        // when
        var result = phoneNumber.GetNationalFormat();

        // then
        result.Should().Be(expectedNational);
    }

    [Theory]
    [InlineData(1, "5555555555", "+1 555-555-5555")] // US
    [InlineData(44, "2079460958", "+44 20 7946 0958")] // UK
    [InlineData(20, "1001234567", "+20 10 01234567")] // Egypt
    public void should_get_international_format(int countryCode, string number, string expectedInternational)
    {
        // given
        var phoneNumber = new PhoneNumber(countryCode, number);

        // when
        var result = phoneNumber.GetInternationalFormat();

        // then
        result.Should().Be(expectedInternational);
    }

    [Theory]
    [InlineData(1, "2025551234", "US")] // US - DC area code (valid)
    [InlineData(44, "2079460958", "GB")] // UK
    [InlineData(20, "1001234567", "EG")] // Egypt
    public void should_get_region_codes(int countryCode, string number, string expectedRegion)
    {
        // given
        var phoneNumber = new PhoneNumber(countryCode, number);

        // when
        var result = phoneNumber.GetRegionCodes();

        // then
        result.Should().Be(expectedRegion);
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("123")]
    [InlineData("+999999999999999")]
    public void should_return_null_for_invalid_phone_number(string invalidNumber)
    {
        // when
        var internationalResult = PhoneNumber.GetInternationalFormat(invalidNumber);
        var nationalResult = PhoneNumber.GetNationalFormat(invalidNumber);

        // then
        internationalResult.Should().BeNull();
        nationalResult.Should().BeNull();
    }

    [Theory]
    [InlineData(1, "2025551234", "+1202-555-1234")] // US - formatted by libphonenumber
    [InlineData(44, "2079460958", "+442079460958")] // UK
    [InlineData(20, "1001234567", "+201001234567")] // Egypt
    public void should_normalize_phone_number(int countryCode, string number, string expectedNormalized)
    {
        // given
        var phoneNumber = new PhoneNumber(countryCode, number);

        // when
        var result = phoneNumber.Normalize();

        // then
        result.Should().Be(expectedNormalized);
    }

    [Theory]
    [InlineData("+201200000100")]
    [InlineData("+201012345670")]
    public void should_keep_the_trailing_zero_when_normalize_international_number(string internationalNumber)
    {
        // when
        var result = PhoneNumber.NormalizeInternationalNumber(internationalNumber);

        // then: one digit fewer is a different subscriber
        result.Should().Be(internationalNumber);
    }

    [Theory]
    [InlineData(20, "1200000100", "+201200000100")]
    [InlineData(20, "1012345670", "+201012345670")]
    public void should_keep_the_trailing_zero_when_normalize(int countryCode, string number, string expected)
    {
        // when
        var fromInstance = new PhoneNumber(countryCode, number).Normalize();
        var fromParts = PhoneNumber.Normalize(countryCode, number);

        // then
        fromInstance.Should().Be(expected);
        fromParts.Should().Be(expected);
    }

    [Theory]
    [InlineData("+20 01200000100", "+201200000100")]
    [InlineData("+2001012345670", "+201012345670")]
    public void should_drop_only_the_national_trunk_zero_when_normalize_international_number(
        string internationalNumber,
        string expected
    )
    {
        // when
        var result = PhoneNumber.NormalizeInternationalNumber(internationalNumber);

        // then: Egypt's trunk prefix goes, every digit of the significant number stays
        result.Should().Be(expected);
    }

    [Fact]
    public void should_drop_only_the_national_trunk_zero_when_normalize_from_parts()
    {
        // when
        var result = PhoneNumber.Normalize(20, "01200000100");

        // then
        result.Should().Be("+201200000100");
    }

    [Fact]
    public void should_convert_to_utils_phone_number()
    {
        // given
        var phoneNumber = new PhoneNumber(1, "5555555555");

        // when
        var utilsPhoneNumber = phoneNumber.ToUtilsPhoneNumber();

        // then
        utilsPhoneNumber.Should().NotBeNull();
        utilsPhoneNumber.CountryCode.Should().Be(1);
        utilsPhoneNumber.NationalNumber.Should().Be(5555555555);
    }

    [Theory]
    [InlineData("+1-555-555-5555", 1, "5555555555")] // US
    [InlineData("+44 20 7946 0958", 44, "2079460958")] // UK
    [InlineData("+20 100 123 4567", 20, "1001234567")] // Egypt
    public void should_create_from_international_format(
        string internationalNumber,
        int expectedCountryCode,
        string expectedNumber
    )
    {
        // when
        var phoneNumber = PhoneNumber.FromInternationalFormat(internationalNumber);

        // then
        phoneNumber.Should().NotBeNull();
        phoneNumber!.CountryCode.Should().Be(expectedCountryCode);
        phoneNumber.Number.Should().Be(expectedNumber);
    }

    [Fact]
    public void should_return_null_when_input_is_null()
    {
        // when
        var fromInternational = PhoneNumber.FromInternationalFormat(null);
        var fromPhoneNumber = PhoneNumber.FromPhoneNumber(null);
        var getNationalFormat = PhoneNumber.GetNationalFormat(null);
        var getInternationalFormat = PhoneNumber.GetInternationalFormat(null);

        // then
        fromInternational.Should().BeNull();
        fromPhoneNumber.Should().BeNull();
        getNationalFormat.Should().BeNull();
        getInternationalFormat.Should().BeNull();
    }

    [Fact]
    public void should_not_merge_national_digits_into_an_invalid_country_code()
    {
        var invalidCountryNumber = new PhoneNumber(2, "01018541323");

        invalidCountryNumber.GetInternationalFormat().Should().BeNull();
        invalidCountryNumber.GetNationalFormat().Should().BeNull();
        PhoneNumber.Normalize(4, "402079460958").Should().Be("+4402079460958");
        PhoneNumber.Normalize(-20, "1018541323").Should().Be("+-201018541323");
    }
}
