// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// A job's cluster-wide concurrency limit holds across nodes sharing one store: every claim path counts the job's live
/// leased rows across time jobs and cron occurrences and leases no more than the free slots, and a crashed node's rows
/// stop counting once their leases lapse.
/// </summary>
public abstract class JobsClusterConcurrencyConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    private const string _Limited = JobsCoordinationFixtureExtensions.CoordinatedFunctionName;
    private const string _Unlimited = JobsCoordinationFixtureExtensions.CoordinatedFacadeFunctionName;
    private const string _CrashedNode = "cluster-crashed-node";
    private const int _Limit = 2;

    [Fact]
    public virtual async Task three_nodes_never_lease_a_limited_job_past_its_cluster_limit()
    {
        var ct = AbortToken;
        await using var hostA = await _StartHostAsync("cluster-a", cancellationToken: ct);
        await using var hostB = await _StartHostAsync("cluster-b", resetDatabase: false, cancellationToken: ct);
        await using var hostC = await _StartHostAsync("cluster-c", resetDatabase: false, cancellationToken: ct);
        StartedJobsHost[] hosts = [hostA, hostB, hostC];

        var store = hostA.Persistence;
        var overdue = DateTime.UtcNow.AddMinutes(-2);
        TimeJobEntity[] limited = [.. Enumerable.Range(0, 8).Select(_ => _TimeJob(_Limited, overdue))];
        TimeJobEntity[] unlimited = [.. Enumerable.Range(0, 3).Select(_ => _TimeJob(_Unlimited, overdue))];
        await store.AddTimeJobsAsync([.. limited, .. unlimited], ct);

        // Every node races both claim paths at once, several times over, so a count-then-claim race would show.
        for (var round = 0; round < 4; round++)
        {
            await Task.WhenAll(hosts.Select(host => _ClaimEverythingAsync(host.Persistence, ct)));
            (await _LiveLeasesAsync(store, _Limited, ct)).Should().Be(_Limit);
        }

        (await _LiveLeasesAsync(store, _Unlimited, ct)).Should().Be(unlimited.Length);

        // Releasing one run frees exactly one slot, and the next race fills it and no more.
        var held = (await store.GetTimeJobsAsync(x => x.Function == _Limited, ct)).First(x =>
            x.Status == JobStatus.Queued
        );
        // A release matches only rows still stamped with the owner that claimed them, so releasing under every
        // node's owner frees the row exactly once.
        foreach (var host in hosts)
        {
            await host.Persistence.ReleaseAcquiredTimeJobsAsync(
                [JobsLeaseTables.TimeJob(held.Id, held.Lease.Generation)],
                host.OwnerTag,
                ct
            );
        }

        (await _LiveLeasesAsync(store, _Limited, ct)).Should().Be(_Limit - 1);

        await Task.WhenAll(hosts.Select(host => _ClaimEverythingAsync(host.Persistence, ct)));
        (await _LiveLeasesAsync(store, _Limited, ct)).Should().Be(_Limit);
    }

    [Fact]
    public virtual async Task crashed_node_runs_stop_counting_once_their_leases_lapse()
    {
        var ct = AbortToken;
        await using var host = await _StartHostAsync("cluster-survivor", cancellationToken: ct);
        var store = host.Persistence;
        var lockedUntil = DateTime.UtcNow.AddMinutes(5);
        await fixture.SeedTimeJobAsync(
            Guid.NewGuid(),
            _Limited,
            (int)JobStatus.InProgress,
            _CrashedNode,
            ct,
            lockedUntil: lockedUntil
        );
        await fixture.SeedTimeJobAsync(
            Guid.NewGuid(),
            _Limited,
            (int)JobStatus.Queued,
            _CrashedNode,
            ct,
            lockedUntil: lockedUntil
        );
        var overdue = DateTime.UtcNow.AddMinutes(-2);
        await store.AddTimeJobsAsync([.. Enumerable.Range(0, 3).Select(_ => _TimeJob(_Limited, overdue))], ct);

        // The crashed node's live leases fill both slots.
        (await store.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct))
            .Should()
            .BeEmpty();

        await _ExpireLeasesAsync(_CrashedNode, ct);

        var claimed = await store.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);
        claimed.Should().HaveCount(_Limit).And.OnlyContain(x => x.Function == _Limited);
        (await _LiveLeasesAsync(store, _Limited, ct)).Should().Be(_Limit);
    }

    [Fact]
    public virtual async Task scheduler_peek_skips_a_limited_job_with_no_free_slot()
    {
        var ct = AbortToken;
        await using var host = await _StartHostAsync("cluster-peek", cancellationToken: ct);
        var store = host.Persistence;
        var lockedUntil = DateTime.UtcNow.AddMinutes(5);
        for (var i = 0; i < _Limit; i++)
        {
            await fixture.SeedTimeJobAsync(
                Guid.NewGuid(),
                _Limited,
                (int)JobStatus.InProgress,
                _CrashedNode,
                ct,
                lockedUntil: lockedUntil
            );
        }

        var limited = _TimeJob(_Limited, DateTime.UtcNow.AddMinutes(5));
        var unlimited = _TimeJob(_Unlimited, DateTime.UtcNow.AddMinutes(10));
        await store.AddTimeJobsAsync([limited, unlimited], ct);

        // A peeked row the claim cannot lease would hold the scheduler's wake at its due time and spin the loop.
        (await store.GetEarliestTimeJobsAsync(ct))
            .Jobs.Select(x => x.Id)
            .Should()
            .Equal(unlimited.Id);

        await _ExpireLeasesAsync(_CrashedNode, ct);

        (await store.GetEarliestTimeJobsAsync(ct)).Jobs.Select(x => x.Id).Should().Equal(limited.Id);
    }

    [Fact]
    public virtual async Task cron_occurrences_share_the_limit_with_time_jobs()
    {
        var ct = AbortToken;
        await using var host = await _StartHostAsync("cluster-cron", cancellationToken: ct);
        var store = host.Persistence;
        await store.AddTimeJobsAsync([_TimeJob(_Limited, DateTime.UtcNow.AddMinutes(-2))], ct);
        (await store.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct)).Should().ContainSingle();

        CronJobEntity[] definitions = [_CronDefinition(), _CronDefinition(), _CronDefinition()];
        await store.InsertCronJobsAsync(definitions, ct);
        var instant = DateTime.UtcNow.AddMinutes(30);

        // One slot is left after the leased time job: one occurrence is leased, and the others are materialized
        // unleased for the fallback sweep instead of being dropped.
        var leased = await store
            .QueueCronJobOccurrencesAsync((instant, [.. definitions.Select(_Dispatch)]), ct)
            .ToArrayAsync(ct);
        leased.Should().ContainSingle();

        var occurrences = await store.GetAllCronJobOccurrencesAsync(x => x.Function == _Limited, ct);
        occurrences.Should().HaveCount(definitions.Length);
        occurrences
            .Where(x => x.Id != leased[0].Id)
            .Should()
            .OnlyContain(x => x.Status == JobStatus.Idle && x.Lease.State != RowLeaseState.Active);
        (await _LiveLeasesAsync(store, _Limited, ct)).Should().Be(_Limit);
    }

    [Fact]
    public virtual async Task fallback_sweeps_on_two_nodes_lease_overdue_occurrences_up_to_the_limit()
    {
        var ct = AbortToken;
        await using var hostA = await _StartHostAsync("cluster-sweep-a", cancellationToken: ct);
        await using var hostB = await _StartHostAsync("cluster-sweep-b", resetDatabase: false, cancellationToken: ct);
        StartedJobsHost[] hosts = [hostA, hostB];

        var store = hostA.Persistence;
        CronJobEntity[] definitions = [.. Enumerable.Range(0, 4).Select(_ => _CronDefinition())];
        await store.InsertCronJobsAsync(definitions, ct);
        var overdue = DateTime.UtcNow.AddMinutes(-2);
        await store.InsertCronJobOccurrencesAsync(
            [
                .. definitions.Select(definition => new CronJobOccurrenceEntity<CronJobEntity>
                {
                    Id = Guid.NewGuid(),
                    CronJobId = definition.Id,
                    ExecutionTime = overdue,
                }),
            ],
            ct
        );

        var swept = await Task.WhenAll(
            hosts.Select(host => host.Persistence.QueueTimedOutCronJobOccurrencesAsync(ct).ToArrayAsync(ct).AsTask())
        );

        swept.Sum(x => x.Length).Should().Be(_Limit);
        (await _LiveLeasesAsync(store, _Limited, ct)).Should().Be(_Limit);
    }

    [Fact]
    public virtual async Task immediate_acquire_leaves_a_limited_job_to_the_scheduler_claim()
    {
        var ct = AbortToken;
        await using var host = await _StartHostAsync("cluster-immediate", cancellationToken: ct);
        var store = host.Persistence;
        var overdue = DateTime.UtcNow.AddMinutes(-2);
        var limited = _TimeJob(_Limited, overdue);
        var unlimited = _TimeJob(_Unlimited, overdue);
        await store.AddTimeJobsAsync([limited, unlimited], ct);

        var acquired = await store.AcquireImmediateTimeJobsAsync([limited.Id, unlimited.Id], ct);
        acquired.Select(x => x.Id).Should().Equal(unlimited.Id);
        (await fixture.ReadTimeJobAsync(limited.Id, ct)).Should().Be(((int)JobStatus.Idle, (string?)null));

        var claimed = await store.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);
        claimed.Select(x => x.Id).Should().Equal(limited.Id);
    }

    [Fact]
    public virtual async Task optimistic_claim_fallback_refuses_a_cluster_limit()
    {
        var ct = AbortToken;
        await using var host = await _StartHostAsync("cluster-cas", useNativeClaims: false, cancellationToken: ct);

        var act = async () => await host.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);

        await act.Should().ThrowAsync<NotSupportedException>().WithMessage($"*{_Limited}*");
    }

    [Fact]
    public virtual async Task a_limited_job_due_later_holds_no_slot_after_every_claim_path()
    {
        var ct = AbortToken;
        await using var host = await _StartHostAsync("cluster-future", cancellationToken: ct);
        var store = host.Persistence;
        var future = _TimeJob(_Limited, DateTime.UtcNow);
        await store.AddTimeJobsAsync([future], ct);
        // Ten minutes ahead on the database clock, so no node-to-database skew can make the row look due.
        await _SetExecutionTimeOnStoreClockAsync(future.Id, offsetSeconds: 600, ct);

        // The scheduler poll sleeps toward the row; a lease taken now would hold a slot for work that is not running.
        var (wake, functions) = await host.Services.GetRequiredService<IInternalJobManager>().GetNextJobs(ct);
        await _ClaimEverythingAsync(store, ct);

        functions.Should().BeEmpty();
        wake.WakeAtStoreUtc.Should().NotBeNull();
        wake.Remaining.Should().BeGreaterThan(TimeSpan.FromMinutes(9));
        (await _LiveLeasesAsync(store, _Limited, ct)).Should().Be(0);
        (await fixture.ReadTimeJobAsync(future.Id, ct)).Should().Be(((int)JobStatus.Idle, (string?)null));
    }

    private Task<StartedJobsHost> _StartHostAsync(
        string nodeId,
        bool resetDatabase = true,
        bool useNativeClaims = true,
        CancellationToken cancellationToken = default
    ) =>
        fixture.StartHostAsync(
            nodeId,
            resetDatabase: resetDatabase,
            createSchema: resetDatabase,
            useNativeClaims: useNativeClaims,
            configureJobs: static jobs => jobs.Tune(_Limited, static job => job.ClusterConcurrency(_Limit)),
            cancellationToken: cancellationToken
        );

    private static async Task _ClaimEverythingAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        CancellationToken cancellationToken
    )
    {
        var peeked = await store.GetEarliestTimeJobsAsync(cancellationToken);
        await Task.WhenAll(
            store.QueueTimeJobsAsync(peeked.Jobs, cancellationToken).ToArrayAsync(cancellationToken).AsTask(),
            store.QueueTimedOutTimeJobsAsync(cancellationToken).ToArrayAsync(cancellationToken).AsTask()
        );
    }

    private static async Task<int> _LiveLeasesAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        string function,
        CancellationToken cancellationToken
    )
    {
        var now = DateTimeOffset.UtcNow;
        var timeJobs = await store.GetTimeJobsAsync(x => x.Function == function, cancellationToken);
        var occurrences = await store.GetAllCronJobOccurrencesAsync(x => x.Function == function, cancellationToken);

        return timeJobs.Count(x => _HoldsSlot(x.Status, x.Lease, now))
            + occurrences.Count(x => _HoldsSlot(x.Status, x.Lease, now));
    }

    private static bool _HoldsSlot(JobStatus status, RowLeaseSnapshot lease, DateTimeOffset now) =>
        status is JobStatus.Queued or JobStatus.InProgress
        && lease.State == RowLeaseState.Active
        && lease.ExpiresAt > now;

    private Task _ExpireLeasesAsync(string ownerId, CancellationToken cancellationToken) =>
        fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"LeaseExpiresAt\" = @past WHERE \"LeaseHolder\" = @owner;",
            cancellationToken,
            ("@past", DateTimeOffset.UtcNow.AddMinutes(-1)),
            ("@owner", ownerId)
        );

    private Task _SetExecutionTimeOnStoreClockAsync(Guid id, int offsetSeconds, CancellationToken cancellationToken) =>
        fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"ExecutionTime\" = {fixture.UtcNowOffsetSqlExpression(offsetSeconds)} WHERE \"Id\" = @id;",
            cancellationToken,
            ("@id", id)
        );

    private static TimeJobEntity _TimeJob(string function, DateTime executionTime) =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = function,
            ExecutionTime = executionTime,
        };

    private static CronJobEntity _CronDefinition() =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = _Limited,
            Expression = "0 0 * * * *",
        };

    private static JobManagerDispatchContext _Dispatch(CronJobEntity definition) =>
        new(definition.Id)
        {
            FunctionName = definition.Function,
            Expression = definition.Expression,
            ScheduleRevision = definition.ScheduleRevision,
            OnNodeDeath = NodeDeathPolicy.Retry,
        };
}
