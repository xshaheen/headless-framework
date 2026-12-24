// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Threading;

namespace Tests.Threading;

public sealed class InterlockedExtensionsTests
{
    [Theory]
    [InlineData(5, 9, 9)]
    [InlineData(9, 5, 9)]
    [InlineData(7, 7, 7)]
    public void should_only_raise_the_value(long current, long candidate, long expected)
    {
        // given
        var location = current;

        // when
        var result = location.InterlockedRaiseTo(candidate);

        // then
        result.Should().Be(expected);
        location.Should().Be(expected);
    }

    [Fact]
    public void should_end_at_the_highest_value_when_raised_concurrently()
    {
        // given
        const int workers = 4;
        const int rounds = 100_000;
        var location = 0L;
        var lost = 0;

        // when: the workers raise interleaved values, so they keep losing the exchange to each other
        Parallel.For(0, workers, worker =>
        {
            for (long value = worker + 1; value <= workers * rounds; value += workers)
            {
                location.InterlockedRaiseTo(value);

                if (Volatile.Read(ref location) < value)
                {
                    Interlocked.Increment(ref lost);
                }
            }
        });

        // then: no call returned before the location held at least its own value
        lost.Should().Be(0);
        location.Should().Be(workers * rounds);
    }
}
