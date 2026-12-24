// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests.Core;

public sealed class RandomExtensionsTests
{
    [Fact]
    public void should_not_overflow_when_next_decimal_with_default_full_range()
    {
        // given - default bounds span the entire decimal domain; the previous (max - min) form overflowed
        var random = new Random(12345);

        // when
        var act = () => random.NextDecimal();

        // then
        act.Should().NotThrow();
    }

    [Theory]
    [InlineData(-100, 100)]
    [InlineData(10, 20)]
    [InlineData(-20, -10)]
    public void should_stay_within_the_requested_bounds_when_next_decimal(int min, int max)
    {
        // given
        var random = new Random(12345);

        // when / then
        for (var i = 0; i < 200; i++)
        {
            random.NextDecimal(min, max).Should().BeInRange(min, max);
        }
    }

    [Fact]
    public void should_stay_within_bounds_when_next_uint64_with_wide_range()
    {
        // given - a range whose (max - min) multiplied by a large sample overflowed the old ulong multiply
        var random = new Random(12345);
        const ulong min = 100ul;
        const ulong max = ulong.MaxValue - 100ul;

        // when / then
        for (var i = 0; i < 1000; i++)
        {
            random.NextUInt64(min, max).Should().BeGreaterThanOrEqualTo(min).And.BeLessThan(max);
        }
    }

    [Fact]
    public void should_reach_every_value_of_a_narrow_range_when_next_uint64()
    {
        // given
        var random = new Random(12345);

        // when
        var values = Enumerable.Range(0, 1000).Select(_ => random.NextUInt64(1000ul, 1005ul)).Distinct();

        // then
        values.Order().Should().Equal(1000ul, 1001ul, 1002ul, 1003ul, 1004ul);
    }

    [Fact]
    public void should_return_min_when_next_uint64_with_equal_bounds()
    {
        // given
        var random = new Random(12345);

        // when / then
        random.NextUInt64(42ul, 42ul).Should().Be(42ul);
    }

    [Fact]
    public void should_not_overflow_when_next_int64_with_full_range()
    {
        // given - the previous (max - min) form overflowed for the full long span
        var random = new Random(12345);

        // when
        var act = () => random.NextInt64(long.MinValue, long.MaxValue);

        // then
        act.Should().NotThrow();
    }

    [Fact]
    public void should_stay_within_the_requested_bounds_when_next_int64()
    {
        // given
        var random = new Random(12345);

        // when / then
        for (var i = 0; i < 1000; i++)
        {
            random.NextInt64(-1000L, 1000L).Should().BeGreaterThanOrEqualTo(-1000L).And.BeLessThan(1000L);
        }
    }

    [Fact]
    public void should_return_min_when_next_int64_with_equal_bounds()
    {
        // given
        var random = new Random(12345);

        // when / then
        random.NextInt64(7L, 7L).Should().Be(7L);
    }
}
