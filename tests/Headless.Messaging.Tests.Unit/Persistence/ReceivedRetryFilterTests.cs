// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Persistence;
using Headless.Testing.Tests;

namespace Tests.Persistence;

public sealed class ReceivedRetryFilterTests : TestBase
{
    [Fact]
    public void should_reject_missing_identities()
    {
        // when
        var act = static () => _Create(consumerIdentities: null!, TimeSpan.FromHours(24));

        // then
        act.Should().ThrowExactly<ArgumentNullException>();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void should_reject_a_wait_limit_that_is_not_positive(int seconds)
    {
        // when
        var act = () => _Create([], TimeSpan.FromSeconds(seconds));

        // then
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    private static ReceivedRetryFilter _Create(IReadOnlyCollection<string> consumerIdentities, TimeSpan limit)
    {
        return new ReceivedRetryFilter
        {
            ConsumerIdentities = consumerIdentities,
            LimitsInboxRows = false,
            MissingSubscriptionTimeout = limit,
        };
    }
}
