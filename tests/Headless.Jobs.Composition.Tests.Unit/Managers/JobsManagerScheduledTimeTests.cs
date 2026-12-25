// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Managers;
using Headless.Jobs.Provider;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Managers;

/// <summary>
/// A scheduled time names one instant whatever offset the caller wrote, and neither the host's zone nor the scheduler's
/// moves it. Every write stores it in UTC, for the root and for each timed step under it.
/// </summary>
[Collection(HostZoneCollection.Name)]
public sealed class JobsManagerScheduledTimeTests : TestBase
{
    private const string _Function = "orders.report";

    private static readonly DateTimeOffset _NineAtPlusTwo = new(2027, 1, 10, 9, 0, 0, TimeSpan.FromHours(2));
    private static readonly DateTimeOffset _SevenUtc = new(2027, 1, 10, 7, 0, 0, TimeSpan.Zero);

    private readonly JobsPostCommitSignalService _signals;
    private readonly JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity> _store;
    private readonly ITimeJobManager<TimeJobEntity> _manager;

    public JobsManagerScheduledTimeTests()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(time);
        services.AddHeadlessGuidGenerator();
        services.AddSingleton(new SchedulerOptionsBuilder { NodeId = "node-a" });
        _store = new JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>(services.BuildServiceProvider());
        _signals = new JobsPostCommitSignalService(
            TestActivationBarrier.Opened(),
            time,
            NullLogger<JobsPostCommitSignalService>.Instance
        );
        _manager = new JobsManagerFacade<TimeJobEntity, CronJobEntity>(
            new JobsManager<TimeJobEntity, CronJobEntity>(
                _store,
                Substitute.For<IJobsHostScheduler>(),
                time,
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
                                Delegate = (_, _, _) => Task.CompletedTask,
                                MaxConcurrency = 0,
                            }
                        ),
                    ],
                    [],
                    []
                ),
                NullLogger<JobsManager<TimeJobEntity, CronJobEntity>>.Instance
            )
        );
    }

    protected override ValueTask DisposeAsyncCore()
    {
        _signals.Dispose();

        return base.DisposeAsyncCore();
    }

    [Theory]
    [InlineData(HostZone.Cairo)]
    [InlineData(HostZone.NewYork)]
    public async Task an_added_job_and_its_timed_steps_keep_their_instants(string hostZone)
    {
        // given
        using var zone = new HostZone(hostZone);
        var single = _Chain();
        var batched = _Chain();

        // when
        await _manager.AddAsync(single, AbortToken);
        await _manager.AddBatchAsync([batched], AbortToken);

        // then
        foreach (var id in (Guid[])[single.Id, batched.Id])
        {
            var root = await _store.GetTimeJobByIdAsync(id, AbortToken);
            _ShouldBeStoredAs(root!.ScheduledAt, _SevenUtc);
            var step = root.Children.Should().ContainSingle().Subject;
            _ShouldBeStoredAs(step.ScheduledAt, _SevenUtc.AddHours(1));
            _ShouldBeStoredAs(step.Children.Should().ContainSingle().Subject.ScheduledAt, _SevenUtc.AddHours(2));
        }
    }

    [Theory]
    [InlineData(HostZone.Cairo)]
    [InlineData(HostZone.NewYork)]
    public async Task an_updated_job_keeps_the_new_instant(string hostZone)
    {
        // given
        using var zone = new HostZone(hostZone);
        var single = _Job(_SevenUtc.AddDays(-1));
        var batched = _Job(_SevenUtc.AddDays(-1));
        await _manager.AddBatchAsync([single, batched], AbortToken);
        single.ScheduledAt = _NineAtPlusTwo;
        batched.ScheduledAt = _NineAtPlusTwo;

        // when
        var updated = await _manager.UpdateAsync(single, AbortToken);
        var updatedBatch = await _manager.UpdateBatchAsync([batched], AbortToken);

        // then
        updated.IsSucceeded.Should().BeTrue();
        updatedBatch.IsSucceeded.Should().BeTrue();
        _ShouldBeStoredAs((await _store.GetTimeJobByIdAsync(single.Id, AbortToken))!.ScheduledAt, _SevenUtc);
        _ShouldBeStoredAs((await _store.GetTimeJobByIdAsync(batched.Id, AbortToken))!.ScheduledAt, _SevenUtc);
    }

    private static void _ShouldBeStoredAs(DateTimeOffset? stored, DateTimeOffset instant)
    {
        stored.Should().Be(instant);
        stored!.Value.Offset.Should().Be(TimeSpan.Zero);
    }

    // The steps are one and two hours after the root, each written with an offset of its own.
    private static TimeJobEntity _Chain()
    {
        var last = _Job(_NineAtPlusTwo.AddHours(2).ToOffset(TimeSpan.FromHours(-12)));
        last.RunCondition = RunCondition.OnSuccess;
        var step = _Job(_NineAtPlusTwo.AddHours(1).ToOffset(TimeSpan.FromMinutes(330)));
        step.RunCondition = RunCondition.OnSuccess;
        step.Children.Add(last);
        var root = _Job(_NineAtPlusTwo);
        root.Children.Add(step);

        return root;
    }

    private static TimeJobEntity _Job(DateTimeOffset scheduledAt) =>
        new() { Function = _Function, ScheduledAt = scheduledAt };
}
