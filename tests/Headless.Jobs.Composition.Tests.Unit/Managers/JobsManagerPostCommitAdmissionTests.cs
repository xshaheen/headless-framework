// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless;
using Headless.Checks;
using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Managers;
using Headless.Jobs.Provider;
using Headless.Reliability;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Managers;

/// <summary>
/// Once an add or run-now write commits, immediate claim, dispatch, and dashboard notifications are best-effort:
/// none of them may report the committed enqueue as failed, and any unstarted work wakes the scheduler.
/// </summary>
public sealed class JobsManagerPostCommitAdmissionTests : TestBase
{
    private const string _JobFunction = "post-commit-admission.job";
    private const string _CronFunction = "post-commit-admission.cron";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task should_return_the_stored_job_and_wake_the_scheduler_when_single_add_claim_throws()
    {
        var boom = new InvalidOperationException("transient claim error");
        await using var host = _CreateHost(
            onQueueImmediateTimeJobs: (_, _, _) => Task.FromException<TimeJobEntity[]>(boom)
        );
        var entity = _DueTimeJob();

        var added = await host.TimeJobs.AddAsync(entity, AbortToken);

        added.Id.Should().Be(entity.Id);
        (await host.InnerStore.GetTimeJobsAsync(null, AbortToken)).Should().ContainSingle(job => job.Id == added.Id);
        host.HostScheduler.Received(1).Restart();
        await host.Notification.Received(1).AddTimeJobNotifyAsync(entity.Id);
        host.ManagerLogger.Entries.Should()
            .ContainSingle(entry => entry.Level == LogLevel.Warning && entry.Exception == boom);
    }

    [Fact]
    public async Task should_return_the_stored_job_and_wake_the_scheduler_when_idempotent_add_claim_throws()
    {
        var boom = new InvalidOperationException("transient claim error");
        await using var host = _CreateHost(
            onQueueImmediateTimeJobs: (_, _, _) => Task.FromException<TimeJobEntity[]>(boom)
        );
        var entity = _DueTimeJob();

        var added = await host.TimeJobs.AddIdempotentAsync(entity, "idem-key-1", TimeSpan.FromMinutes(5), AbortToken);

        added.Id.Should().Be(entity.Id);
        (await host.InnerStore.GetTimeJobsAsync(null, AbortToken)).Should().ContainSingle(job => job.Id == added.Id);
        host.HostScheduler.Received(1).Restart();
        host.ManagerLogger.Entries.Should()
            .ContainSingle(entry => entry.Level == LogLevel.Warning && entry.Exception == boom);
    }

    [Fact]
    public async Task should_return_the_stored_jobs_and_wake_the_scheduler_when_batch_add_claim_throws()
    {
        var boom = new InvalidOperationException("transient claim error");
        await using var host = _CreateHost(
            onQueueImmediateTimeJobs: (_, _, _) => Task.FromException<TimeJobEntity[]>(boom)
        );
        List<TimeJobEntity> batch = [_DueTimeJob(), _DueTimeJob()];

        var added = await host.TimeJobs.AddBatchAsync(batch, AbortToken);

        added.Should().HaveCount(2);
        (await host.InnerStore.GetTimeJobsAsync(null, AbortToken))
            .Select(job => job.Id)
            .Should()
            .BeEquivalentTo(added.Select(job => job.Id));
        host.HostScheduler.Received(1).Restart();
        host.ManagerLogger.Entries.Should()
            .ContainSingle(entry => entry.Level == LogLevel.Warning && entry.Exception == boom);
    }

    [Fact]
    public async Task should_return_the_stored_workflow_and_wake_the_scheduler_when_workflow_claim_throws()
    {
        var boom = new InvalidOperationException("transient claim error");
        await using var host = _CreateHost(
            onQueueImmediateTimeJobs: (_, _, _) => Task.FromException<TimeJobEntity[]>(boom)
        );
        var workflow = JobWorkflow.Start<AdmissionStepJob>().Build();

        var rootId = await host.Scheduler.EnqueueAsync(workflow, AbortToken);

        var stored = await host.InnerStore.GetTimeJobsAsync(null, AbortToken);
        stored.Should().ContainSingle(job => job.Id == rootId && job.Function == _JobFunction);
        host.HostScheduler.Received(1).Restart();
        host.ManagerLogger.Entries.Should()
            .ContainSingle(entry => entry.Level == LogLevel.Warning && entry.Exception == boom);
    }

    [Fact]
    public async Task should_return_the_stored_occurrence_and_wake_the_scheduler_when_run_now_claim_throws()
    {
        var boom = new InvalidOperationException("transient claim error");
        await using var host = _CreateHost(
            onQueueImmediateCronOccurrences: (_, _, _) =>
                Task.FromException<CronJobOccurrenceEntity<CronJobEntity>[]>(boom)
        );
        var cron = _CronJob();
        await host.InnerStore.InsertCronJobsAsync([cron], AbortToken);

        var occurrenceId = await host.DashboardWriter.RunCronJobNowAsync(cron.Id, AbortToken);

        var stored = await host.InnerStore.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cron.Id, AbortToken);
        stored.Should().ContainSingle(occ => occ.Id == occurrenceId);
        host.HostScheduler.Received(1).Restart();
        host.DashboardLogger.Entries.Should()
            .ContainSingle(entry => entry.Level == LogLevel.Warning && entry.Exception == boom);
    }

    [Fact]
    public async Task should_return_the_stored_job_claim_with_uncancellable_token_and_wake_scheduler_when_caller_cancels_on_commit()
    {
        using var callerCts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        CancellationToken? observedClaimToken = null;
        CancellationToken? observedDispatchToken = null;

        await using var host = _CreateHost(
            afterTimeJobInsert: () => callerCts.Cancel(),
            onQueueImmediateTimeJobs: (_, ct, proceed) =>
            {
                observedClaimToken = ct;
                return proceed();
            },
            onDispatch: (_, ct) =>
            {
                observedDispatchToken = ct;
                return Task.CompletedTask;
            }
        );

        var entity = _DueTimeJob();
        var added = await host.TimeJobs.AddAsync(entity, callerCts.Token);

        added.Id.Should().Be(entity.Id);
        (await host.InnerStore.GetTimeJobsAsync(null, AbortToken)).Should().ContainSingle(job => job.Id == added.Id);
        observedClaimToken.Should().NotBeNull();
        observedClaimToken!.Value.CanBeCanceled.Should().BeFalse();
        observedDispatchToken.Should().NotBeNull();
        observedDispatchToken!.Value.IsCancellationRequested.Should().BeTrue();
        host.HostScheduler.Received(1).Restart();
    }

    [Fact]
    public async Task should_return_the_stored_occurrence_claim_with_uncancellable_token_and_wake_scheduler_when_run_now_cancels_on_commit()
    {
        using var callerCts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        CancellationToken? observedClaimToken = null;

        await using var host = _CreateHost(
            afterRunNowInsert: () => callerCts.Cancel(),
            onQueueImmediateCronOccurrences: (_, ct, proceed) =>
            {
                observedClaimToken = ct;
                return proceed();
            },
            onDispatch: (_, _) => Task.CompletedTask
        );
        var cron = _CronJob();
        await host.InnerStore.InsertCronJobsAsync([cron], AbortToken);

        var occurrenceId = await host.DashboardWriter.RunCronJobNowAsync(cron.Id, callerCts.Token);

        var stored = await host.InnerStore.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cron.Id, AbortToken);
        stored.Should().ContainSingle(occ => occ.Id == occurrenceId);
        observedClaimToken.Should().NotBeNull();
        observedClaimToken!.Value.CanBeCanceled.Should().BeFalse();
        host.HostScheduler.Received(1).Restart();
    }

    [Fact]
    public async Task should_return_the_stored_jobs_when_add_notifications_throw_and_continue_cron_batch_notifications()
    {
        var timeBoom = new InvalidOperationException("time notify failed");
        var cronBoom = new InvalidOperationException("cron notify failed");
        await using var host = _CreateHost();

        host.Notification.AddTimeJobNotifyAsync(Arg.Any<Guid>()).Returns(Task.FromException(timeBoom));
        host.Notification.AddTimeJobsBatchNotifyAsync().Returns(Task.FromException(timeBoom));

        var singleTime = await host.TimeJobs.AddAsync(_DueTimeJob(), AbortToken);
        var batchTime = await host.TimeJobs.AddBatchAsync([_DueTimeJob(), _DueTimeJob()], AbortToken);

        singleTime.Id.Should().NotBeEmpty();
        batchTime.Should().HaveCount(2);

        var cron1 = _CronJob();
        var cron2 = _CronJob();
        var cron3 = _CronJob();
        List<object> notifiedCronJobs = [];
        host.Notification.AddCronJobNotifyAsync(Arg.Any<object>())
            .Returns(call =>
            {
                var arg = call.Arg<object>();
                notifiedCronJobs.Add(arg);
                if (ReferenceEquals(arg, cron1))
                {
                    return Task.FromException(cronBoom);
                }

                return Task.CompletedTask;
            });

        var singleCron = await host.CronJobs.AddAsync(_CronJob(), AbortToken);
        singleCron.Id.Should().NotBeEmpty();

        var batchCron = await host.CronJobs.AddBatchAsync([cron1, cron2, cron3], AbortToken);

        batchCron.Should().HaveCount(3);
        notifiedCronJobs.Should().Contain(cron2).And.Contain(cron3);
        host.ManagerLogger.Entries.Should()
            .Contain(entry => entry.Level == LogLevel.Warning && entry.Exception == timeBoom);
        host.ManagerLogger.Entries.Should()
            .Contain(entry => entry.Level == LogLevel.Warning && entry.Exception == cronBoom);
    }

    private TestHost _CreateHost(
        Action? afterTimeJobInsert = null,
        Action? afterRunNowInsert = null,
        Func<Guid[], CancellationToken, Func<Task<TimeJobEntity[]>>, Task<TimeJobEntity[]>>? onQueueImmediateTimeJobs =
            null,
        Func<
            Guid[],
            CancellationToken,
            Func<Task<CronJobOccurrenceEntity<CronJobEntity>[]>>,
            Task<CronJobOccurrenceEntity<CronJobEntity>[]>
        >? onQueueImmediateCronOccurrences = null,
        Func<JobExecutionState[], CancellationToken, Task>? onDispatch = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_time);
        services.AddHeadlessJobs(jobs => jobs.DisableBackgroundServices().AddModule<AdmissionTestJobs>());

        services.AddSingleton<JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        services.AddSingleton<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>(sp =>
            InterceptingStoreProxy.Create(
                sp.GetRequiredService<JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>>(),
                afterTimeJobInsert,
                afterRunNowInsert,
                onQueueImmediateTimeJobs,
                onQueueImmediateCronOccurrences
            )
        );

        var hostScheduler = Substitute.For<IJobsHostScheduler>();
        var notification = Substitute.For<IJobsNotificationHubSender>();
        var dispatcher = Substitute.For<IJobsDispatcher>();
        dispatcher.IsEnabled.Returns(true);
        dispatcher
            .DispatchAsync(
                Arg.Any<JobExecutionState[]?>(),
                Arg.Any<Action<JobExecutionState>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                var states = call.Arg<JobExecutionState[]?>() ?? [];
                var ct = call.Arg<CancellationToken>();
                return onDispatch is not null ? onDispatch(states, ct) : Task.CompletedTask;
            });

        var managerLogger = new CapturingLogger<JobsManager<TimeJobEntity, CronJobEntity>>();
        var dashboardLogger = new CapturingLogger<JobsDashboardBackend<TimeJobEntity, CronJobEntity>>();

        services.AddSingleton(hostScheduler);
        services.AddSingleton(notification);
        services.AddSingleton(dispatcher);
        services.AddSingleton<ILogger<JobsManager<TimeJobEntity, CronJobEntity>>>(managerLogger);
        services.AddSingleton<ILogger<JobsDashboardBackend<TimeJobEntity, CronJobEntity>>>(dashboardLogger);

        var provider = services.BuildServiceProvider();
        return new TestHost(
            provider,
            provider.GetRequiredService<JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>>(),
            hostScheduler,
            notification,
            managerLogger,
            dashboardLogger
        );
    }

    private static TimeJobEntity _DueTimeJob() => new() { Function = _JobFunction, Children = [] };

    private static CronJobEntity _CronJob() => new() { Function = _CronFunction, Expression = "0 0 * * * *" };

    private sealed class TestHost(
        ServiceProvider services,
        JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity> innerStore,
        IJobsHostScheduler hostScheduler,
        IJobsNotificationHubSender notification,
        CapturingLogger<JobsManager<TimeJobEntity, CronJobEntity>> managerLogger,
        CapturingLogger<JobsDashboardBackend<TimeJobEntity, CronJobEntity>> dashboardLogger
    ) : IAsyncDisposable
    {
        public JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity> InnerStore { get; } = innerStore;
        public IJobsHostScheduler HostScheduler { get; } = hostScheduler;
        public IJobsNotificationHubSender Notification { get; } = notification;
        public CapturingLogger<JobsManager<TimeJobEntity, CronJobEntity>> ManagerLogger { get; } = managerLogger;
        public CapturingLogger<JobsDashboardBackend<TimeJobEntity, CronJobEntity>> DashboardLogger { get; } =
            dashboardLogger;

        public ITimeJobManager<TimeJobEntity> TimeJobs => services.GetRequiredService<ITimeJobManager<TimeJobEntity>>();
        public ICronJobManager<CronJobEntity> CronJobs => services.GetRequiredService<ICronJobManager<CronJobEntity>>();
        public IJobScheduler Scheduler => services.GetRequiredService<IJobScheduler>();
        public IJobsDashboardWriter DashboardWriter => services.GetRequiredService<IJobsDashboardWriter>();

        public ValueTask DisposeAsync() => services.DisposeAsync();
    }

    private sealed class AdmissionStepJob : IJob
    {
        public ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }

    private sealed class AdmissionTestJobs : IJobsModule
    {
        private AdmissionTestJobs() { }

        static void IJobsModule.Register(JobsCatalogBuilder catalog)
        {
            catalog.AddFunctions(
                new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
                {
                    [_JobFunction] = _Registration(typeof(AdmissionStepJob)),
                    [_CronFunction] = _Registration(jobType: null),
                }
            );
            catalog.AddDescriptors(
                new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
                {
                    [_JobFunction] = new(_JobFunction, null, string.Empty, JobPriority.Normal, 0),
                    [_CronFunction] = new(_CronFunction, null, string.Empty, JobPriority.Normal, 0),
                }
            );
        }

        private static JobFunctionRegistration _Registration(Type? jobType) =>
            new()
            {
                CronExpression = string.Empty,
                Priority = JobPriority.Normal,
                Delegate = static (_, _, _) => Task.CompletedTask,
                MaxConcurrency = 0,
                JobType = jobType,
                FailurePolicy = static () => new NoRetryFailurePolicy(),
            };
    }

    internal interface IInterceptedJobsStore
        : IJobPersistenceProvider<TimeJobEntity, CronJobEntity>,
            IJobImmediateAdmission<CronJobEntity>;

#pragma warning disable CA1852 // Cannot seal: DispatchProxy subclasses this type when the proxy is created.
    internal class InterceptingStoreProxy : DispatchProxy
#pragma warning restore CA1852
    {
        private JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity> _inner = null!;
        private Action? _afterTimeJobInsert;
        private Action? _afterRunNowInsert;
        private Func<
            Guid[],
            CancellationToken,
            Func<Task<TimeJobEntity[]>>,
            Task<TimeJobEntity[]>
        >? _onQueueImmediateTimeJobs;
        private Func<
            Guid[],
            CancellationToken,
            Func<Task<CronJobOccurrenceEntity<CronJobEntity>[]>>,
            Task<CronJobOccurrenceEntity<CronJobEntity>[]>
        >? _onQueueImmediateCronOccurrences;

        public static IInterceptedJobsStore Create(
            JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity> inner,
            Action? afterTimeJobInsert,
            Action? afterRunNowInsert,
            Func<
                Guid[],
                CancellationToken,
                Func<Task<TimeJobEntity[]>>,
                Task<TimeJobEntity[]>
            >? onQueueImmediateTimeJobs,
            Func<
                Guid[],
                CancellationToken,
                Func<Task<CronJobOccurrenceEntity<CronJobEntity>[]>>,
                Task<CronJobOccurrenceEntity<CronJobEntity>[]>
            >? onQueueImmediateCronOccurrences
        )
        {
            var proxy = Create<IInterceptedJobsStore, InterceptingStoreProxy>();
            var typed = (InterceptingStoreProxy)(object)proxy;
            typed._inner = inner;
            typed._afterTimeJobInsert = afterTimeJobInsert;
            typed._afterRunNowInsert = afterRunNowInsert;
            typed._onQueueImmediateTimeJobs = onQueueImmediateTimeJobs;
            typed._onQueueImmediateCronOccurrences = onQueueImmediateCronOccurrences;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Argument.IsNotNull(targetMethod);
            args ??= [];

            if (
                string.Equals(
                    targetMethod.Name,
                    nameof(IJobImmediateAdmission<>.QueueImmediateTimeJobsAsync),
                    StringComparison.Ordinal
                )
            )
            {
                var ids = (Guid[])args[0]!;
                var ct = (CancellationToken)args[1]!;
                Task<TimeJobEntity[]> proceed() =>
                    ((IJobImmediateAdmission<CronJobEntity>)_inner).QueueImmediateTimeJobsAsync(ids, ct);

                return _onQueueImmediateTimeJobs is not null ? _onQueueImmediateTimeJobs(ids, ct, proceed) : proceed();
            }

            if (
                string.Equals(
                    targetMethod.Name,
                    nameof(IJobImmediateAdmission<>.QueueImmediateCronOccurrencesAsync),
                    StringComparison.Ordinal
                )
            )
            {
                var ids = (Guid[])args[0]!;
                var ct = (CancellationToken)args[1]!;
                Task<CronJobOccurrenceEntity<CronJobEntity>[]> proceed() =>
                    ((IJobImmediateAdmission<CronJobEntity>)_inner).QueueImmediateCronOccurrencesAsync(ids, ct);

                return _onQueueImmediateCronOccurrences is not null
                    ? _onQueueImmediateCronOccurrences(ids, ct, proceed)
                    : proceed();
            }

            var result = targetMethod.Invoke(_inner, args);

            if (
                _afterTimeJobInsert is not null
                && string.Equals(
                    targetMethod.Name,
                    nameof(IJobPersistenceProvider<,>.AddTimeJobsAsync),
                    StringComparison.Ordinal
                )
            )
            {
                return _WrapTask(result, _afterTimeJobInsert);
            }

            if (
                _afterRunNowInsert is not null
                && string.Equals(
                    targetMethod.Name,
                    nameof(IJobPersistenceProvider<,>.InsertRunNowCronJobOccurrenceAsync),
                    StringComparison.Ordinal
                )
            )
            {
                return _WrapTask(result, _afterRunNowInsert);
            }

            return result;
        }

        private static object? _WrapTask(object? result, Action after) =>
            result switch
            {
                Task<TimeJobDueTimeSeedResult> typed => _ContinueWithAsync(typed, after),
                Task<DateTimeOffset> typed => _ContinueWithAsync(typed, after),
                Task plain => _ContinueWithAsync(plain, after),
                _ => result,
            };

        private static async Task _ContinueWithAsync(Task task, Action after)
        {
            await task.ConfigureAwait(false);
            after();
        }

        private static async Task<T> _ContinueWithAsync<T>(Task<T> task, Action after)
        {
            var value = await task.ConfigureAwait(false);
            after();
            return value;
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, int EventId, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            Entries.Add((logLevel, eventId.Id, exception));
        }
    }
}
