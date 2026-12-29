// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Tests;

public sealed class GeoValidatorsTests
{
    private static readonly InlineValidator<Box<double>> _DoubleLat = ValidatorAssert.Rule<double>(r => r.Latitude());

    private static readonly InlineValidator<Box<double?>> _NullableDoubleLat = ValidatorAssert.Rule<double?>(r =>
        r.Latitude()
    );

    private static readonly InlineValidator<Box<string?>> _StringLat = ValidatorAssert.Rule<string?>(r => r.Latitude());

    private static readonly InlineValidator<Box<double>> _DoubleLon = ValidatorAssert.Rule<double>(r => r.Longitude());

    private static readonly InlineValidator<Box<double?>> _NullableDoubleLon = ValidatorAssert.Rule<double?>(r =>
        r.Longitude()
    );

    private static readonly InlineValidator<Box<string?>> _StringLon = ValidatorAssert.Rule<string?>(r =>
        r.Longitude()
    );

    [Theory]
    [InlineData(0, true)]
    [InlineData(45.5, true)]
    [InlineData(-45.5, true)]
    [InlineData(-90, true)]
    [InlineData(90, true)]
    [InlineData(-91, false)]
    [InlineData(91, false)]
    public void should_validate_double_latitude(double latitude, bool isValid)
    {
        _DoubleLat.AssertValid(latitude, isValid);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(45.0, true)]
    [InlineData(100.0, false)]
    public void should_validate_nullable_double_latitude(double? latitude, bool isValid)
    {
        _NullableDoubleLat.AssertValid(latitude, isValid);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("45.5", true)]
    [InlineData("-45.5", true)]
    [InlineData("abc", false)]
    [InlineData("100", false)]
    [InlineData("4,5", false)]
    [InlineData("9,0", false)]
    [InlineData(" 45.5", false)]
    [InlineData("45.5 ", false)]
    [InlineData("45.5\n", false)]
    public void should_validate_string_latitude(string? latitude, bool isValid)
    {
        _StringLat.AssertValid(latitude, isValid);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(90.5, true)]
    [InlineData(-90.5, true)]
    [InlineData(-180, true)]
    [InlineData(180, true)]
    [InlineData(-181, false)]
    [InlineData(181, false)]
    public void should_validate_double_longitude(double longitude, bool isValid)
    {
        _DoubleLon.AssertValid(longitude, isValid);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(90.0, true)]
    [InlineData(200.0, false)]
    public void should_validate_nullable_double_longitude(double? longitude, bool isValid)
    {
        _NullableDoubleLon.AssertValid(longitude, isValid);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("90.5", true)]
    [InlineData("-90.5", true)]
    [InlineData("abc", false)]
    [InlineData("200", false)]
    [InlineData("1,80", false)]
    [InlineData("1,2.5", false)]
    [InlineData(" 90.5", false)]
    [InlineData("90.5\n", false)]
    public void should_validate_string_longitude(string? longitude, bool isValid)
    {
        _StringLon.AssertValid(longitude, isValid);
    }
}
