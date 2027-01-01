// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using Headless;
using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Managers;
using Headless.Primitives;
using Headless.Reliability;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute.ExceptionExtensions;

namespace Tests;

/// <summary>
/// What the manager refuses before it writes: an add throws <see cref="JobValidationException"/>, and an update returns
/// it in the <see cref="JobResult{TEntity}"/>.
/// </summary>
public sealed class JobsManagerValidationTests : TestBase
{
    private const string _Function = "validation-fn";
    private const string _Unregistered = "Cannot find a registered job with identity unknown-fn";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly IJobPersistenceProvider _persistence = Substitute.For<IJobPersistenceProvider>();
    private readonly JobsPostCommitSignalService _signals;
    private readonly JobsManagerFacade _manager;

    public JobsManagerValidationTests()
    {
        _signals = new JobsPostCommitSignalService(
            TestActivationBarrier.Opened(),
            _time,
            Substitute.For<ILogger<JobsPostCommitSignalService>>()
        );
        _manager = new JobsManagerFacade(
            new JobsManager(
                _persistence,
                Substitute.For<IJobsHostScheduler>(),
                _time,
                new SequentialGuidGenerator(SequentialGuidType.Version7),
                Substitute.For<IJobsNotificationHubSender>(),
                new JobsExecutionContext(),
                Substitute.For<IJobsDispatcher>(),
                new CronScheduleCache(CronTestZones.NewYork()),
                _signals,
                JobFunctionRegistryBuilder.Build(
                    [
                        new KeyValuePair<string, JobFunctionRegistration>(
                            _Function,
                            new JobFunctionRegistration
                            {
                                CronExpression = "",
                                Priority = JobPriority.Normal,
                                Delegate = (_, _, _) => Task.FromResult(Result.Success),
                                MaxConcurrency = 0,
                            }
                        ),
                    ],
                    [],
                    []
                ),
                Substitute.For<ILogger<JobsManager>>()
            )
        );
    }

    private ITimeJobManager TimeJobs => _manager;

    private ICronJobManager CronJobs => _manager;

    protected override ValueTask DisposeAsyncCore()
    {
        _signals.Dispose();

        return base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_refuse_a_job_whose_function_is_not_registered_when_adding()
    {
        Func<Task>[] adds =
        [
            async () => await TimeJobs.AddAsync(_TimeJob("unknown-fn"), AbortToken),
            async () =>
                await TimeJobs.ScheduleKeyedAsync(
                    new JobKey("k1"),
                    _TimeJob("unknown-fn"),
                    cancellationToken: AbortToken
                ),
            async () => await CronJobs.AddAsync(_CronJob("unknown-fn"), AbortToken),
        ];

        foreach (var add in adds)
        {
            var thrown = await add.Should().ThrowAsync<JobValidationException>();
            thrown.Which.Errors.Should().Equal(_Unregistered);
        }

        _ShouldHaveWrittenNothing();
    }

    [Fact]
    public async Task should_refuse_a_join_without_a_branch_when_adding()
    {
        var join = _TimeJob();
        join.JoinPolicy = JoinPolicy.AllSucceeded;
        join.RunCondition = RunCondition.OnSuccess;
        var root = _TimeJob();
        root.Children.Add(join);

        var add = () => TimeJobs.AddAsync(root, AbortToken);

        var thrown = await add.Should().ThrowAsync<JobValidationException>();
        thrown.Which.Errors.Should().Equal($"Join function '{_Function}' has no branch; a fan-out needs at least one.");
        _ShouldHaveWrittenNothing();
    }

    [Theory]
    [InlineData(0, false, "Maximum lateness must be positive*")]
    [InlineData(-1, false, "Maximum lateness must be positive*")]
    [InlineData(long.MaxValue, false, "Maximum lateness must be positive*")]
    [InlineData(1, true, "Maximum lateness belongs on the root job*")]
    public async Task should_refuse_a_maximum_lateness_the_builders_cannot_express(
        long ticks,
        bool onChild,
        string expectedMessage
    )
    {
        var root = _TimeJob();

        if (onChild)
        {
            var child = _TimeJob();
            child.MaxLatenessTicks = ticks;
            root.Children.Add(child);
        }
        else
        {
            root.MaxLatenessTicks = ticks;
        }

        var add = () => TimeJobs.AddAsync(root, AbortToken);

        await add.Should().ThrowAsync<JobValidationException>().WithMessage(expectedMessage);
        _ShouldHaveWrittenNothing();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(long.MaxValue)]
    public async Task should_refuse_an_out_of_range_maximum_lateness_when_scheduling_keyed_work(long ticks)
    {
        var job = _TimeJob();
        job.MaxLatenessTicks = ticks;

        var schedule = () => TimeJobs.ScheduleKeyedAsync(new JobKey("k1"), job, cancellationToken: AbortToken);

        await schedule.Should().ThrowAsync<ArgumentException>().WithMessage("*maximum lateness*");
        _ShouldHaveWrittenNothing();
    }

    [Theory]
    [InlineData("not a cron", null, "Cron expression 'not a cron' is invalid or has no future occurrence")]
    [InlineData("0 0 * * * *", "Nowhere/Unknown", "*Nowhere/Unknown*")]
    public async Task should_refuse_a_cron_schedule_that_can_never_fire(
        string expression,
        string? timeZoneId,
        string expectedMessage
    )
    {
        var add = () => CronJobs.AddAsync(_CronJob(_Function, expression, timeZoneId), AbortToken);
        var addBatch = () => CronJobs.AddBatchAsync([_CronJob(_Function, expression, timeZoneId)], AbortToken);

        var updated = await CronJobs.UpdateAsync(_CronJob(_Function, expression, timeZoneId), AbortToken);
        var updatedBatch = await CronJobs.UpdateBatchAsync([_CronJob(_Function, expression, timeZoneId)], AbortToken);

        await add.Should().ThrowAsync<JobValidationException>().WithMessage(expectedMessage);
        await addBatch.Should().ThrowAsync<JobValidationException>().WithMessage(expectedMessage);
        _ShouldHaveFailed(updated, expectedMessage);
        _ShouldHaveFailed(updatedBatch, expectedMessage);
        _ShouldHaveWrittenNothing();
    }

    [Fact]
    public async Task should_return_the_refusal_when_a_time_job_update_has_no_job_or_no_scheduled_time()
    {
        var undated = _TimeJob();
        undated.ScheduledAt = null;

        _ShouldHaveFailed(await TimeJobs.UpdateAsync(null!, AbortToken), "Job must not be null!");
        _ShouldHaveFailed(await TimeJobs.UpdateBatchAsync([null!], AbortToken), "Job must not be null!");
        _ShouldHaveFailed(await TimeJobs.UpdateAsync(undated, AbortToken), "Job ScheduledAt must not be null!");
        _ShouldHaveFailed(await TimeJobs.UpdateBatchAsync([undated], AbortToken), "Job ScheduledAt must not be null!");
        _ShouldHaveWrittenNothing();
    }

    [Fact]
    public async Task should_return_the_refusal_when_a_time_job_update_has_negative_retries_on_root_or_child()
    {
        var negativeRoot = _TimeJob();
        negativeRoot.Retries = -1;

        var negativeChild = _TimeJob();
        var child = _TimeJob();
        child.Retries = -2;
        negativeChild.Children.Add(child);

        var valid = _TimeJob();

        _ShouldHaveFailed(await TimeJobs.UpdateAsync(negativeRoot, AbortToken), "*Retries must be >= 0*");
        _ShouldHaveFailed(await TimeJobs.UpdateAsync(negativeChild, AbortToken), "*Retries must be >= 0*");
        _ShouldHaveFailed(await TimeJobs.UpdateBatchAsync([valid, negativeRoot], AbortToken), "*Retries must be >= 0*");
        _ShouldHaveFailed(
            await TimeJobs.UpdateBatchAsync([valid, negativeChild], AbortToken),
            "*Retries must be >= 0*"
        );
        _ShouldHaveWrittenNothing();
    }

    [Fact]
    public async Task should_return_the_refusal_when_a_cron_update_has_negative_retries()
    {
        var negativeCron = _CronJob(_Function);
        negativeCron.Retries = -1;
        var validCron = _CronJob(_Function);

        _ShouldHaveFailed(await CronJobs.UpdateAsync(negativeCron, AbortToken), "*Retries must be >= 0*");
        _ShouldHaveFailed(
            await CronJobs.UpdateBatchAsync([validCron, negativeCron], AbortToken),
            "*Retries must be >= 0*"
        );
        _ShouldHaveWrittenNothing();
    }

    [Fact]
    public async Task should_return_the_refusal_when_a_cron_update_names_an_unregistered_function()
    {
        _ShouldHaveFailed(await CronJobs.UpdateAsync(_CronJob("unknown-fn"), AbortToken), _Unregistered);
        _ShouldHaveFailed(await CronJobs.UpdateBatchAsync([_CronJob("unknown-fn")], AbortToken), _Unregistered);
        _ShouldHaveWrittenNothing();
    }

    [Fact]
    public async Task should_return_every_refusal_when_a_cron_batch_update_has_several_bad_definitions()
    {
        var tenanted = _CronJob(_Function);
        tenanted.TenantId = "t1";

        var result = await CronJobs.UpdateBatchAsync([_CronJob("unknown-fn"), tenanted], AbortToken);

        result
            .Exception.Should()
            .BeOfType<JobValidationException>()
            .Which.Errors.Should()
            .Equal(_Unregistered, JobTenantValidation.CronSystemScopeMessage);
        _ShouldHaveWrittenNothing();
    }

    [Fact]
    public async Task should_return_the_refusal_when_a_cron_batch_update_names_a_definition_that_is_not_stored()
    {
        _persistence
            .GetCronJobsAsync(Arg.Any<Expression<Func<CronJobEntity, bool>>>(), Arg.Any<CancellationToken>())
            .Returns([]);
        var missing = _CronJob(_Function);
        missing.Id = Guid.Parse("0198f3a0-0000-7000-8000-000000000001");

        var result = await CronJobs.UpdateBatchAsync([missing], AbortToken);

        _ShouldHaveFailed(result, $"Cannot find cron job with id {missing.Id}");
        _ShouldHaveWrittenNothing();
    }

    [Fact]
    public async Task should_return_the_store_failure_when_a_cron_update_cannot_read_its_definition()
    {
        var failure = new TimeoutException("The store did not answer.");
        _persistence.GetCronJobByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).ThrowsAsync(failure);
        _persistence
            .GetCronJobsAsync(Arg.Any<Expression<Func<CronJobEntity, bool>>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(failure);

        var updated = await CronJobs.UpdateAsync(_CronJob(_Function), AbortToken);
        var updatedBatch = await CronJobs.UpdateBatchAsync([_CronJob(_Function)], AbortToken);

        updated.Exception.Should().BeSameAs(failure);
        updatedBatch.Exception.Should().BeSameAs(failure);
        _ShouldHaveWrittenNothing();
    }

    [Fact]
    public async Task should_refuse_batch_adds_when_schedule_middleware_rewrites_function_to_unregistered_name()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_time);
        services.AddSingleton<RewritingFunctionScheduleMiddleware>();
        services.AddHeadlessJobs(options =>
        {
            options.AddModule<BatchValidationTestModule>();
            options.DisableBackgroundServices();
            options.DisableStartupInitialization();
            options.Tune(_Function, tune => tune.UseScheduleMiddleware<RewritingFunctionScheduleMiddleware>());
        });

        await using var sp = services.BuildServiceProvider();
        var timeJobs = sp.GetRequiredService<ITimeJobManager>();
        var cronJobs = sp.GetRequiredService<ICronJobManager>();
        var store = sp.GetRequiredService<IJobPersistenceProvider>();

        var timeAdd = () => timeJobs.AddBatchAsync([_TimeJob(_Function)], AbortToken);
        var cronAdd = () => cronJobs.AddBatchAsync([_CronJob(_Function)], AbortToken);

        (await timeAdd.Should().ThrowAsync<JobValidationException>())
            .Which.Errors.Should()
            .Contain(e => e.Contains("unknown-fn", StringComparison.Ordinal));
        (await cronAdd.Should().ThrowAsync<JobValidationException>())
            .Which.Errors.Should()
            .Contain(e => e.Contains("unknown-fn", StringComparison.Ordinal));
        (await store.GetTimeJobsAsync(static _ => true, AbortToken)).Should().BeEmpty();
        (await store.GetCronJobsAsync(static _ => true, AbortToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_aggregate_unknown_function_and_schedule_pipeline_errors_in_cron_batch_add()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_time);
        services.AddSingleton<RejectingBatchScheduleMiddleware>();
        services.AddHeadlessJobs(options =>
        {
            options.AddModule<BatchValidationTestModule>();
            options.DisableBackgroundServices();
            options.DisableStartupInitialization();
            options.Tune(_Function, tune => tune.UseScheduleMiddleware<RejectingBatchScheduleMiddleware>());
        });

        await using var sp = services.BuildServiceProvider();
        var cronJobs = sp.GetRequiredService<ICronJobManager>();
        var store = sp.GetRequiredService<IJobPersistenceProvider>();

        var unknown = _CronJob("unknown-fn");
        var rejectedByPipeline = _CronJob(_Function);

        var add = () => cronJobs.AddBatchAsync([unknown, rejectedByPipeline], AbortToken);

        var exception = (await add.Should().ThrowAsync<JobValidationException>()).Which;
        exception.Errors.Should().HaveCount(2);
        exception.Errors.Should().Contain(e => e.Contains("unknown-fn", StringComparison.Ordinal));
        exception.Errors.Should().Contain(e => e.Contains("Refused by pipeline", StringComparison.Ordinal));
        (await store.GetCronJobsAsync(static _ => true, AbortToken)).Should().BeEmpty();
    }

    private sealed class BatchValidationTestModule : IJobsModule
    {
        static void IJobsModule.Register(JobsCatalogBuilder catalog)
        {
            catalog.AddFunctions(
                new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
                {
                    [_Function] = new()
                    {
                        CronExpression = string.Empty,
                        Priority = JobPriority.Normal,
                        Delegate = (_, _, _) => Task.FromResult(Result.Success),
                        MaxConcurrency = 0,
                        FailurePolicy = static () => new NoRetryFailurePolicy(),
                    },
                }
            );
            catalog.AddDescriptors(
                new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
                {
                    [_Function] = new(_Function, null, string.Empty, JobPriority.Normal, 0),
                }
            );
        }
    }

    private sealed class RewritingFunctionScheduleMiddleware : IJobScheduleMiddleware
    {
        public Task InvokeAsync(
            JobScheduleContext context,
            JobScheduleNext next,
            CancellationToken cancellationToken = default
        )
        {
            context.Job.Function = "unknown-fn";
            return next(cancellationToken);
        }
    }

    private sealed class RejectingBatchScheduleMiddleware : IJobScheduleMiddleware
    {
        public Task InvokeAsync(
            JobScheduleContext context,
            JobScheduleNext next,
            CancellationToken cancellationToken = default
        ) => throw new JobValidationException("Refused by pipeline");
    }

    private static void _ShouldHaveFailed<T>(JobResult<T> result, string expectedMessage)
        where T : class
    {
        result.IsSucceeded.Should().BeFalse();
        result.Exception.Should().BeOfType<JobValidationException>().Which.Message.Should().Match(expectedMessage);
    }

    private void _ShouldHaveWrittenNothing()
    {
        _persistence
            .ReceivedCalls()
            .Select(call => call.GetMethodInfo().Name)
            .Should()
            .OnlyContain(name => name.StartsWith("Get", StringComparison.Ordinal), "a refused job reaches no write");
    }

    private static TimeJobEntity _TimeJob(string function = _Function) =>
        new()
        {
            Function = function,
            ScheduledAt = new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero),
            Children = [],
        };

    private static CronJobEntity _CronJob(
        string function,
        string expression = "0 0 * * * *",
        string? timeZoneId = null
    ) =>
        new()
        {
            Function = function,
            Expression = expression,
            TimeZoneId = timeZoneId,
        };
}
