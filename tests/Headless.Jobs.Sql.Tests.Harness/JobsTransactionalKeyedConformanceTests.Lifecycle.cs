// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless.Jobs;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public abstract partial class JobsTransactionalKeyedConformanceTests<TFixture>
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual Task a_unit_on_another_database_is_refused_and_left_open(bool keyed) =>
        _WithHostAsync(async host =>
        {
            var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
            await using var other = fixture.CreateOtherDatabaseConnection();
            await other.OpenAsync(AbortToken);
            await using var transaction = await other.BeginTransactionAsync(AbortToken);

            await using (var unit = factory.Enlist(new FixedRelationalResource(other, transaction)))
            {
                Func<Task> write = keyed
                    ? async () => _ = await _ScheduleAsync(unit.Jobs, new JobKey("other-database"), "first", AbortToken)
                    : async () => _ = await unit.TimeJobs.AddAsync(_NewTimeJob(), AbortToken);

                await write
                    .Should()
                    .ThrowAsync<InvalidOperationException>()
                    .WithMessage("*belongs to another database*");
            }

            other.State.Should().Be(ConnectionState.Open);
            transaction.Connection.Should().BeSameAs(other);
            await _AssertRowCountsAsync(probeRows: 0, timeJobs: 0);
        });

    [Fact]
    public virtual Task post_commit_restart_failure_keeps_deadline_recoverable_by_polling()
    {
        var scheduler = new ThrowingRestartScheduler();
        return _WithHostAsync(
            async host =>
            {
                scheduler.Armed = true;
                JobScheduleResult? deadline = null;
                await fixture.RunCoordinatedTransactionAsync(
                    host.Services,
                    async (_, unitOfWork, connection, transaction, ct) =>
                    {
                        await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(connection, transaction, ct);
                        deadline = await _ScheduleAsync(
                            unitOfWork.Jobs,
                            new JobKey("restart-failure"),
                            "first",
                            ct,
                            due: FixedInstants.LongPast
                        );
                        scheduler.Failures.Should().Be(0);
                    },
                    AbortToken
                );
                // The commit callback only hands JobsPostCommitSignalService a signal (JobsPostCommitSignal.cs); the
                // scheduler restart itself runs on that hosted worker's own channel-drain loop, off the commit path.
                // Wait for that restart instead of asserting immediately after the commit returns.
                await scheduler.FailureObserved.Bounded(TimeSpan.FromSeconds(5));
                scheduler.Failures.Should().Be(1);
                await _AssertRowCountsAsync(probeRows: 1, timeJobs: 1);
                var store = host.Persistence;
                var claimed = await store.QueueTimedOutTimeJobsAsync(AbortToken).ToArrayAsync(AbortToken);
                var claimedId = claimed.Should().ContainSingle().Which.Id;
                claimedId.Should().Be(deadline!.RunId!.Value);
                (await store.GetTimeJobByIdAsync(claimedId, AbortToken))!.BusinessKey.Should().Be("restart-failure");
            },
            configureServices: services => services.AddSingleton<IJobsHostScheduler>(scheduler)
        );
    }

    [Fact]
    public virtual Task keyed_due_eligibility_and_claim_lease_use_store_time_under_node_skew() =>
        _WithHostAsync(
            async host =>
            {
                JobScheduleResult? future = null;
                JobScheduleResult? eligible = null;
                var before = await fixture.ReadStoreUtcNowAsync(AbortToken);
                ((FastNodeClock)host.Services.GetRequiredService<TimeProvider>()).UtcNow = before.AddHours(1);
                await fixture.RunCoordinatedTransactionAsync(
                    host.Services,
                    async (_, unitOfWork, _, _, ct) =>
                    {
                        future = await _ScheduleAsync(
                            unitOfWork.Jobs,
                            new JobKey("store-future"),
                            "first",
                            ct,
                            due: before.AddMinutes(20)
                        );
                        eligible = await _ScheduleAsync(
                            unitOfWork.Jobs,
                            new JobKey("store-due"),
                            "first",
                            ct,
                            due: before.AddMinutes(-2)
                        );
                    },
                    AbortToken
                );
                var store = host.Persistence;
                var stored = await store.GetTimeJobByIdAsync(future!.RunId!.Value, AbortToken);
                var beforeClaim = await fixture.ReadStoreUtcNowAsync(AbortToken);
                // Allow for the rounding of the store's clock functions, not for node or store skew.
                var precision = TimeSpan.FromMilliseconds(10);
                stored!.CreatedAt.Should().BeOnOrAfter(before - precision).And.BeOnOrBefore(beforeClaim + precision);
                var claimed = await store.QueueTimedOutTimeJobsAsync(AbortToken).ToArrayAsync(AbortToken);
                var afterClaim = await fixture.ReadStoreUtcNowAsync(AbortToken);
                var due = claimed.Should().ContainSingle().Which;
                due.Id.Should().Be(eligible!.RunId!.Value);
                // Pickup projections contain execution inputs; the persisted row owns claim and key metadata.
                var leased = await store.GetTimeJobByIdAsync(due.Id, AbortToken);
                leased!.BusinessKey.Should().Be("store-due");
                leased.Lease.ExpiresAt.Should().NotBeNull();
                var leaseDuration = host.Services.GetRequiredService<SchedulerOptionsBuilder>().LeaseDuration;
                leased
                    .Lease.ExpiresAt!.Value.Should()
                    .BeOnOrAfter(beforeClaim + leaseDuration - precision)
                    .And.BeOnOrBefore(afterClaim + leaseDuration + precision);
            },
            clock: new FastNodeClock()
        );

    private static TimeJobEntity _NewTimeJob() =>
        new() { Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName, ScheduledAt = _Due };

    private sealed class FastNodeClock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = FixedInstants.FarFuture;

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class ThrowingRestartScheduler : IJobsHostScheduler
    {
        private readonly TaskCompletionSource _failureObserved = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public bool Armed { get; set; }
        public int Failures { get; private set; }

        // Completes once the post-commit worker has called the throwing restart.
        public Task FailureObserved => _failureObserved.Task;

        public bool IsRunning => false;

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void RestartIfNeeded(DateTimeOffset? dueAtStore) { }

        public void Restart()
        {
            if (Armed)
            {
                Failures++;
                _failureObserved.TrySetResult();
                throw new InjectedFailureException();
            }
        }
    }
}
