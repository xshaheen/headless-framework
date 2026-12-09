// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Fencing;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Instrumentation;
using Headless.Jobs.Internal;
using Headless.Jobs.JobsThreadPool;
using Headless.Jobs.Managers;
using Headless.Jobs.Provider;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>
/// One clock domain for the wake/restart path (#818). Every due instant the scheduler arbitrates is a STORE instant;
/// the calling node's clock only measures how long to sleep, and it enters at exactly one place.
/// </summary>
/// <remarks>
/// The defect these pin: a store-derived duration folded into a node-domain deadline. On a node whose clock lags the
/// store by an hour, a 12:30 wake was recorded as 11:30, so a job enqueued for 12:05 looked LATER than the planned
/// wake and did not interrupt the sleep — it ran late or fell into misfire recovery instead. Fixing only the duration
/// or only the seeding leaves the mismatch reachable, which is why both land together.
/// </remarks>
public sealed class JobsWakeClockDomainTests : TestBase
{
    public sealed class FakeTimeJob : TimeJobEntity<FakeTimeJob>;

    public sealed class FakeCronJob : CronJobEntity;

    // The node lags the store by one hour. Every assertion below fails under node-clock arithmetic by exactly that.
    private static readonly DateTime _StoreNow = new(2026, 8, 15, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime _NodeNow = new(2026, 8, 15, 11, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(30, 30)] // store due in 30s -> sleeps 30s, not 1h30s
    [InlineData(-1, 0)] // overdue on store -> wakes immediately even though node puts it 59m in the future
    public async Task time_job_wake_is_measured_against_the_store_clock_not_a_lagging_node(
        int dueOffsetSeconds,
        int expectedRemainingSeconds
    )
    {
        var (manager, provider) = _CreateManager();
        await provider.AddTimeJobsAsync([_TimeJob(_StoreNow.AddSeconds(dueOffsetSeconds))], AbortToken);

        var (wake, _) = await manager.GetNextJobs(AbortToken);

        wake.StoreUtcNow.Should().Be(_StoreNow);
        wake.Remaining.Should().Be(TimeSpan.FromSeconds(expectedRemainingSeconds));
        if (dueOffsetSeconds > 0)
        {
            wake.WakeAtStoreUtc.Should().Be(_StoreNow.AddSeconds(dueOffsetSeconds));
        }
    }

    [Fact]
    public async Task a_time_job_due_in_ten_minutes_sets_the_wake_and_stays_unclaimed()
    {
        // A claim taken at the peek would hold a lease for ten minutes of nothing running; the scheduler claims when
        // it wakes instead.
        var (manager, provider) = _CreateManager();
        var future = _TimeJob(_StoreNow.AddMinutes(10));
        await provider.AddTimeJobsAsync([future], AbortToken);

        var (wake, functions) = await manager.GetNextJobs(AbortToken);

        functions.Should().BeEmpty();
        wake.WakeAtStoreUtc.Should().Be(future.ExecutionTime);
        var stored = (await provider.GetTimeJobByIdAsync(future.Id, AbortToken))!;
        stored.Status.Should().Be(JobStatus.Idle);
        stored.Lease.State.Should().NotBe(RowLeaseState.Active);
    }

    [Fact]
    public async Task a_due_time_job_is_dispatched_by_one_poll_only()
    {
        // The row stays Queued under this node until a worker starts it; a second poll in that gap must not hand it to
        // the pool again.
        var (manager, provider) = _CreateManager();
        var due = _TimeJob(_StoreNow);
        await provider.AddTimeJobsAsync([due], AbortToken);

        var (firstWake, firstFunctions) = await manager.GetNextJobs(AbortToken);
        var (_, secondFunctions) = await manager.GetNextJobs(AbortToken);

        firstFunctions.Select(x => x.JobId).Should().Equal(due.Id);
        firstWake.Remaining.Should().Be(TimeSpan.Zero);
        secondFunctions.Should().BeEmpty();
    }

    [Fact]
    public async Task immediate_acquire_takes_only_rows_due_on_the_store_clock()
    {
        // A node whose clock runs ahead of the store believes a row 30 seconds out is due and asks for it at enqueue;
        // the store must still refuse it so the job runs at its scheduled instant, not the node's.
        var (_, provider) = _CreateManager();
        var due = _TimeJob(_StoreNow.AddSeconds(1));
        var future = _TimeJob(_StoreNow.AddSeconds(30));
        await provider.AddTimeJobsAsync([due, future], AbortToken);

        var acquired = await provider.AcquireImmediateTimeJobsAsync([due.Id, future.Id], AbortToken);

        acquired.Select(x => x.Id).Should().Equal(due.Id);
        var stored = (await provider.GetTimeJobByIdAsync(future.Id, AbortToken))!;
        stored.Status.Should().Be(JobStatus.Idle);
        stored.Lease.State.Should().NotBe(RowLeaseState.Active);
    }

    [Fact]
    public async Task nothing_pending_still_reports_the_store_anchor()
    {
        // The anchor keeps the scheduler's node/store offset fresh, so an empty poll must still carry it.
        var (manager, _) = _CreateManager();

        var (wake, functions) = await manager.GetNextJobs(AbortToken);

        functions.Should().BeEmpty();
        wake.WakeAtStoreUtc.Should().BeNull();
        wake.Remaining.Should().Be(Timeout.InfiniteTimeSpan);
        wake.StoreUtcNow.Should().Be(_StoreNow);
    }

    [Fact]
    public async Task peek_skips_a_row_this_node_holds_and_returns_a_row_whose_foreign_lease_lapsed()
    {
        var (_, provider) = _CreateManager();
        var held = _TimeJob(_StoreNow.AddSeconds(2));
        held.Status = JobStatus.Queued;
        held.Lease = TestLeases.Held("node-a", _StoreNow.AddMinutes(5));
        var lapsed = _TimeJob(_StoreNow.AddSeconds(2));
        lapsed.Lease = TestLeases.Held("node-b", _StoreNow.AddMinutes(-1));
        await provider.AddTimeJobsAsync([held, lapsed], AbortToken);

        (await provider.GetEarliestTimeJobsAsync(AbortToken)).Jobs.Select(x => x.Id).Should().Equal(lapsed.Id);
    }

    [Fact]
    public async Task cron_occurrence_peek_skips_an_occurrence_this_node_holds_and_returns_one_whose_foreign_lease_lapsed()
    {
        var (_, provider) = _CreateManager();
        var heldDefinition = _CronDefinition();
        var lapsedDefinition = _CronDefinition();
        await provider.InsertCronJobsAsync([heldDefinition, lapsedDefinition], AbortToken);
        var held = _CronOccurrence(heldDefinition.Id, _StoreNow.AddSeconds(1));
        held.Status = JobStatus.Queued;
        held.Lease = TestLeases.Held("node-a", _StoreNow.AddMinutes(5));
        var lapsed = _CronOccurrence(lapsedDefinition.Id, _StoreNow.AddSeconds(2));
        lapsed.Status = JobStatus.Queued;
        lapsed.Lease = TestLeases.Held("node-b", _StoreNow.AddMinutes(-1));
        await provider.InsertCronJobOccurrencesAsync([held, lapsed], AbortToken);

        var peek = await provider.GetEarliestAvailableCronOccurrenceAsync([], AbortToken);

        peek.Should().NotBeNull();
        peek.Id.Should().Be(lapsed.Id);
    }

    [Fact]
    public async Task the_planned_wake_is_recorded_in_the_store_domain()
    {
        await using var rig = SchedulerRig.Sleeping(_StoreNow, _StoreNow.AddMinutes(30));

        var planned = await rig.WaitForPlannedWakeAsync();

        planned.Should().Be(_StoreNow.AddMinutes(30));
        planned.Should().NotBe(_NodeNow.AddMinutes(30), "a node-domain deadline is the defect this closes");
    }

    [Theory]
    [InlineData(5 * 60, true)] // 12:05 is 25m earlier than 12:30 planned wake -> interrupts
    [InlineData(1, true)] // 12:00:01 is already/near-due in store domain -> interrupts despite lagging node
    [InlineData(45 * 60, false)] // 12:45 is after 12:30 planned wake -> does not interrupt
    public async Task restart_if_needed_compares_due_time_against_the_store_domain_planned_wake(
        int dueOffsetSeconds,
        bool expectedRepoll
    )
    {
        await using var rig = SchedulerRig.Sleeping(_StoreNow, _StoreNow.AddMinutes(30));
        await rig.WaitForPlannedWakeAsync();

        rig.Service.RestartIfNeeded(_StoreNow.AddSeconds(dueOffsetSeconds));

        (await rig.WaitForRepollAsync()).Should().Be(expectedRepoll);
    }

    private static (
        InternalJobsManager<FakeTimeJob, FakeCronJob> Manager,
        JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob> Provider
    ) _CreateManager()
    {
        // The in-memory provider IS the store, so its TimeProvider is the store clock; the manager gets a separate,
        // lagging node clock. Without that split there is no skew to observe and every assertion here is vacuous.
        var storeTime = new FakeTimeProvider(new DateTimeOffset(_StoreNow, TimeSpan.Zero));
        var nodeTime = new FakeTimeProvider(new DateTimeOffset(_NodeNow, TimeSpan.Zero));

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(storeTime);
        services.AddHeadlessGuidGenerator();
        services.AddSingleton(new SchedulerOptionsBuilder { NodeId = "node-a" });
        services.AddSingleton(Substitute.For<IJobsHostScheduler>());
        var serviceProvider = services.BuildServiceProvider();

        var provider = new JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob>(serviceProvider);
        var manager = new InternalJobsManager<FakeTimeJob, FakeCronJob>(
            provider,
            nodeTime,
            Substitute.For<IJobsNotificationHubSender>(),
            new CronScheduleCache(TimeZoneInfo.Utc),
            NullLogger<InternalJobsManager<FakeTimeJob, FakeCronJob>>.Instance,
            JobsRequestSerializationOptions.Default,
            serviceProvider.GetRequiredService<IGuidGenerator>(),
            serviceProvider,
            serviceProvider.GetRequiredService<SchedulerOptionsBuilder>()
        );

        return (manager, provider);
    }

    private static FakeTimeJob _TimeJob(DateTime executionTime) =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = "wake-domain",
            Status = JobStatus.Idle,
            ExecutionTime = executionTime,
            CreatedAt = new DateTimeOffset(_StoreNow.AddMinutes(-5), TimeSpan.Zero),
            UpdatedAt = new DateTimeOffset(_StoreNow.AddMinutes(-5), TimeSpan.Zero),
            Request = [],
        };

    private static FakeCronJob _CronDefinition() =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = "wake-domain-cron",
            Expression = "0 0 * * * *",
        };

    private static CronJobOccurrenceEntity<FakeCronJob> _CronOccurrence(Guid cronJobId, DateTime executionTime) =>
        new()
        {
            Id = Guid.NewGuid(),
            CronJobId = cronJobId,
            ExecutionTime = executionTime,
        };

    /// <summary>
    /// A real <see cref="JobsSchedulerBackgroundService"/> running on a lagging node clock against a stubbed manager
    /// that reports a fixed store-domain wake, driven entirely by a <see cref="FakeTimeProvider"/> and completion
    /// sources — no wall-clock waits decide anything here.
    /// </summary>
    private sealed class SchedulerRig : IAsyncDisposable
    {
        private static readonly TimeSpan _SignalBound = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan _ArmBound = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan _RepollVirtualBudget = TimeSpan.FromSeconds(1);

        private readonly FakeTimeProvider _nodeClock;
        private readonly ObservedNodeClock _serviceClock;
        private readonly JobsTaskScheduler _taskScheduler;
        private readonly ServiceProvider _serviceProvider;
        private readonly CancellationTokenSource _stop = new();

        private readonly TaskCompletionSource<DateTime?> _firstPlannedWake = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        private readonly TaskCompletionSource _secondPoll = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _pollCount;
        private readonly Task _loop;

        public JobsSchedulerBackgroundService Service { get; }

        public static SchedulerRig Sleeping(DateTime storeNow, DateTime wakeAtStoreUtc) =>
            new(storeNow, wakeAtStoreUtc);

        private SchedulerRig(DateTime storeNow, DateTime wakeAtStoreUtc)
        {
            _nodeClock = new FakeTimeProvider(new DateTimeOffset(_NodeNow, TimeSpan.Zero));
            _serviceClock = new ObservedNodeClock(_nodeClock);
            _taskScheduler = new JobsTaskScheduler(maxConcurrency: 1, timeProvider: _nodeClock);
            var manager = Substitute.For<IInternalJobManager>();
            var executionContext = new JobsExecutionContext
            {
                NotifyCoreAction = (value, type) =>
                {
                    if (type == CoreNotifyActionType.NotifyNextOccurence)
                    {
                        _firstPlannedWake.TrySetResult((DateTime?)value);
                    }
                },
            };

            manager
                .GetNextJobs(AbortToken)
                .ReturnsForAnyArgs(_ =>
                {
                    if (Interlocked.Increment(ref _pollCount) > 1)
                    {
                        _secondPoll.TrySetResult();
                    }

                    return Task.FromResult<(JobsWakeSchedule, JobExecutionState[])>(
                        (new JobsWakeSchedule(storeNow, wakeAtStoreUtc), [])
                    );
                });
            manager.ReleaseAcquiredResources(default!, AbortToken).ReturnsForAnyArgs(Task.CompletedTask);

            _serviceProvider = new ServiceCollection().AddSingleton(manager).BuildServiceProvider();
            var registry = JobFunctionRegistryBuilder.Build([], [], []);
            var handler = new JobsExecutionTaskHandler(
                _serviceProvider,
                _nodeClock,
                Substitute.For<IJobsInstrumentation>(),
                manager,
                registry,
                new JobsExecutionCancellationRegistry(),
                new SchedulerOptionsBuilder(),
                NullLogger<JobsExecutionTaskHandler>.Instance,
                new JobsFunctionTagBound(registry)
            );
            var ownerIdentity = Substitute.For<IJobsOwnerIdentity>();
            ownerIdentity.MembershipLostToken.Returns(CancellationToken.None);

            // Only the service sees _serviceClock so taskScheduler's idle backoff timers don't skew observation.
            Service = new JobsSchedulerBackgroundService(
                executionContext,
                registry,
                handler,
                _taskScheduler,
                manager,
                new JobFunctionConcurrencyGate(),
                _serviceClock,
                ownerIdentity,
                new SchedulerOptionsBuilder(),
                TestActivationBarrier.Opened(),
                NullLogger<JobsSchedulerBackgroundService>.Instance
            );
            _loop = Service.StartAsync(_stop.Token);
        }

        public async Task<DateTime?> WaitForPlannedWakeAsync()
        {
            var planned = await _firstPlannedWake.Task.WaitAsync(_SignalBound, AbortToken);
            // Wait until the loop actually arms its sleep timer before letting callers call RestartIfNeeded.
            await _serviceClock.WaitForAnyArmAsync(_ArmBound, AbortToken);
            return planned;
        }

        public async Task<bool> WaitForRepollAsync()
        {
            var budgetEnd = _serviceClock.GetUtcNow() + _RepollVirtualBudget;

            while (!_secondPoll.Task.IsCompleted)
            {
                // Capture NextArmAsync before inspecting NextDueAt so a racing arm is never missed.
                var armed = _serviceClock.NextArmAsync();
                var dueAt = _serviceClock.NextDueAt(budgetEnd);
                if (dueAt is not null)
                {
                    _nodeClock.SetUtcNow(dueAt.Value);
                    continue;
                }

                try
                {
                    await armed.WaitAsync(_ArmBound, AbortToken);
                }
                catch (TimeoutException)
                {
                    break;
                }
            }

            return _secondPoll.Task.IsCompleted;
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();

            try
            {
                await Service
                    .StopAsync(CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            }
            catch (Exception exception) when (exception is OperationCanceledException or TimeoutException)
            {
                // Shutdown raced the cancellation; the assertions already ran.
            }

            try
            {
                await _loop.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            }
            catch (Exception exception) when (exception is OperationCanceledException or TimeoutException)
            {
                // Same.
            }

            Service.Dispose();
            await _taskScheduler.DisposeAsync();
            await _serviceProvider.DisposeAsync();
            _stop.Dispose();
        }

        /// <summary>
        /// Pass-through over <see cref="FakeTimeProvider"/> that records armed timers so virtual time advances only
        /// to timers the scheduler loop has actually scheduled.
        /// </summary>
        private sealed class ObservedNodeClock(FakeTimeProvider inner) : TimeProvider
        {
            private readonly Lock _gate = new();
            private readonly List<ObservedTimer> _live = [];
            private TaskCompletionSource _armed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _armCount;

            public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

            public override long GetTimestamp() => inner.GetTimestamp();

            public override long TimestampFrequency => inner.TimestampFrequency;

            public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;

            public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            {
                var timer = new ObservedTimer(this, inner.CreateTimer(callback, state, dueTime, period));
                lock (_gate)
                {
                    _live.Add(timer);
                }

                Arm(timer, dueTime);
                return timer;
            }

            public DateTimeOffset? NextDueAt(DateTimeOffset notAfter)
            {
                var now = inner.GetUtcNow();
                DateTimeOffset? earliest = null;

                lock (_gate)
                {
                    foreach (var timer in _live)
                    {
                        if (
                            timer.DueAt is { } dueAt
                            && dueAt > now
                            && dueAt <= notAfter
                            && (earliest is null || dueAt < earliest)
                        )
                        {
                            earliest = dueAt;
                        }
                    }
                }

                return earliest;
            }

            public Task NextArmAsync()
            {
                lock (_gate)
                {
                    return _armed.Task;
                }
            }

            public async Task WaitForAnyArmAsync(TimeSpan timeout, CancellationToken cancellationToken)
            {
                while (true)
                {
                    var armed = NextArmAsync();
                    lock (_gate)
                    {
                        if (_armCount != 0)
                        {
                            return;
                        }
                    }

                    await armed.WaitAsync(timeout, cancellationToken);
                }
            }

            internal void Arm(ObservedTimer timer, TimeSpan dueTime)
            {
                TaskCompletionSource previous;
                lock (_gate)
                {
                    timer.DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : inner.GetUtcNow() + dueTime;
                    _armCount++;
                    previous = _armed;
                    _armed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }

                previous.TrySetResult();
            }

            internal void Forget(ObservedTimer timer)
            {
                lock (_gate)
                {
                    _live.Remove(timer);
                }
            }
        }

        private sealed class ObservedTimer(ObservedNodeClock owner, ITimer inner) : ITimer
        {
            public DateTimeOffset? DueAt { get; set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                var changed = inner.Change(dueTime, period);
                owner.Arm(this, dueTime);
                return changed;
            }

            public void Dispose()
            {
                owner.Forget(this);
                inner.Dispose();
            }

            public ValueTask DisposeAsync()
            {
                owner.Forget(this);
                return inner.DisposeAsync();
            }
        }
    }
}
