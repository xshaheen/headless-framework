// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Validators;

namespace Tests.Validators;

public sealed class EgyptianNationalIdValidatorTests
{
    // Valid ID structure: CYYMMDDGGSSSSR
    // C = Century (2=1900s, 3=2000s)
    // YY = Year, MM = Month, DD = Day
    // GG = Governorate code, SSSS = Serial, R = Check digit

    [Theory]
    [InlineData("29001011234567")] // 1990-01-01, Cairo (01)
    [InlineData("30001012234567")] // 2000-01-01, Alexandria (02)
    [InlineData("29512311112345")] // 1995-12-31, Damietta (11)
    [InlineData("30206152112345")] // 2002-06-15, Giza (21)
    [InlineData("29901010123456")] // 1999-01-01, Cairo (01)
    [InlineData("29001012612345")] // 1990-01-01, Sohag (26)
    public void should_return_true_for_valid_id(string nationalId)
    {
        var result = EgyptianNationalIdValidator.IsValid(nationalId);
        result.Should().BeTrue();
    }

    [Fact]
    public void should_return_false_for_null()
    {
        var result = EgyptianNationalIdValidator.IsValid(null!);
        result.Should().BeFalse();
    }

    [Fact]
    public void should_return_false_for_empty()
    {
        var result = EgyptianNationalIdValidator.IsValid("");
        result.Should().BeFalse();
    }

    [Theory]
    [InlineData("1234567890123")] // 13 digits
    [InlineData("123456789012345")] // 15 digits
    [InlineData("12345")] // too short
    public void should_return_false_for_wrong_length(string nationalId)
    {
        var result = EgyptianNationalIdValidator.IsValid(nationalId);
        result.Should().BeFalse();
    }

    [Theory]
    [InlineData("2900101123456a")]
    [InlineData("abcdefghijklmn")]
    [InlineData("29001011234-67")]
    [InlineData("290010101١٢٣٤٥")] // Arabic-Indic digits in trailing positions
    [InlineData("290010101１２３４５")] // Fullwidth digits in trailing positions
    public void should_return_false_for_non_numeric(string nationalId)
    {
        var result = EgyptianNationalIdValidator.IsValid(nationalId);
        result.Should().BeFalse();
    }

    [Theory]
    [InlineData("29013321234567")] // Invalid day 33
    [InlineData("29001321234567")] // Invalid month 13
    [InlineData("29002291234567")] // Feb 29 in non-leap year (1990)
    [InlineData("29000001234567")] // Invalid month 00
    [InlineData("29001001234567")] // Invalid day 00
    public void should_return_false_for_invalid_date(string nationalId)
    {
        var result = EgyptianNationalIdValidator.IsValid(nationalId);
        result.Should().BeFalse();
    }

    [Theory]
    [InlineData("29001010012345")] // Governorate code 00 - invalid
    [InlineData("29001019912345")] // Governorate code 99 - invalid
    [InlineData("29001015012345")] // Governorate code 50 - invalid
    public void should_return_false_for_invalid_governorate(string nationalId)
    {
        var result = EgyptianNationalIdValidator.IsValid(nationalId);
        result.Should().BeFalse();
    }

    [Theory]
    [InlineData("09001011234567")] // Century digit 0 - impossible century
    [InlineData("19001011234567")] // Century digit 1 - impossible century
    [InlineData("49001011234567")] // Century digit 4 - impossible century
    [InlineData("99001011234567")] // Century digit 9 - impossible century
    public void should_return_false_for_invalid_century(string nationalId)
    {
        // Only the first ("century") digit is invalid here; the encoded date and governorate (12) are otherwise valid,
        // so before the century guard these all incorrectly validated as true.
        var result = EgyptianNationalIdValidator.IsValid(nationalId);
        result.Should().BeFalse();
    }

    [Fact]
    public void should_parse_valid_id_correctly()
    {
        // 29501011112345 = 1995-01-01, Damietta (11)
        var result = EgyptianNationalIdValidator.TryParse(
            "29501011112345",
            out var year,
            out var month,
            out var day,
            out var governorate
        );

        result.Should().BeTrue();
        year.Should().Be(1995);
        month.Should().Be(1);
        day.Should().Be(1);
        governorate.Should().Be("دمياط");
    }

    [Fact]
    public void should_parse_2000s_id_correctly()
    {
        // 30001012112345 = 2000-01-01, Giza (21)
        var result = EgyptianNationalIdValidator.TryParse(
            "30001012112345",
            out var year,
            out var month,
            out var day,
            out var governorate
        );

        result.Should().BeTrue();
        year.Should().Be(2000);
        month.Should().Be(1);
        day.Should().Be(1);
        governorate.Should().Be("الجيزة");
    }

    [Fact]
    public void should_parse_port_said_id_with_official_governorate_spelling()
    {
        // 29001010312345 = 1990-01-01, Port Said (03)
        var result = EgyptianNationalIdValidator.TryParse(
            "29001010312345",
            out var year,
            out var month,
            out var day,
            out var governorate
        );

        result.Should().BeTrue();
        year.Should().Be(1990);
        month.Should().Be(1);
        day.Should().Be(1);
        governorate.Should().Be("بورسعيد");
    }

    [Theory]
    [InlineData("01", "القاهرة")]
    [InlineData("02", "الإسكندرية")]
    [InlineData("03", "بورسعيد")]
    [InlineData("04", "السويس")]
    [InlineData("11", "دمياط")]
    [InlineData("12", "الدقهلية")]
    [InlineData("13", "الشرقية")]
    [InlineData("14", "القليوبية")]
    [InlineData("15", "كفر الشيخ")]
    [InlineData("16", "الغربية")]
    [InlineData("17", "المنوفية")]
    [InlineData("18", "البحيرة")]
    [InlineData("19", "الإسماعيلية")]
    [InlineData("21", "الجيزة")]
    [InlineData("22", "بني سويف")]
    [InlineData("23", "الفيوم")]
    [InlineData("24", "المنيا")]
    [InlineData("25", "أسيوط")]
    [InlineData("26", "سوهاج")]
    [InlineData("27", "قنا")]
    [InlineData("28", "أسوان")]
    [InlineData("29", "الأقصر")]
    [InlineData("31", "البحر الأحمر")]
    [InlineData("32", "الوادي الجديد")]
    [InlineData("33", "مطروح")]
    [InlineData("34", "شمال سيناء")]
    [InlineData("35", "جنوب سيناء")]
    [InlineData("88", "N/A")]
    public void should_accept_every_official_governorate_code(string code, string expectedName)
    {
        // when
        var result = EgyptianNationalIdValidator.TryParse(
            $"2900101{code}12345",
            out _,
            out _,
            out _,
            out var governorate
        );

        // then - a missing or misspelled code would refuse every citizen born in that governorate
        result.Should().BeTrue();
        governorate.Should().Be(expectedName);
    }

    [Fact]
    public void should_return_false_from_try_parse_for_invalid()
    {
        var result = EgyptianNationalIdValidator.TryParse(
            "invalid",
            out var year,
            out var month,
            out var day,
            out var governorate
        );

        result.Should().BeFalse();
        year.Should().Be(0);
        month.Should().Be(0);
        day.Should().Be(0);
        governorate.Should().BeEmpty();
    }

    [Fact]
    public void should_expose_governorate_map()
    {
        var map = EgyptianNationalIdValidator.GovernorateIdMap;

        map.Should().NotBeEmpty();
        map.Should().ContainKey("01"); // Cairo
        map.Should().ContainKey("02"); // Alexandria
        map.Should().ContainKey("21"); // Giza
        map["01"].Should().Be("القاهرة");
    }

    [Fact]
    public void should_contain_all_valid_codes_when_governorate_map()
    {
        var map = EgyptianNationalIdValidator.GovernorateIdMap;

        // Verify key governorates
        map["01"].Should().Be("القاهرة");
        map["02"].Should().Be("الإسكندرية");
        map["03"].Should().Be("بورسعيد");
        map["04"].Should().Be("السويس");
        map["11"].Should().Be("دمياط");
        map["21"].Should().Be("الجيزة");
        map["88"].Should().Be("N/A");
    }

    [Theory]
    [InlineData("1234567890123")] // Less than 14 digits
    [InlineData("123456789012345")] // More than 14 digits
    [InlineData("1234567890123a")] // Contains non-digit character
    [InlineData("00000000000000")] // Invalid date
    [InlineData("30000000000000")] // Invalid century indicator
    [InlineData("29912319945678")] // Invalid governorate code
    public void should_return_false_for_malformed_input(string nationalId)
    {
        // given, when
        var result = EgyptianNationalIdValidator.IsValid(nationalId);

        // then
        result.Should().BeFalse();
    }
}
