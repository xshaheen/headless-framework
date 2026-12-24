// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class TransactionLockBudgetTests : TestBase
{
    private readonly FakeTimeProvider _clock = new();

    [Fact]
    public void should_pass_a_one_attempt_budget_through_to_every_resource()
    {
        var budget = TransactionLockBudget.Start(TimeSpan.Zero, _clock);
        _clock.Advance(TimeSpan.FromMinutes(1));

        budget.TryGetRemaining(out var wait).Should().BeTrue();
        wait.Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public void should_pass_an_unbounded_budget_through_to_every_resource()
    {
        var budget = TransactionLockBudget.Start(Timeout.InfiniteTimeSpan, _clock);
        _clock.Advance(TimeSpan.FromMinutes(1));

        budget.TryGetRemaining(out var wait).Should().BeTrue();
        wait.Should().Be(Timeout.InfiniteTimeSpan);
    }

    [Fact]
    public void should_give_the_next_resource_only_what_the_earlier_ones_left()
    {
        // given
        var budget = TransactionLockBudget.Start(TimeSpan.FromSeconds(30), _clock);

        // when
        _clock.Advance(TimeSpan.FromMilliseconds(100));

        // then
        budget.TryGetRemaining(out var wait).Should().BeTrue();
        wait.Should().Be(TimeSpan.FromMilliseconds(29_900));
    }

    [Fact]
    public void should_report_a_bounded_budget_as_spent_once_it_elapses()
    {
        // given
        var budget = TransactionLockBudget.Start(TimeSpan.FromMilliseconds(50), _clock);

        // when
        _clock.Advance(TimeSpan.FromMilliseconds(50));

        // then
        budget.TryGetRemaining(out var wait).Should().BeFalse();
        wait.Should().Be(TimeSpan.Zero);
    }
}
