// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Jobs;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Provider-neutral due-time behavior of the time-job peek, the read the scheduler sleeps on before it claims at the
/// wake, and of the immediate acquire that enqueue uses.
/// Every instant is seeded on the store clock, so a node clock that leads or lags the store shows up only through
/// the host's <see cref="TimeProvider"/>.
/// </summary>
public abstract class JobsPeekConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    protected TFixture Fixture => fixture;

    /// <summary>
    /// A row due two seconds from now on the store clock must be peeked by a node whatever its own clock says. Bounding
    /// the peek on the node clock hid it from a node ten minutes ahead (node now − 1s is far past the row), so that node
    /// never woke for it and the row waited for the fallback sweep.
    /// </summary>
    [Theory]
    [InlineData(600)]
    [InlineData(-600)]
    public virtual async Task peek_returns_a_row_due_on_the_store_clock_whatever_the_node_clock_says(
        int nodeSkewSeconds
    )
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "peek-skew",
            timeProvider: await fixture.CreateSkewedNodeClockAsync(TimeSpan.FromSeconds(nodeSkewSeconds), ct),
            cancellationToken: ct
        );
        var id = Guid.NewGuid();
        await fixture.SeedTimeJobAsync(id, "peek-skew", (int)JobStatus.Idle, null, ct);
        await SetScheduledAtOnStoreClockAsync([id], offsetSeconds: 2, ct);

        var peek = await host.Persistence.GetEarliestTimeJobsAsync(ct);

        peek.Jobs.Select(x => x.Id).Should().Equal(id);
    }

    /// <summary>
    /// An absolute due time is stored as given, so a node whose clock lags the store writes a row already overdue on
    /// the store clock; the peek must still return it.
    /// </summary>
    [Fact]
    public virtual async Task peek_returns_an_absolute_time_a_lagging_node_set_to_its_own_now()
    {
        var ct = AbortToken;
        var nodeClock = await fixture.CreateSkewedNodeClockAsync(TimeSpan.FromSeconds(-5), ct);
        await using var host = await fixture.StartHostAsync("peek-lag", timeProvider: nodeClock, cancellationToken: ct);
        var id = await host.Scheduler.ScheduleAsync<CoordinatedJob>(nodeClock.GetUtcNow(), ct);

        var peek = await host.Persistence.GetEarliestTimeJobsAsync(ct);

        peek.Jobs.Select(x => x.Id).Should().Equal(id);
    }

    /// <summary>A run-now job is stamped by the store, so the peek finds it regardless of node clock skew.</summary>
    [Theory]
    [InlineData(120)]
    [InlineData(-120)]
    public virtual async Task peek_returns_a_run_now_row_a_skewed_node_enqueued(int nodeSkewSeconds)
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "peek-run-now",
            timeProvider: await fixture.CreateSkewedNodeClockAsync(TimeSpan.FromSeconds(nodeSkewSeconds), ct),
            cancellationToken: ct
        );

        // The peek covers only the last second on the store clock, so a stall between the two calls ages the row out of
        // it. Each probe peeks at a row of its own.
        await Eventually.UntilAsync(
            async probeCt =>
            {
                var id = await host.Scheduler.EnqueueAsync<CoordinatedJob>(probeCt);
                var peek = await host.Persistence.GetEarliestTimeJobsAsync(probeCt);

                return peek.Jobs.Any(x => x.Id == id);
            },
            timeout: TimeSpan.FromSeconds(30),
            interval: TimeSpan.FromMilliseconds(100),
            cancellationToken: ct
        );
    }

    /// <summary>Immediate acquire decides due-ness on the store clock, not a leading node clock.</summary>
    [Fact]
    public virtual async Task immediate_acquire_takes_only_rows_due_on_the_store_clock()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "acquire-lead",
            timeProvider: await fixture.CreateSkewedNodeClockAsync(TimeSpan.FromMinutes(10), ct),
            cancellationToken: ct
        );
        var dueId = Guid.NewGuid();
        var futureId = Guid.NewGuid();
        await fixture.SeedTimeJobAsync(dueId, "acquire-lead", (int)JobStatus.Idle, null, ct);
        await fixture.SeedTimeJobAsync(futureId, "acquire-lead", (int)JobStatus.Idle, null, ct);
        await SetScheduledAtOnStoreClockAsync([dueId], offsetSeconds: -1, ct);
        await SetScheduledAtOnStoreClockAsync([futureId], offsetSeconds: 30, ct);

        var acquired = await host.Persistence.AcquireImmediateTimeJobsAsync([dueId, futureId], ct);

        acquired.Select(x => x.Id).Should().Equal(dueId);
    }

    /// <summary>
    /// The incompatibility backoff ends on the store clock, for the peek and for the immediate acquire. A leading node
    /// that judged it on its own clock would spin on a row another host has to run.
    /// </summary>
    [Fact]
    public virtual async Task peek_and_immediate_acquire_end_an_incompatibility_backoff_on_the_store_clock()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "backoff-lead",
            timeProvider: await fixture.CreateSkewedNodeClockAsync(TimeSpan.FromMinutes(10), ct),
            cancellationToken: ct
        );
        var endedId = Guid.NewGuid();
        var backedOffId = Guid.NewGuid();
        await fixture.SeedTimeJobAsync(endedId, "backoff-lead", (int)JobStatus.Idle, null, ct);
        await fixture.SeedTimeJobAsync(backedOffId, "backoff-lead", (int)JobStatus.Idle, null, ct);
        await _SetBackoffOnStoreClockAsync(endedId, offsetSeconds: -1, ct);
        await _SetBackoffOnStoreClockAsync(backedOffId, offsetSeconds: 300, ct);

        // One statement, so both rows share one execution instant and fall in the same peek window.
        await SetScheduledAtOnStoreClockAsync([endedId, backedOffId], offsetSeconds: 2, ct);
        var peek = await host.Persistence.GetEarliestTimeJobsAsync(ct);
        await SetScheduledAtOnStoreClockAsync([endedId, backedOffId], offsetSeconds: -1, ct);
        var acquired = await host.Persistence.AcquireImmediateTimeJobsAsync([endedId, backedOffId], ct);

        peek.Jobs.Select(x => x.Id).Should().Equal(endedId);
        acquired.Select(x => x.Id).Should().Equal(endedId);
    }

    /// <summary>A row this node already holds is skipped by peek, while a row with a lapsed foreign lease is returned.</summary>
    [Fact]
    public virtual async Task peek_skips_a_row_this_node_holds_and_returns_a_row_whose_foreign_lease_lapsed()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("peek-owner", ct);
        host.Services.GetRequiredService<IJobsOwnerIdentity>().TryGetStampOwner(out var owner).Should().BeTrue();

        var heldId = Guid.NewGuid();
        var lapsedId = Guid.NewGuid();
        await fixture.SeedTimeJobAsync(heldId, "peek-owner", (int)JobStatus.Queued, owner, ct);
        await fixture.SeedTimeJobAsync(lapsedId, "peek-owner", (int)JobStatus.Idle, "foreign@1", ct);
        await _SetLeaseExpiryOnStoreClockAsync(heldId, offsetSeconds: 300, ct);
        await _SetLeaseExpiryOnStoreClockAsync(lapsedId, offsetSeconds: -60, ct);

        // One statement, so both rows share one scheduled instant and fall in the same peek window.
        await SetScheduledAtOnStoreClockAsync([heldId, lapsedId], offsetSeconds: 2, ct);

        var peek = await host.Persistence.GetEarliestTimeJobsAsync(ct);

        peek.Jobs.Select(x => x.Id).Should().Equal(lapsedId);
    }

    /// <summary>Stored cron-occurrence peek skips an occurrence this node holds and returns one with a lapsed foreign lease.</summary>
    [Fact]
    public virtual async Task cron_occurrence_peek_skips_an_occurrence_this_node_holds_and_returns_one_whose_foreign_lease_lapsed()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("peek-cron-owner", ct);
        host.Services.GetRequiredService<IJobsOwnerIdentity>().TryGetStampOwner(out var owner).Should().BeTrue();

        var heldDefinitionId = Guid.NewGuid();
        var lapsedDefinitionId = Guid.NewGuid();
        await fixture.SeedCronJobAsync(heldDefinitionId, "peek-cron-held", "0 0 * * * *", NodeDeathPolicy.Retry, ct);
        await fixture.SeedCronJobAsync(
            lapsedDefinitionId,
            "peek-cron-lapsed",
            "0 0 * * * *",
            NodeDeathPolicy.Retry,
            ct
        );

        var now = await fixture.ReadStoreUtcNowAsync(ct);
        var heldId = Guid.NewGuid();
        var lapsedId = Guid.NewGuid();
        await fixture.SeedCronOccurrenceAsync(
            heldId,
            heldDefinitionId,
            (int)JobStatus.Queued,
            owner,
            NodeDeathPolicy.Retry,
            lockedUntil: now.AddMinutes(5),
            scheduledAt: now.AddSeconds(30),
            ct
        );
        await fixture.SeedCronOccurrenceAsync(
            lapsedId,
            lapsedDefinitionId,
            (int)JobStatus.Queued,
            "foreign@1",
            NodeDeathPolicy.Retry,
            lockedUntil: now.AddMinutes(-5),
            scheduledAt: now.AddSeconds(31),
            ct
        );

        var peek = await host.Persistence.GetEarliestAvailableCronOccurrenceAsync([], ct);

        peek.Should().NotBeNull();
        peek.Id.Should().Be(lapsedId);
    }

    /// <summary>
    /// The peek finds the earliest due time and then reads the rows due then. When another node claims those rows in
    /// between, a peek that reports nothing due lets the scheduler sleep past the next job until the fallback sweep.
    /// </summary>
    protected async Task VerifyPeekFindsTheNextRowWhenAnotherNodeClaimsTheEarliestBetweenItsReadsAsync(int claimedRows)
    {
        var ct = AbortToken;
        var (seeded, peeked, _) = await _PeekWhileAnotherNodeClaimsAsync(claimedRows, claimedRows + 1, ct);

        peeked.Should().Equal(seeded[claimedRows]);
    }

    /// <summary>A peek that loses every row it finds has to end, or it would hold up the scheduler's other work.</summary>
    protected async Task VerifyPeekStopsLookingWhenAnotherNodeClaimsEveryRowItFindsAsync()
    {
        var ct = AbortToken;
        const int seededRows = 8;
        var (_, peeked, claims) = await _PeekWhileAnotherNodeClaimsAsync(maxClaims: seededRows, seededRows, ct);

        peeked.Should().BeEmpty();
        claims.Should().BeLessThan(seededRows);
    }

    // Peeks at rows due two seconds apart while another node claims the earliest one before each load of the due rows. The
    // claim is written as SQL, because a node claims a row only once it is due.
    private async Task<(Guid[] Seeded, Guid[] Peeked, int Claims)> _PeekWhileAnotherNodeClaimsAsync(
        int maxClaims,
        int seededRows,
        CancellationToken ct
    )
    {
        var beforeLoad = new JobsCommandRace(JobsReadCommands.LoadsJobs);
        await using var host = await fixture.StartHostAsync(
            "peek-raced",
            interceptor: beforeLoad,
            cancellationToken: ct
        );
        Guid[] seeded = [.. Enumerable.Range(0, seededRows).Select(_ => Guid.NewGuid())];
        for (var i = 0; i < seededRows; i++)
        {
            await fixture.SeedTimeJobAsync(
                seeded[i],
                "peek-raced",
                (int)JobStatus.Idle,
                null,
                ct,
                scheduledAt: FixedInstants.FarFuture.AddSeconds(2 * i)
            );
        }

        var claims = 0;
        beforeLoad.Arm(claimEarliestAsync);
        var peek = await host.Persistence.GetEarliestTimeJobsAsync(ct);

        return (seeded, [.. peek.Jobs.Select(x => x.Id)], claims);

        async Task claimEarliestAsync(CancellationToken token)
        {
            await fixture.ExecuteSqlAsync(
                $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"Status\" = 'Queued', \"LeaseGeneration\" = 1, "
                    + "\"LeaseState\" = @state, \"LeaseHolder\" = 'other-node@1', \"LeaseExpiresAt\" = @until "
                    + "WHERE \"Id\" = @id;",
                token,
                ("@state", (int)RowLeaseState.Active),
                ("@until", FixedInstants.FarFuture),
                ("@id", seeded[claims])
            );
            claims++;

            if (claims < maxClaims)
            {
                beforeLoad.Arm(claimEarliestAsync);
            }
        }
    }

    protected Task SetScheduledAtOnStoreClockAsync(Guid[] ids, int offsetSeconds, CancellationToken ct)
    {
        var parameters = ids.Select((_, index) => $"@id{index}").ToArray();
        return fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"ScheduledAt\" = {fixture.UtcNowOffsetSqlExpression(offsetSeconds)} "
                + $"WHERE \"Id\" IN ({string.Join(", ", parameters)});",
            ct,
            [.. ids.Select((id, index) => (parameters[index], (object?)id))]
        );
    }

    /// <summary>
    /// A server workflow's deadline passes on the store clock, for the peek and for the immediate acquire. A leading node must
    /// not withhold a workflow that still has time, and a lagging node must not start a step after the deadline.
    /// </summary>
    protected async Task VerifyPeekAndImmediateAcquireEndAWorkflowDeadlineOnTheStoreClockAsync(int nodeSkewSeconds)
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "deadline-skew",
            timeProvider: await fixture.CreateSkewedNodeClockAsync(TimeSpan.FromSeconds(nodeSkewSeconds), ct),
            configureJobs: static jobs => jobs.AddModule<CompensationTestModule>(),
            cancellationToken: ct
        );
        var openId = await _EnqueueWorkflowAsync(host, "deadline-open", ct);
        var expiredId = await _EnqueueWorkflowAsync(host, "deadline-expired", ct);
        var storeNow = await fixture.ReadStoreUtcNowAsync(ct);
        await SetWorkflowDeadlineAsync(host, openId, storeNow.AddSeconds(300), ct);
        await SetWorkflowDeadlineAsync(host, expiredId, storeNow.AddSeconds(-1), ct);

        // One statement, so both rows share one execution instant and fall in the same peek window.
        await SetScheduledAtOnStoreClockAsync([openId, expiredId], offsetSeconds: 2, ct);
        var peek = await host.Persistence.GetEarliestTimeJobsAsync(ct);
        await SetScheduledAtOnStoreClockAsync([openId, expiredId], offsetSeconds: -1, ct);
        var acquired = await host.Persistence.AcquireImmediateTimeJobsAsync([openId, expiredId], ct);

        peek.Jobs.Select(x => x.Id).Should().Equal(openId);
        acquired.Select(x => x.Id).Should().Equal(openId);
    }

    /// <summary>Enqueues a one-step workflow; its first step's row carries the workflow's id.</summary>
    private static Task<Guid> _EnqueueWorkflowAsync(StartedJobsHost host, string name, CancellationToken ct) =>
        host.Scheduler.EnqueueAsync(
            JobWorkflow
                .Named(name)
                .Deadline(TimeSpan.FromHours(1))
                .Start(new CompStepArgs(name, "s1", "ok"), new JobOptions { Retries = 0 })
                .Build(),
            ct
        );

    protected static async Task SetWorkflowDeadlineAsync(
        StartedJobsHost host,
        Guid workflowId,
        DateTimeOffset deadlineAt,
        CancellationToken ct
    )
    {
        var factory = host.Services.GetRequiredService<JobsTestDbFactory>();
        await using var context = await factory.CreateDbContextAsync(ct);
        var updated = await context
            .Set<JobWorkflowInstanceEntity>()
            .Where(x => x.Id == workflowId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.DeadlineAt, deadlineAt), ct);
        updated.Should().Be(1);
    }

    private Task _SetBackoffOnStoreClockAsync(Guid id, int offsetSeconds, CancellationToken ct) =>
        fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"IncompatibleBackoffUntil\" = {fixture.UtcNowOffsetSqlExpression(offsetSeconds)} WHERE \"Id\" = @id;",
            ct,
            ("@id", id)
        );

    private Task _SetLeaseExpiryOnStoreClockAsync(Guid id, int offsetSeconds, CancellationToken ct) =>
        fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"LeaseExpiresAt\" = {fixture.UtcNowOffsetSqlExpression(offsetSeconds)} WHERE \"Id\" = @id;",
            ct,
            ("@id", id)
        );
}

/// <summary>
/// The peek facts only a server can show: a row claimed between two of the store's reads, which only a server driver
/// publishes, and a node clock skewed against a store clock that runs outside the host.
/// </summary>
public abstract class JobsServerPeekConformanceTests<TFixture>(TFixture fixture)
    : JobsPeekConformanceTests<TFixture>(fixture)
    where TFixture : class, IJobsCoordinationFixture
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public virtual Task peek_finds_the_next_row_when_another_node_claims_the_earliest_between_its_reads(
        int claimedRows
    ) => VerifyPeekFindsTheNextRowWhenAnotherNodeClaimsTheEarliestBetweenItsReadsAsync(claimedRows);

    [Fact]
    public virtual Task peek_stops_looking_when_another_node_claims_every_row_it_finds() =>
        VerifyPeekStopsLookingWhenAnotherNodeClaimsEveryRowItFindsAsync();

    [Theory]
    [InlineData(600)]
    [InlineData(-600)]
    public virtual Task peek_and_immediate_acquire_end_a_workflow_deadline_on_the_store_clock(int nodeSkewSeconds) =>
        VerifyPeekAndImmediateAcquireEndAWorkflowDeadlineOnTheStoreClockAsync(nodeSkewSeconds);
}
