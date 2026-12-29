// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class JobsLeaseRenewalOptionsTests
{
    [Fact]
    public void resolve_lease_renewal_interval_defaults_to_one_third_of_lease_duration()
    {
        var options = new SchedulerOptionsBuilder { LeaseDuration = TimeSpan.FromMinutes(6) };

        // ≈ LeaseDuration / 3 so one missed renewal cannot lapse the lease (#316).
        options.ResolveLeaseRenewalInterval().Should().Be(TimeSpan.FromMinutes(2));
    }

    [Fact]
    public void resolve_lease_renewal_interval_uses_explicit_value_when_set_and_valid()
    {
        var options = new SchedulerOptionsBuilder
        {
            LeaseDuration = TimeSpan.FromMinutes(5),
            LeaseRenewalInterval = TimeSpan.FromSeconds(30),
        };

        options.ResolveLeaseRenewalInterval().Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void resolve_lease_renewal_interval_rejects_an_interval_at_or_above_lease_duration()
    {
        var options = new SchedulerOptionsBuilder
        {
            LeaseDuration = TimeSpan.FromMinutes(5),
            LeaseRenewalInterval = TimeSpan.FromMinutes(5),
        };

        var act = () => options.ResolveLeaseRenewalInterval();

        act.Should().Throw<InvalidOperationException>().WithMessage("*strictly less than*");
    }

    [Fact]
    public void resolve_lease_renewal_interval_rejects_a_non_positive_interval()
    {
        var options = new SchedulerOptionsBuilder
        {
            LeaseDuration = TimeSpan.FromMinutes(5),
            LeaseRenewalInterval = TimeSpan.Zero,
        };

        var act = () => options.ResolveLeaseRenewalInterval();

        act.Should().Throw<InvalidOperationException>().WithMessage("*positive*");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void add_headless_jobs_rejects_lease_duration_too_short_to_derive_renewal_interval(long leaseTicks)
    {
        var leaseDuration = TimeSpan.FromTicks(leaseTicks);
        var services = new ServiceCollection();

        var act = () =>
            services.AddHeadlessJobs(options =>
                options.ConfigureScheduler(scheduler =>
                {
                    scheduler.LeaseDuration = leaseDuration;
                    scheduler.CancellationObservationInterval = TimeSpan.FromTicks(1);
                })
            );

        act.Should().Throw<InvalidOperationException>().WithMessage($"*LeaseDuration*{leaseDuration}*");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(300)]
    public void add_headless_jobs_rejects_invalid_explicit_lease_renewal_interval_with_valid_observation_interval(
        int renewalSeconds
    )
    {
        var services = new ServiceCollection();

        var act = () =>
            services.AddHeadlessJobs(options =>
                options.ConfigureScheduler(scheduler =>
                {
                    scheduler.LeaseDuration = TimeSpan.FromMinutes(5);
                    scheduler.LeaseRenewalInterval = TimeSpan.FromSeconds(renewalSeconds);
                    scheduler.CancellationObservationInterval = TimeSpan.FromSeconds(10);
                })
            );

        act.Should().Throw<InvalidOperationException>().WithMessage("*LeaseRenewalInterval*");
    }

    [Fact]
    public void add_headless_jobs_rejects_lease_renewal_and_cancellation_observation_intervals_above_timer_ceiling()
    {
        var maxTimer = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
        var aboveCeiling = maxTimer + TimeSpan.FromMilliseconds(1);

        var derivedAboveCeiling = () =>
            new ServiceCollection().AddHeadlessJobs(options =>
                options.ConfigureScheduler(scheduler =>
                {
                    scheduler.LeaseDuration = TimeSpan.FromDays(150);
                    scheduler.CancellationObservationInterval = TimeSpan.FromSeconds(10);
                })
            );

        var explicitRenewalAboveCeiling = () =>
            new ServiceCollection().AddHeadlessJobs(options =>
                options.ConfigureScheduler(scheduler =>
                {
                    scheduler.LeaseDuration = TimeSpan.FromDays(100);
                    scheduler.LeaseRenewalInterval = aboveCeiling;
                    scheduler.CancellationObservationInterval = TimeSpan.FromSeconds(10);
                })
            );

        var explicitObservationAboveCeiling = () =>
            new ServiceCollection().AddHeadlessJobs(options =>
                options.ConfigureScheduler(scheduler =>
                {
                    scheduler.LeaseDuration = TimeSpan.FromDays(100);
                    scheduler.LeaseRenewalInterval = TimeSpan.FromSeconds(10);
                    scheduler.CancellationObservationInterval = aboveCeiling;
                })
            );

        derivedAboveCeiling.Should().Throw<InvalidOperationException>().WithMessage("*LeaseDuration*");
        explicitRenewalAboveCeiling.Should().Throw<InvalidOperationException>().WithMessage("*LeaseRenewalInterval*");
        explicitObservationAboveCeiling
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*CancellationObservationInterval*");

        var atCeiling = new SchedulerOptionsBuilder
        {
            LeaseDuration = TimeSpan.FromDays(100),
            LeaseRenewalInterval = maxTimer,
            CancellationObservationInterval = maxTimer,
        };
        atCeiling.ResolveLeaseRenewalInterval().Should().Be(maxTimer);
        atCeiling.ResolveCancellationObservationInterval().Should().Be(maxTimer);
    }
}
