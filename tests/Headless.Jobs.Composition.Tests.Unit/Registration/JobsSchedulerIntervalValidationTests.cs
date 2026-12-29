// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Jobs.JobsThreadPool;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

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
            scheduler.DeadNodeReconcileInterval = maxTimer;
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
        _Add(scheduler => scheduler.DeadNodeReconcileInterval = tooLarge)
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*DeadNodeReconcileInterval*");
        _Add(scheduler => scheduler.DeadNodeReconcileInterval = TimeSpan.MaxValue)
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*DeadNodeReconcileInterval*");
        _Add(scheduler => scheduler.ProgressReportInterval = tooLarge)
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*ProgressReportInterval*");
        _Add(scheduler => scheduler.ProgressReportInterval = TimeSpan.MaxValue)
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*ProgressReportInterval*");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-30_000)]
    public void should_reject_an_idle_worker_timeout_that_is_not_positive(int milliseconds)
    {
        var timeout = TimeSpan.FromMilliseconds(milliseconds);

        _Add(scheduler => scheduler.IdleWorkerTimeOut = timeout)
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*IdleWorkerTimeOut*");

        var direct = () => new JobsTaskScheduler(1, TimeProvider.System, idleWorkerTimeout: timeout);
        direct.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void should_reject_idle_worker_timeout_exceeding_timer_limit()
    {
        var tooLarge = TimeSpan.FromMilliseconds(uint.MaxValue);

        _Add(scheduler => scheduler.IdleWorkerTimeOut = tooLarge)
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*IdleWorkerTimeOut*");
        _Add(scheduler => scheduler.IdleWorkerTimeOut = TimeSpan.MaxValue)
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*IdleWorkerTimeOut*");

        var directMax = () => new JobsTaskScheduler(1, TimeProvider.System, idleWorkerTimeout: TimeSpan.MaxValue);
        directMax.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void should_resolve_jobs_retry_options_through_options_pipeline_with_validation()
    {
        // given — Configure/PostConfigure overrides on JobsRetryOptions must reach DI consumers of JobsRetryOptions.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessJobs(options =>
        {
            options.DisableBackgroundServices();
            options.ConfigureRetries(retry => retry.OnExhaustedTimeout = TimeSpan.FromSeconds(10));
        });
        Func<JobExhaustedContext, CancellationToken, Task> overrideCallback = static (_, _) => Task.CompletedTask;
        services.PostConfigure<JobsRetryOptions>(retry =>
        {
            retry.OnExhausted = overrideCallback;
            retry.OnExhaustedTimeout = TimeSpan.FromSeconds(45);
        });

        using var provider = services.BuildServiceProvider();

        // when
        var resolved = provider.GetRequiredService<JobsRetryOptions>();

        // then
        resolved.OnExhausted.Should().BeSameAs(overrideCallback);
        resolved.OnExhaustedTimeout.Should().Be(TimeSpan.FromSeconds(45));
    }

    [Fact]
    public void should_validate_jobs_retry_options_when_resolved_without_host_startup()
    {
        // given — invalid timeout configured without IHost ValidateOnStart must still fail through IOptions validation.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessJobs(options =>
        {
            options.DisableBackgroundServices();
            options.ConfigureRetries(retry => retry.OnExhaustedTimeout = TimeSpan.Zero);
        });

        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<JobsRetryOptions>();

        // then
        act.Should().Throw<OptionsValidationException>();
    }

    [Fact]
    public void should_preserve_prior_configure_jobs_retry_options_when_configure_retries_is_not_called()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        Func<JobExhaustedContext, CancellationToken, Task> priorCallback = static (_, _) => Task.CompletedTask;
        services.Configure<JobsRetryOptions>(retry =>
        {
            retry.OnExhausted = priorCallback;
            retry.OnExhaustedTimeout = TimeSpan.FromSeconds(12);
        });
        services.AddHeadlessJobs(options => options.DisableBackgroundServices());

        using var provider = services.BuildServiceProvider();
        var resolved = provider.GetRequiredService<JobsRetryOptions>();

        resolved.OnExhausted.Should().BeSameAs(priorCallback);
        resolved.OnExhaustedTimeout.Should().Be(TimeSpan.FromSeconds(12));
    }

    private static Action _Add(Action<SchedulerOptionsBuilder> configure)
    {
        return () => new ServiceCollection().AddHeadlessJobs(options => options.ConfigureScheduler(configure));
    }
}
