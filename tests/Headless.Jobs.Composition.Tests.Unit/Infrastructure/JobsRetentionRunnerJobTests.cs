// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Coordination;
using Headless.Jobs.Internal;
using Headless.Jobs.JobsThreadPool;
using Headless.Primitives;
using Headless.Reliability;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Tests;

namespace Tests.Infrastructure;

public sealed class JobsRetentionRunnerJobTests : TestBase
{
    [Fact]
    public void should_omit_builtin_retention_job_when_no_retention_target_is_registered()
    {
        // given
        var services = new ServiceCollection();
        services.AddHeadlessJobs();

        using var provider = services.BuildServiceProvider();
        var registry = provider.GetRequiredService<JobFunctionRegistry>();

        // then
        registry.Functions.Should().NotContainKey(JobsRetentionOptions.RetentionJobName);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_register_builtin_retention_job_regardless_of_registration_order_and_invoke_runner(
        bool registerTargetBeforeJobs
    )
    {
        // given
        var tracker = new InvocationTracker();
        var services = new ServiceCollection();
        services.AddSingleton(tracker);
        services.AddLogging();

        if (registerTargetBeforeJobs)
        {
            services.AddRetentionTarget<RecordingRetentionTarget>();
            services.AddHeadlessJobs();
        }
        else
        {
            services.AddHeadlessJobs();
            services.AddRetentionTarget<RecordingRetentionTarget>();
        }

        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );

        // when
        var registry = provider.GetRequiredService<JobFunctionRegistry>();

        // then
        registry.Functions.Should().ContainKey(JobsRetentionOptions.RetentionJobName);
        var registration = registry.Functions[JobsRetentionOptions.RetentionJobName];
        registration.CronExpression.Should().Be(JobsRetentionOptions.DefaultScheduleCron);
        registration.OnOverlap.Should().Be(CronOverlapPolicy.Skip);
        registration.MaxConcurrency.Should().Be(1);
        registration.ClusterMaxConcurrency.Should().Be(0);
        registration.FailurePolicy.Should().NotBeNull();
        registration.FailurePolicy!().Should().BeOfType<NoRetryFailurePolicy>();

        await using var scope = provider.CreateAsyncScope();
        (
            await registration.Delegate(
                scope.ServiceProvider,
                new JobContext { FunctionName = JobsRetentionOptions.RetentionJobName },
                AbortToken
            )
        ).ThrowIfFailed();

        tracker.Count.Should().Be(1);
    }

    [Fact]
    public void should_respect_custom_schedule_cron_and_disable_flag()
    {
        // given: custom cron
        var customServices = new ServiceCollection();
        customServices.AddRetentionTarget<RecordingRetentionTarget>();
        customServices.AddHeadlessJobs(jobs => jobs.ConfigureRetention(r => r.ScheduleCron = "0 */15 * * * *"));
        using var customProvider = customServices.BuildServiceProvider();

        // then
        customProvider
            .GetRequiredService<JobFunctionRegistry>()
            .Functions[JobsRetentionOptions.RetentionJobName]
            .CronExpression.Should()
            .Be("0 */15 * * * *");

        // given: disabled
        var disabledServices = new ServiceCollection();
        disabledServices.AddRetentionTarget<RecordingRetentionTarget>();
        disabledServices.AddHeadlessJobs(jobs => jobs.ConfigureRetention(r => r.EnableRetentionJob = false));
        using var disabledProvider = disabledServices.BuildServiceProvider();

        // then
        disabledProvider
            .GetRequiredService<JobFunctionRegistry>()
            .Functions.Should()
            .NotContainKey(JobsRetentionOptions.RetentionJobName);
    }

    [Fact]
    public async Task should_emit_retention_deleted_metrics_for_time_jobs_cron_occurrences_and_workflows()
    {
        // given
        var recorded = new List<(long Value, string Kind)>();
        using var meterFactory = new TestMeterFactory();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (
                string.Equals(instrument.Name, JobsMetrics.RetentionDeletedName, StringComparison.Ordinal)
                && meterFactory.Owns(instrument.Meter)
            )
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>(
            (_, measurement, tags, _) =>
            {
                var kind = tags.ToArray()
                    .Single(static t => string.Equals(t.Key, JobsMetrics.TagRetentionKind, StringComparison.Ordinal))
                    .Value?.ToString()!;
                recorded.Add((measurement, kind));
            }
        );
        listener.Start();

        var metrics = JobsMetrics.Create(meterFactory);
        var clock = new TimerSignalingFakeTimeProvider();
        var period = TimeSpan.FromMinutes(1);
        var retention = new JobsRetentionOptions
        {
            Succeeded = TimeSpan.FromHours(24),
            BatchSize = 250,
            MaxBatchesPerRun = 5,
        };

        var manager = Substitute.For<IInternalJobManager>();
        manager
            .ReclaimStalledResources(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(default(JobReclaimCounts)));
        manager
            .RunTimedOutTickers(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Array.Empty<JobExecutionState>()));
        manager
            .PurgeFinishedJobsAsync(
                Arg.Is<FinishedJobPurgeRequest>(r => r.MaxBatchSize == 250 && r.MaxBatches == 5),
                Arg.Any<CancellationToken>()
            )
            .Returns(new FinishedJobPurgeResult { PurgedTimeJobs = 11, PurgedCronJobOccurrences = 4 });
        manager
            .PurgeExpiredWorkflowsAsync(Arg.Any<CancellationToken>())
            .Returns(new WorkflowPurgeResult { PurgedCount = 3 });

        var schedulerOptions = new SchedulerOptionsBuilder { FallbackIntervalChecker = period };
        var registry = JobFunctionRegistryBuilder.Build([], [], []);
        var barrier = new JobsActivationBarrier();
        barrier.MarkCompleted();
        await using var taskScheduler = new JobsTaskScheduler(
            1,
            TimeProvider.System,
            1,
            TimeSpan.FromMinutes(1),
            new SoftSchedulerNotifyDebounce(static _ => { }),
            NullLogger<JobsTaskScheduler>.Instance
        );
        using var service = new JobsFallbackBackgroundService(
            manager,
            schedulerOptions,
            null!,
            taskScheduler,
            new JobFunctionConcurrencyGate(),
            registry,
            clock,
            new DefaultJobsOwnerIdentity(schedulerOptions),
            barrier,
            NullLogger<JobsFallbackBackgroundService>.Instance,
            metrics: metrics,
            retentionOptions: Options.Create(retention)
        );

        // when
        await service.StartAsync(AbortToken);
        try
        {
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(period);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }

        // then
        recorded
            .Should()
            .Equal(
                (11, JobsMetrics.RetentionKindTimeJob),
                (4, JobsMetrics.RetentionKindCronOccurrence),
                (3, JobsMetrics.RetentionKindWorkflow)
            );
    }

    [Fact]
    public async Task should_fail_headless_retention_job_when_any_target_fails()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRetentionTarget<FailingRetentionTarget>();
        services.AddHeadlessJobs();

        await using var provider = services.BuildServiceProvider();
        var registry = provider.GetRequiredService<JobFunctionRegistry>();
        registry.Functions.Should().ContainKey(JobsRetentionOptions.RetentionJobName);
        var registration = registry.Functions[JobsRetentionOptions.RetentionJobName];

        await using var scope = provider.CreateAsyncScope();
        var jobContext = new JobContext { FunctionName = JobsRetentionOptions.RetentionJobName };

        // when
        var act = async () => await registration.Delegate(scope.ServiceProvider, jobContext, AbortToken);

        // then — JobContext.Fail throws non-retryable JobFailedException naming the failed target and exception type
        await act.Should().ThrowAsync<JobFailedException>().WithMessage("*failing.target*InvalidOperationException*");
    }

    private sealed class FailingRetentionTarget : IRetentionTarget
    {
        public string Name => "failing.target";
        public bool IsEnabled => true;

        public ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Store unreachable.");
    }

    private sealed class InvocationTracker
    {
        public int Count { get; set; }
    }

    private sealed class RecordingRetentionTarget(InvocationTracker tracker) : IRetentionTarget
    {
        public string Name => "test.target";
        public bool IsEnabled => true;

        public ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken)
        {
            tracker.Count++;
            return ValueTask.FromResult(
                new RetentionTargetResult
                {
                    DeletedCount = 2,
                    BatchesExecuted = 1,
                    HasMore = false,
                }
            );
        }
    }

    private sealed class TestMeterFactory : IMeterFactory
    {
        private readonly List<Meter> _meters = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options);
            _meters.Add(meter);
            return meter;
        }

        public bool Owns(Meter meter) => _meters.Contains(meter);

        public void Dispose()
        {
            foreach (var meter in _meters)
            {
                meter.Dispose();
            }
        }
    }
}
