// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Registration;

/// <summary>
/// The recovery loops wait these intervals between passes, so a value that is not positive ends the loop or makes it
/// spin. Registration rejects it before a host starts.
/// </summary>
public sealed class JobsSchedulerIntervalValidationTests : TestBase
{
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-30_000)]
    public void should_reject_a_fallback_interval_that_is_not_positive(int milliseconds)
    {
        var add = _Add(scheduler => scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(milliseconds));

        add.Should().Throw<InvalidOperationException>().WithMessage("*FallbackIntervalChecker*greater than zero*");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-30_000)]
    public void should_reject_a_dead_node_reconcile_interval_that_is_not_positive(int milliseconds)
    {
        var add = _Add(scheduler => scheduler.DeadNodeReconcileInterval = TimeSpan.FromMilliseconds(milliseconds));

        add.Should().Throw<InvalidOperationException>().WithMessage("*DeadNodeReconcileInterval*greater than zero*");
    }

    [Fact]
    public void should_accept_positive_intervals_and_an_unset_reconcile_interval()
    {
        var maxTimer = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
        var unset = _Add(scheduler => scheduler.DeadNodeReconcileInterval = null);
        var positive = _Add(scheduler =>
        {
            scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(1);
            scheduler.DeadNodeReconcileInterval = TimeSpan.FromMilliseconds(1);
            scheduler.ProgressReportInterval = TimeSpan.FromMilliseconds(1);
        });
        var upperBound = _Add(scheduler =>
        {
            scheduler.FallbackIntervalChecker = maxTimer;
            scheduler.ProgressReportInterval = maxTimer;
        });

        unset.Should().NotThrow();
        positive.Should().NotThrow();
        upperBound.Should().NotThrow();
    }

    [Fact]
    public void should_reject_fallback_and_progress_intervals_exceeding_timer_limit()
    {
        var tooLarge = TimeSpan.FromMilliseconds(uint.MaxValue);

        _Add(scheduler => scheduler.FallbackIntervalChecker = tooLarge)
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*FallbackIntervalChecker*");
        _Add(scheduler => scheduler.FallbackIntervalChecker = TimeSpan.MaxValue)
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*FallbackIntervalChecker*");
        _Add(scheduler => scheduler.ProgressReportInterval = tooLarge)
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*ProgressReportInterval*");
        _Add(scheduler => scheduler.ProgressReportInterval = TimeSpan.MaxValue)
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*ProgressReportInterval*");
    }

    private static Action _Add(Action<SchedulerOptionsBuilder> configure)
    {
        return () => new ServiceCollection().AddHeadlessJobs(options => options.ConfigureScheduler(configure));
    }
}
