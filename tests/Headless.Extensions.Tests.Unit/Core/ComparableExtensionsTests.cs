// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests.Core;

public sealed class ComparableExtensionsTests
{
    [Fact]
    public void inclusive_between_tests()
    {
        // Number
        const int number = 5;
        number.InclusiveBetween(1, 10).Should().Be(true);
        number.InclusiveBetween(1, 5).Should().Be(true);
        number.InclusiveBetween(5, 10).Should().Be(true);
        number.InclusiveBetween(10, 20).Should().Be(false);

        // DateTime
        var dateTimeValue = new DateTime(2014, 10, 4, 18, 20, 42, 0);

        dateTimeValue.InclusiveBetween(new DateTime(2014, 1, 1), new DateTime(2015, 1, 1)).Should().Be(true);

        dateTimeValue.InclusiveBetween(new DateTime(2015, 1, 1), new DateTime(2016, 1, 1)).Should().Be(false);
    }

    [Fact]
    public void exclusive_between_tests()
    {
        // Number
        const int number = 5;
        number.ExclusiveBetween(1, 10).Should().Be(true);
        number.ExclusiveBetween(1, 5).Should().Be(false);
        number.ExclusiveBetween(5, 10).Should().Be(false);
        number.ExclusiveBetween(10, 20).Should().Be(false);

        // DateTime
        var dateTimeValue = new DateTime(2014, 10, 4, 18, 20, 42, 0);

        dateTimeValue.ExclusiveBetween(new DateTime(2014, 1, 1), new DateTime(2015, 1, 1)).Should().Be(true);

        dateTimeValue.ExclusiveBetween(new DateTime(2015, 1, 1), new DateTime(2016, 1, 1)).Should().Be(false);
    }

    [Fact]
    public void should_return_false_for_nan_values_or_bounds_when_between()
    {
        // double
        double.NaN.InclusiveBetween(double.NaN, 10.0).Should().BeFalse();
        5.0.InclusiveBetween(double.NaN, 10.0).Should().BeFalse();
        5.0.InclusiveBetween(0.0, double.NaN).Should().BeFalse();
        5.0.ExclusiveBetween(double.NaN, 10.0).Should().BeFalse();
        double.NaN.ExclusiveBetween(0.0, 10.0).Should().BeFalse();

        // float
        float.NaN.InclusiveBetween(float.NaN, 10.0f).Should().BeFalse();
        5.0f.InclusiveBetween(float.NaN, 10.0f).Should().BeFalse();
        5.0f.ExclusiveBetween(float.NaN, 10.0f).Should().BeFalse();

        // Half
        Half.NaN.InclusiveBetween(Half.NaN, (Half)10.0).Should().BeFalse();
        ((Half)5.0).InclusiveBetween(Half.NaN, (Half)10.0).Should().BeFalse();
        ((Half)5.0).ExclusiveBetween(Half.NaN, (Half)10.0).Should().BeFalse();
    }

    [Fact]
    public void should_throw_when_value_is_null_for_between()
    {
        string? value = null;

        FluentActions.Invoking(() => value!.InclusiveBetween("a", "z")).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => value!.ExclusiveBetween("a", "z")).Should().Throw<ArgumentNullException>();
    }
}
