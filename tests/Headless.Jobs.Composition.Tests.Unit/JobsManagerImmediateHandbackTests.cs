// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Managers;
using Headless.Jobs.Provider;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>
/// A claim can outlive the caller's token, so the dispatcher may hand a claimed row back instead of starting it. The
/// manager then has to wake the scheduler, or the row waits for the fallback poll.
/// </summary>
public sealed class JobsManagerImmediateHandbackTests : TestBase
{
    private const string _Function = "handback-fn";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly IJobsHostScheduler _scheduler = Substitute.For<IJobsHostScheduler>();
    private readonly IJobsDispatcher _dispatcher = Substitute.For<IJobsDispatcher>();
    private readonly JobsPostCommitSignalService _signals;
    private readonly ITimeJobManager<TimeJobEntity> _manager;

    public JobsManagerImmediateHandbackTests()
    {
        _dispatcher.IsEnabled.Returns(true);
        _signals = new JobsPostCommitSignalService(
            TestActivationBarrier.Opened(),
            _time,
            Substitute.For<ILogger<JobsPostCommitSignalService>>()
        );
        var guids = new SequentialGuidGenerator(SequentialGuidType.Version7);
        _manager = new JobsManagerFacade<TimeJobEntity, CronJobEntity>(
            new JobsManager<TimeJobEntity, CronJobEntity>(
                new JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>(_Services(_time)),
                _scheduler,
                _time,
                guids,
                Substitute.For<IJobsNotificationHubSender>(),
                new JobsExecutionContext(),
                _dispatcher,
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
                                Delegate = (_, _, _) => Task.CompletedTask,
                                MaxConcurrency = 0,
                            }
                        ),
                    ],
                    [],
                    []
                ),
                Substitute.For<ILogger<JobsManager<TimeJobEntity, CronJobEntity>>>()
            )
        );
    }

    private static ServiceProvider _Services(TimeProvider time)
    {
        var services = new ServiceCollection();
        services.AddSingleton(time);
        services.AddHeadlessGuidGenerator();
        services.AddSingleton(new SchedulerOptionsBuilder { NodeId = "node-a@incarnation" });

        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task scheduler_restarts_when_the_dispatcher_hands_a_claimed_job_back(bool starts, int restarts)
    {
        var claimed = _SetupDispatcher(starts);

        await _manager.AddAsync(new TimeJobEntity { Id = Guid.NewGuid(), Function = _Function }, AbortToken);

        claimed().Should().Be(1);
        _scheduler.Received(restarts).Restart();
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task scheduler_restarts_when_the_dispatcher_hands_a_dashboard_run_now_back(bool starts, int restarts)
    {
        var claimed = _SetupDispatcher(starts);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_time);
        services.AddHeadlessJobs(options => options.DisableBackgroundServices());
        await using var provider = services.BuildServiceProvider();
        var definition = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = _Function,
            Expression = "0 0 12 * * *",
        };
        await provider
            .GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>()
            .InsertCronJobsAsync([definition], AbortToken);
        var dashboard = new JobsDashboardBackend<TimeJobEntity, CronJobEntity>(
            new Substitutes(provider, _dispatcher, _scheduler)
        );

        await dashboard.RunCronJobNowAsync(definition.Id, AbortToken);

        claimed().Should().Be(1);
        _scheduler.Received(restarts).Restart();
    }

    // Returns how many claimed rows reached the dispatcher.
    private Func<int> _SetupDispatcher(bool starts)
    {
        var claimed = 0;
        _dispatcher
            .DispatchAsync(default!, default, default)
            .ReturnsForAnyArgs(call =>
            {
                var contexts = call.ArgAt<JobExecutionState[]>(0);
                claimed += contexts.Length;

                if (starts)
                {
                    var admitted = call.ArgAt<Action<JobExecutionState>?>(1);

                    foreach (var context in contexts)
                    {
                        admitted?.Invoke(context);
                    }
                }

                return Task.CompletedTask;
            });

        return () => claimed;
    }

    protected override ValueTask DisposeAsyncCore()
    {
        _signals.Dispose();

        return base.DisposeAsyncCore();
    }

    private sealed class Substitutes(IServiceProvider inner, IJobsDispatcher dispatcher, IJobsHostScheduler scheduler)
        : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(IJobsDispatcher) ? dispatcher
            : serviceType == typeof(IJobsHostScheduler) ? scheduler
            : inner.GetService(serviceType);
    }
}
