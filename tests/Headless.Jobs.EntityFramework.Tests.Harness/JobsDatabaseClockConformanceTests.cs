// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Text.RegularExpressions;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Tests;

/// <summary>
/// Provider-neutral guard that the Jobs lease paths let the DATABASE own ownership time. It drives the real
/// production methods (<c>BasePersistenceProvider</c> + the EF claim strategy) against a real container, captures
/// the SQL they emit through an interceptor on the real Jobs DbContext, and asserts three things about every
/// statement that touches the lease expiry column:
/// <list type="number">
/// <item>
/// <b>The negative invariant (primary).</b> No lease predicate and no lease-deadline write may bind a
/// <em>timestamp parameter</em>. A duration parameter (the lease seconds) is fine and expected — an absolute
/// instant is not, because that is the app clock re-entering ownership math.
/// </item>
/// <item>
/// <b>The positive invariant.</b> The clock in those fragments is the provider's own server-clock function,
/// sourced from <see cref="IJobsCoordinationFixture.LeaseDatabaseClockSql" /> (the schedule advance:
/// <see cref="IJobsCoordinationFixture.EfTranslatedDatabaseClockSql" />) rather than hard-coded.
/// </item>
/// <item>
/// <b>The transaction-scope invariant.</b> A statement that WRITES a lease deadline must run in autocommit. On
/// PostgreSQL the EF-translated clock is <c>now()</c> — transaction-start time — so wrapping a deadline write in
/// an explicit transaction would anchor the deadline to transaction-open and silently SHORTEN the lease by the
/// transaction's duration, letting a second node reclaim a row its owner still believes it holds. The production
/// code upholds this by construction; this suite is what enforces it.
/// </item>
/// </list>
/// The claims, acquires, and renewals are the exception. They run as fenced raw commands on the context's connection,
/// which an EF interceptor never sees, and their clock is the dialect's per-statement clock token, so they cannot fall
/// back to an EF-translated or client-evaluated <c>DateTime.UtcNow</c>. Those tests prove the store owns the clock by
/// outcome instead: the node runs ten minutes ahead, and every deadline must land one lease duration after the store's
/// clock.
/// </summary>
public abstract class JobsDatabaseClockConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    private static readonly TimeSpan _LeaseDuration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan _Tolerance = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan _NodeAhead = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The claims and acquires run as fenced raw commands on the context's connection, which an EF interceptor never
    /// sees, so this proves the database owns their clock by outcome: the node runs ten minutes ahead of the store,
    /// every lease it is granted still expires one lease duration after the store's clock, and a row the store does not
    /// consider due is refused although the node believes it is. Both the native and the generic claim are driven.
    /// </summary>
    [Fact]
    public virtual async Task claim_and_acquire_lease_sql_is_owned_by_the_database_clock()
    {
        foreach (var useNativeClaims in (bool[])[true, false])
        {
            await _AssertClaimsUseTheDatabaseClockAsync(useNativeClaims, AbortToken);
        }
    }

    /// <summary>
    /// Rescheduling with an offset above <c>int.MaxValue</c> seconds (~68.1 years) must not overflow SQL Server's
    /// 32-bit <c>DATEADD</c> argument and must schedule the retry at the expected future database instant.
    /// </summary>
    [Fact]
    public virtual async Task reschedule_retry_handles_multi_decade_database_clock_offset()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("clock-large-offset", cancellationToken: ct);
        var persistence = host.Persistence;

        var timeJob = new TimeJobEntity { Id = Guid.NewGuid(), Function = "clock-large-offset-time" };
        await persistence.AddTimeJobsAsync([timeJob], ct);
        var acquired = (await persistence.AcquireImmediateTimeJobsAsync([timeJob.Id], ct))
            .Should()
            .ContainSingle()
            .Subject;

        var offset = TimeSpan.FromDays(30_000) + TimeSpan.FromSeconds(45) + TimeSpan.FromMilliseconds(250);
        var storeBefore = await fixture.ReadStoreUtcNowAsync(ct);

        var status = await persistence.RescheduleTimeJobRetryAsync(
            JobsLeaseTables.TimeJob(timeJob.Id, acquired.Lease.Generation),
            retryCount: 1,
            retryAfter: offset,
            cancellationToken: ct
        );

        var storeAfter = await fixture.ReadStoreUtcNowAsync(ct);

        status.Should().Be(JobStatus.Idle);
        var stored = await persistence.GetTimeJobByIdAsync(timeJob.Id, ct);
        stored.Should().NotBeNull();
        stored!.ScheduledAt.Should().NotBeNull();
        stored.ScheduledAt!.Value.Should().BeOnOrAfter(storeBefore.Add(offset) - _Tolerance);
        stored.ScheduledAt.Value.Should().BeOnOrBefore(storeAfter.Add(offset) + _Tolerance);
    }

    /// <summary>
    /// A renewal slides the lease from the store's clock, not the renewing node's: the node runs ten minutes ahead,
    /// the lease is cut short first so a renewal that wrote nothing would show, and the renewed expiry must land one
    /// lease duration after the store's clock.
    /// </summary>
    [Fact]
    public virtual async Task lease_renewal_sql_is_owned_by_the_database_clock()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "clock-renew",
            timeProvider: await fixture.CreateSkewedNodeClockAsync(_NodeAhead, ct),
            leaseDuration: _LeaseDuration,
            cancellationToken: ct
        );
        var persistence = host.Persistence;

        var timeJob = new TimeJobEntity { Id = Guid.NewGuid(), Function = "clock-renew-time" };
        await persistence.AddTimeJobsAsync([timeJob], ct);
        var acquired = (await persistence.AcquireImmediateTimeJobsAsync([timeJob.Id], ct))
            .Should()
            .ContainSingle()
            .Subject;

        var cronId = Guid.NewGuid();
        var occurrenceId = Guid.NewGuid();
        await fixture.SeedCronJobAsync(cronId, "clock-renew-cron", "* * * * *", NodeDeathPolicy.Retry, ct);
        await fixture.SeedCronOccurrenceAsync(
            occurrenceId,
            cronId,
            (int)JobStatus.Idle,
            ownerId: null,
            NodeDeathPolicy.Retry,
            lockedUntil: null,
            FixedInstants.LongPast,
            ct
        );
        var acquiredOccurrence = (await persistence.AcquireImmediateCronOccurrencesAsync([occurrenceId], ct))
            .Should()
            .ContainSingle()
            .Subject;

        // Still live, but a minute from the end, so only a renewal that really wrote can reach the window below.
        var shortened = (await fixture.ReadStoreUtcNowAsync(ct)).AddMinutes(1);
        await fixture.OverwriteLeaseAsync(
            fixture.QualifiedTimeJobsTable,
            timeJob.Id,
            acquired.Lease with
            {
                ExpiresAt = shortened,
            },
            ct
        );
        await fixture.OverwriteLeaseAsync(
            fixture.QualifiedCronJobOccurrencesTable,
            occurrenceId,
            acquiredOccurrence.Lease with
            {
                ExpiresAt = shortened,
            },
            ct
        );

        var storeBefore = await fixture.ReadStoreUtcNowAsync(ct);
        (
            await persistence.RenewTimeJobLeaseAsync(
                JobsLeaseTables.TimeJob(timeJob.Id, acquired.Lease.Generation),
                acquired.Lease.Holder!,
                cancellationToken: ct
            )
        )
            .Should()
            .Be(JobLeaseRenewalResult.Active);
        (
            await persistence.RenewCronJobOccurrenceLeaseAsync(
                JobsLeaseTables.CronOccurrence(occurrenceId, acquiredOccurrence.Lease.Generation),
                acquiredOccurrence.Lease.Holder!,
                ct
            )
        )
            .Should()
            .Be(JobLeaseRenewalResult.Active);
        var storeAfter = await fixture.ReadStoreUtcNowAsync(ct);

        _AssertExpiresFromTheStoreClock(
            (await fixture.ReadTimeJobClaimTimestampsAsync(timeJob.Id, ct)).ExpiresAt,
            storeBefore,
            storeAfter,
            "renewed time job"
        );
        _AssertExpiresFromTheStoreClock(
            (await fixture.ReadCronOccurrenceClaimTimestampsAsync(occurrenceId, ct)).ExpiresAt,
            storeBefore,
            storeAfter,
            "renewed cron occurrence"
        );
    }

    private async Task _AssertClaimsUseTheDatabaseClockAsync(bool useNativeClaims, CancellationToken ct)
    {
        var path = useNativeClaims ? "native" : "generic";
        await using var host = await fixture.StartHostAsync(
            $"clock-claim-{path}",
            timeProvider: await fixture.CreateSkewedNodeClockAsync(_NodeAhead, ct),
            leaseDuration: _LeaseDuration,
            useNativeClaims: useNativeClaims,
            cancellationToken: ct
        );
        var persistence = host.Persistence;

        // Due in five minutes by the store, five minutes overdue by this node: the claim must refuse it.
        var notDue = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "clock-not-due",
            ScheduledAt = (await fixture.ReadStoreUtcNowAsync(ct)).AddMinutes(5),
        };
        await persistence.AddTimeJobsAsync([notDue], ct);
        var storedNotDue = (await persistence.GetTimeJobByIdAsync(notDue.Id, ct))!;
        (await persistence.QueueTimeJobsAsync([storedNotDue], ct).ToArrayAsync(ct))
            .Should()
            .BeEmpty("the store decides due-ness, and by its clock the row is not due ({0} claim)", path);

        var scheduled = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "clock-scheduled",
            ScheduledAt = await fixture.ReadStoreUtcNowAsync(ct),
        };
        var timedOut = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "clock-timed-out",
            ScheduledAt = (await fixture.ReadStoreUtcNowAsync(ct)).AddMinutes(-5),
        };
        var immediate = new TimeJobEntity { Id = Guid.NewGuid(), Function = "clock-immediate" };
        var cronId = Guid.NewGuid();
        await fixture.SeedCronJobAsync(cronId, "clock-cron", "* * * * *", NodeDeathPolicy.Retry, ct);

        var storeBefore = await fixture.ReadStoreUtcNowAsync(ct);

        await persistence.AddTimeJobsAsync([scheduled], ct);
        var storedScheduled = (await persistence.GetTimeJobByIdAsync(scheduled.Id, ct))!;
        (await persistence.QueueTimeJobsAsync([storedScheduled], ct).ToArrayAsync(ct))
            .Should()
            .ContainSingle()
            .Which.Id.Should()
            .Be(scheduled.Id);

        await persistence.AddTimeJobsAsync([timedOut], ct);
        (await persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct))
            .Should()
            .ContainSingle()
            .Which.Id.Should()
            .Be(timedOut.Id);

        await persistence.AddTimeJobsAsync([immediate], ct);
        (await persistence.AcquireImmediateTimeJobsAsync([immediate.Id], ct)).Should().ContainSingle();

        var occurrence = (
            await persistence
                .QueueCronJobOccurrencesAsync(
                    (
                        (await fixture.ReadStoreUtcNowAsync(ct)).AddMinutes(1),
                        [
                            new JobManagerDispatchContext(cronId)
                            {
                                FunctionName = "clock-cron",
                                Expression = "* * * * *",
                            },
                        ]
                    ),
                    ct
                )
                .ToArrayAsync(ct)
        )
            .Should()
            .ContainSingle()
            .Subject;

        var storeAfter = await fixture.ReadStoreUtcNowAsync(ct);

        (Guid Id, string Name)[] timeJobClaims =
        [
            (scheduled.Id, "scheduled claim"),
            (timedOut.Id, "timed-out claim"),
            (immediate.Id, "immediate acquire"),
        ];

        foreach (var (id, name) in timeJobClaims)
        {
            _AssertExpiresFromTheStoreClock(
                (await fixture.ReadTimeJobClaimTimestampsAsync(id, ct)).ExpiresAt,
                storeBefore,
                storeAfter,
                $"{name} ({path})"
            );
        }

        _AssertExpiresFromTheStoreClock(
            (await fixture.ReadCronOccurrenceClaimTimestampsAsync(occurrence.Id, ct)).ExpiresAt,
            storeBefore,
            storeAfter,
            $"cron occurrence claim ({path})"
        );
    }

    // A lease the node stamped from its own clock would land ten minutes past this window.
    private static void _AssertExpiresFromTheStoreClock(
        DateTimeOffset? expiresAt,
        DateTimeOffset storeBefore,
        DateTimeOffset storeAfter,
        string what
    )
    {
        expiresAt.Should().NotBeNull("the {0} must stamp a lease deadline", what);
        expiresAt!
            .Value.Should()
            .BeOnOrAfter(
                storeBefore + _LeaseDuration - _Tolerance,
                "the {0} deadline comes from the store's clock",
                what
            )
            .And.BeOnOrBefore(
                storeAfter + _LeaseDuration + _Tolerance,
                "the {0} deadline comes from the store's clock",
                what
            );
    }

    /// <summary>
    /// Every test in this suite acquires a row and asserts on the SQL that ran. An acquire returns nothing once the node
    /// has lost its coordination membership, so a heartbeat that stalls under a loaded run must not cost this host its
    /// membership, or the suite fails on a missing row rather than on the clock it is guarding.
    /// </summary>
    [Fact]
    public virtual async Task intercepted_host_keeps_its_owner_identity_across_a_heartbeat_stall()
    {
        var ct = AbortToken;
        var clock = new StallingTimeProvider();
        await using var host = await fixture.StartInterceptedHostAsync(
            "clock-stall",
            new LeaseSqlCapture(),
            _LeaseDuration,
            clock,
            cancellationToken: ct
        );
        var persistence = host.Persistence;

        // A two-second stall: what a busy container or a starved thread pool can impose on one heartbeat.
        // Waiting out three heartbeat intervals lets the loop observe it.
        clock.Stall(TimeSpan.FromSeconds(2));
        // real-wait: the intercepted host's heartbeat runs on real time, so the stall shows only after it
        await Task.Delay(3 * JobsCoordinationFixtureExtensions.SteadyHeartbeatInterval, ct);

        var timeJob = new TimeJobEntity { Id = Guid.NewGuid(), Function = "clock-stall-time" };
        await persistence.AddTimeJobsAsync([timeJob], ct);

        (await persistence.AcquireImmediateTimeJobsAsync([timeJob.Id], ct)).Should().ContainSingle();
    }

    [Fact]
    public virtual async Task reclaim_and_release_sweep_sql_is_owned_by_the_database_clock()
    {
        var ct = AbortToken;
        var capture = new LeaseSqlCapture();
        await using var host = await fixture.StartInterceptedHostAsync(
            "clock-sweep",
            capture,
            _LeaseDuration,
            cancellationToken: ct
        );
        var persistence = host.Persistence;

        var timeJob = new TimeJobEntity { Id = Guid.NewGuid(), Function = "clock-sweep-time" };
        await persistence.AddTimeJobsAsync([timeJob], ct);
        var acquired = (await persistence.AcquireImmediateTimeJobsAsync([timeJob.Id], ct))
            .Should()
            .ContainSingle()
            .Subject;

        capture.Clear();

        // The sweeps below are the statements that DO run inside an explicit transaction. They may read the
        // lease and end it; they may never write a deadline. That is the invariant the
        // shared assertion enforces — a deadline write here would be anchored to transaction-open.
        await persistence.ReclaimStalledTimeJobsAsync(ct);
        await persistence.ReclaimStalledCronJobOccurrencesAsync(ct);
        await persistence.ReleaseDeadNodeTimeJobResourcesAsync("dead-node@1", ct);
        await persistence.ReleaseDeadNodeOccurrenceResourcesAsync("dead-node@1", ct);
        await persistence.ReleaseAcquiredTimeJobsAsync(
            [JobsLeaseTables.TimeJob(timeJob.Id, acquired.Lease.Generation)],
            acquired.Lease.Holder!,
            ct
        );
        await persistence.ReleaseAcquiredCronJobOccurrencesAsync(
            [JobsLeaseTables.CronOccurrence(Guid.NewGuid(), 1)],
            acquired.Lease.Holder!,
            ct
        );

        _AssertDatabaseOwnsTheLeaseClock(capture, expectDeadlineWrites: false, expectPredicates: true);
        capture
            .Statements.SelectMany(LeaseSqlAnalysis.LeaseDeadlineWrites)
            .Should()
            .BeEmpty("a sweep runs in an explicit transaction and must never stamp a lease deadline");
    }

    /// <summary>
    /// The cron schedule advance is the scheduling counterpart of a lease stamp, and it fails the same way: if the
    /// due-ness comparison is made by the advancing node instead of the store, a node whose clock runs ahead advances
    /// a definition the store does not consider due, and one whose clock lags stalls a definition that is. This is the
    /// decisive guard — a skewed <c>TimeProvider</c> cannot catch the regression, because a client-evaluated
    /// <c>DateTime.UtcNow</c> ignores <c>TimeProvider</c> entirely and would sail past an injected skew.
    /// </summary>
    [Fact]
    public virtual async Task schedule_advance_sql_is_owned_by_the_database_clock()
    {
        var ct = AbortToken;
        var capture = new LeaseSqlCapture();
        await using var host = await fixture.StartInterceptedHostAsync(
            "clock-advance",
            capture,
            _LeaseDuration,
            cancellationToken: ct
        );
        var persistence = host.Persistence;

        // Seeded due five minutes ago per the STORE's clock, so the due-ness arm has to be satisfied by the
        // database rather than by whatever this process believes the time is.
        var cronId = Guid.NewGuid();
        await fixture.SeedCronJobAsync(
            cronId,
            "clock-advance-cron",
            "* * * * *",
            NodeDeathPolicy.Retry,
            ct,
            reconciledThroughOffsetSeconds: -600,
            nextDueOffsetSeconds: -300
        );
        var seeded = await fixture.ReadCronSchedulePositionAsync(cronId, ct);

        capture.Clear();

        var advanced = await persistence.AdvanceCronScheduleAsync(
            _Advance(cronId, seeded, requireProjectionDue: false),
            ct
        );

        // An affected count of 1 is what proves the captured SQL is the live advance path rather than a shape we
        // merely rehearsed.
        advanced.Should().NotBeNull();

        // Scope to the schedule-position statements. Background sweeps on the TimeJobs lease run concurrently and
        // legitimately inside explicit transactions (they release leases, never stamp deadlines), so asserting over
        // every captured statement would indict unrelated work and flake on whichever sweep happened to land in
        // the window.
        var statements = capture
            .Statements.Where(statement => LeaseSqlAnalysis.TouchesSchedulePositionColumn(statement.Sql))
            .ToArray();
        statements.Should().NotBeEmpty("the advance must have put at least one statement on the wire");

        statements
            .Should()
            .AllSatisfy(statement =>
                statement
                    .InExplicitTransaction.Should()
                    .BeFalse(
                        "the advance and its read-back must run in autocommit: PostgreSQL freezes now() at "
                            + "transaction-open, so inside a transaction the store instant this returns would be "
                            + "stale by the transaction's age. Statement: {0}",
                        statement.Sql
                    )
            );

        // The read-back is what carries the store's clock to the caller, so it must ask the server rather than
        // bind an instant this node computed.
        statements
            .Should()
            .Contain(
                statement => statement.Sql.Contains(fixture.EfTranslatedDatabaseClockSql, StringComparison.Ordinal),
                "the store instant returned to the caller must be read from the provider's server clock"
            );

        // Now drive the due-ness arm and assert the comparison itself belongs to the database.
        capture.Clear();
        var afterAdvance = await fixture.ReadCronSchedulePositionAsync(cronId, ct);

        await persistence.AdvanceCronScheduleAsync(_Advance(cronId, afterAdvance, requireProjectionDue: true), ct);

        var duePredicates = capture
            .Statements.SelectMany(statement =>
                LeaseSqlAnalysis.ProjectionDuePredicates(statement).Select(fragment => (statement, fragment))
            )
            .ToArray();

        duePredicates
            .Should()
            .NotBeEmpty("the due-ness arm was requested, so a projection comparison must be on the wire");

        foreach (var (statement, predicate) in duePredicates)
        {
            _AssertDatabaseClockFragment(
                statement,
                predicate,
                fixture.EfTranslatedDatabaseClockSql,
                "due-ness comparison",
                "the advancing node's clock cannot decide what is due",
                "due-ness must be evaluated against the provider's server clock"
            );
        }
    }

    private static CronScheduleAdvance _Advance(
        Guid cronId,
        CronSchedulePosition observed,
        bool requireProjectionDue
    ) =>
        new()
        {
            CronJobId = cronId,
            ObservedReconciledThrough = observed.ReconciledThrough,
            ObservedNextDueAt = observed.NextDueAt,
            ExpectedScheduleRevision = 0L,
            ReconciledThrough = observed.NextDueAt,
            NextDueAt = observed.NextDueAt.AddMinutes(1),
            RequireProjectionDue = requireProjectionDue,
        };

    /// <summary>The system clock, except that elapsed-time measurements can be made to jump forward.</summary>
    private sealed class StallingTimeProvider : TimeProvider
    {
        private long _stallTicks;

        public void Stall(TimeSpan duration) =>
            Interlocked.Add(ref _stallTicks, (long)(duration.TotalSeconds * TimestampFrequency));

        public override long GetTimestamp() => System.GetTimestamp() + Interlocked.Read(ref _stallTicks);
    }

    private void _AssertDatabaseOwnsTheLeaseClock(
        LeaseSqlCapture capture,
        bool expectDeadlineWrites,
        bool expectPredicates
    )
    {
        var statements = capture.Statements;
        statements.Should().NotBeEmpty("the production lease path must have put at least one statement on the wire");

        var deadlineWrites = 0;
        var predicates = 0;

        foreach (var statement in statements)
        {
            foreach (var write in LeaseSqlAnalysis.LeaseDeadlineWrites(statement))
            {
                deadlineWrites++;
                _AssertDatabaseClockFragment(
                    statement,
                    write,
                    fixture.LeaseDatabaseClockSql,
                    "lease deadline",
                    "an app clock is back in ownership math",
                    "the lease deadline must be stamped from the provider's server clock"
                );
                statement
                    .InExplicitTransaction.Should()
                    .BeFalse(
                        "a lease-deadline write must run in autocommit: inside an explicit transaction PostgreSQL's "
                            + "now() is frozen at transaction-open, which shortens the lease by the transaction's "
                            + "duration. Statement: {0}",
                        statement.Sql
                    );
            }

            foreach (var predicate in LeaseSqlAnalysis.LeasePredicates(statement))
            {
                predicates++;
                _AssertDatabaseClockFragment(
                    statement,
                    predicate,
                    fixture.LeaseDatabaseClockSql,
                    "lease-expiry comparison",
                    "a remote node's clock cannot decide ownership",
                    "lease expiry must be evaluated against the provider's server clock"
                );
            }
        }

        if (expectDeadlineWrites)
        {
            deadlineWrites.Should().BePositive("the driven path is supposed to stamp a lease deadline");
        }

        if (expectPredicates)
        {
            predicates.Should().BePositive("the driven path is supposed to compare a lease deadline");
        }
    }

    private static void _AssertDatabaseClockFragment(
        CapturedSqlStatement statement,
        LeaseSqlFragment fragment,
        string expectedClockSql,
        string clauseKind,
        string appClockReason,
        string clockReason
    )
    {
        fragment
            .TemporalParameters.Should()
            .BeEmpty(
                "the {0} in '{1}' must be owned by the database, but it binds the timestamp parameter(s) {2} — {3}. Statement: {4}",
                clauseKind,
                fragment.Fragment,
                string.Join(", ", fragment.TemporalParameters.Select(name => _Describe(statement, name))),
                appClockReason,
                statement.Sql
            );
        fragment.Fragment.Should().Contain(expectedClockSql, clockReason);
    }

    private static string _Describe(CapturedSqlStatement statement, string name) =>
        statement.Parameters.TryGetValue(name, out var parameter)
            ? $"{name} ({parameter.DbType} = {parameter.Value})"
            : $"{name} (not bound — capture and SQL disagree)";
}

/// <summary>
/// Captures every command the REAL Jobs DbContext executes, along with its parameters and whether it ran inside an
/// explicit transaction. Attached through <see cref="JobsCoordinationFixtureExtensions.BuildInterceptedHost" />, so
/// what it records is production SQL, not a synthetic rehearsal of it.
/// </summary>
public sealed class LeaseSqlCapture : DbCommandInterceptor
{
    private readonly Lock _lock = new();
    private readonly List<CapturedSqlStatement> _statements = [];
    private readonly List<(Func<CapturedSqlStatement, bool> Match, TaskCompletionSource Seen)> _waiters = [];

    /// <summary>
    /// Completes when a captured statement satisfies <paramref name="match"/>, counting statements already captured,
    /// so a test waits for the command to go on the wire instead of sleeping until it probably has.
    /// </summary>
    public Task WaitForStatementAsync(Func<CapturedSqlStatement, bool> match)
    {
        lock (_lock)
        {
            if (_statements.Exists(statement => match(statement)))
            {
                return Task.CompletedTask;
            }

            var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((match, seen));

            return seen.Task;
        }
    }

    /// <summary>Only statements that touch the lease column — everything else is noise for this guard.</summary>
    public IReadOnlyList<CapturedSqlStatement> Statements
    {
        get
        {
            lock (_lock)
            {
                return [.. _statements];
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _statements.Clear();
        }
    }

    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result
    )
    {
        _Capture(command);
        return base.NonQueryExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default
    )
    {
        _Capture(command);
        return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result
    )
    {
        _Capture(command);
        return base.ReaderExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default
    )
    {
        _Capture(command);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override InterceptionResult<object> ScalarExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<object> result
    )
    {
        _Capture(command);
        return base.ScalarExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<object> result,
        CancellationToken cancellationToken = default
    )
    {
        _Capture(command);
        return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
    }

    private void _Capture(DbCommand command)
    {
        if (
            !LeaseSqlAnalysis.TouchesLeaseColumn(command.CommandText)
            && !LeaseSqlAnalysis.TouchesSchedulePositionColumn(command.CommandText)
        )
        {
            return;
        }

        var parameters = new Dictionary<string, CapturedSqlParameter>(StringComparer.OrdinalIgnoreCase);

        foreach (DbParameter parameter in command.Parameters)
        {
            var name = parameter.ParameterName.TrimStart('@');
            parameters[name] = new CapturedSqlParameter(name, parameter.DbType, parameter.Value);
        }

        var statement = new CapturedSqlStatement(
            command.CommandText,
            InExplicitTransaction: command.Transaction is not null,
            parameters
        );

        lock (_lock)
        {
            _statements.Add(statement);
            _waiters.RemoveAll(waiter =>
            {
                if (!waiter.Match(statement))
                {
                    return false;
                }

                waiter.Seen.TrySetResult();

                return true;
            });
        }
    }
}

/// <summary>One command as it went on the wire.</summary>
public sealed record CapturedSqlStatement(
    string Sql,
    bool InExplicitTransaction,
    IReadOnlyDictionary<string, CapturedSqlParameter> Parameters
);

/// <summary>One bound parameter. <see cref="IsTemporal" /> is the whole point: a duration is fine, an instant is not.</summary>
public sealed record CapturedSqlParameter(string Name, DbType DbType, object? Value)
{
    public bool IsTemporal =>
        Value is DateTimeOffset or DateTimeOffset
        || DbType is DbType.Date or DbType.DateTime or DbType.DateTime2 or DbType.DateTimeOffset or DbType.Time;
}

/// <summary>A lease-expiry assignment or comparison, isolated from the rest of the statement.</summary>
public sealed record LeaseSqlFragment(string Fragment, IReadOnlyList<string> TemporalParameters);

/// <summary>
/// Pulls the lease-expiry clauses out of a captured statement. Deliberately dialect-agnostic: it keys on the
/// column identifier (<c>lease_expires_at</c> on Postgres, which leaves snake_case identifiers unquoted, and <c>[LeaseExpiresAt]</c> or <c>"LeaseExpiresAt"</c> on SQL Server) and on which
/// parameters the clause references, never on how a provider happens to spell its clock.
/// </summary>
public static partial class LeaseSqlAnalysis
{
    // Words that end the clause we are reading. INTERVAL / CAST / DATEADD arguments are intentionally absent: they
    // belong to the lease expression and must stay inside the fragment.
    private static readonly string[] _ClauseTerminators =
    [
        "AND",
        "OR",
        "WHERE",
        "FROM",
        "RETURNING",
        "ORDER",
        "GROUP",
        "LIMIT",
        "OFFSET",
        "OUTPUT",
        "UNION",
        "ON",
        "WHEN",
        "THEN",
        "ELSE",
        "END",
    ];

    public static bool TouchesLeaseColumn(string sql) => LeaseColumn.IsMatch(sql);

    /// <summary>Whether the statement mentions the dispatch projection — the cron scheduling counterpart of the lease.</summary>
    public static bool TouchesSchedulePositionColumn(string sql) => ProjectionColumn.IsMatch(sql);

    /// <summary>Assignments of a lease deadline: <c>LeaseExpiresAt = &lt;expression&gt;</c>, excluding a write of NULL.</summary>
    public static IEnumerable<LeaseSqlFragment> LeaseDeadlineWrites(CapturedSqlStatement statement) =>
        _Clauses(statement, LeaseColumn)
            .Where(clause =>
                string.Equals(clause.Operator, "=", StringComparison.Ordinal)
                && !string.Equals(clause.Fragment.Trim(), "NULL", StringComparison.OrdinalIgnoreCase)
            )
            .Select(clause => _Describe(clause.Fragment, statement));

    /// <summary>Ownership comparisons: <c>LeaseExpiresAt &lt;= &lt;clock&gt;</c> and friends. <c>IS NULL</c> tests carry no clock and are skipped.</summary>
    public static IEnumerable<LeaseSqlFragment> LeasePredicates(CapturedSqlStatement statement) =>
        _Predicates(statement, LeaseColumn);

    /// <summary>
    /// Due-ness comparisons on the dispatch projection: <c>NextDueAt &lt;= &lt;clock&gt;</c>. Deliberately excludes the
    /// <c>=</c> arm, because the advance's SET of the projection legitimately binds an app-derived timestamp parameter
    /// — deriving a fire time from a cron expression is tz-database authority, not store authority. It is the
    /// COMPARISON that must belong to the store.
    /// </summary>
    public static IEnumerable<LeaseSqlFragment> ProjectionDuePredicates(CapturedSqlStatement statement) =>
        _Predicates(statement, ProjectionColumn);

    private static IEnumerable<LeaseSqlFragment> _Predicates(CapturedSqlStatement statement, Regex column) =>
        _Clauses(statement, column)
            .Where(clause => !string.Equals(clause.Operator, "=", StringComparison.Ordinal))
            .Select(clause => _Describe(clause.Fragment, statement));

    private static LeaseSqlFragment _Describe(string fragment, CapturedSqlStatement statement)
    {
        // An unresolvable parameter reference means the capture and the SQL disagree; count it as temporal so the
        // guard fails loud rather than passing a clause it cannot vouch for.
        var temporal = ParameterReference
            .Matches(fragment)
            .Select(match => match.Value.TrimStart('@'))
            .Where(name => !statement.Parameters.TryGetValue(name, out var parameter) || parameter.IsTemporal)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new LeaseSqlFragment(fragment, temporal);
    }

    private static IEnumerable<(string Operator, string Fragment)> _Clauses(
        CapturedSqlStatement statement,
        Regex column
    )
    {
        var sql = statement.Sql;

        foreach (Match match in column.Matches(sql))
        {
            var index = _SkipWhitespace(sql, match.Index + match.Length);
            var @operator = _ReadOperator(sql, index);

            if (@operator is null)
            {
                continue; // A select-list / insert-column-list occurrence, or an IS [NOT] NULL test.
            }

            yield return (@operator, _ReadClause(sql, index + @operator.Length));
        }
    }

    private static readonly string[] _Operators = ["<=", ">=", "<>", "!=", "<", ">", "="];

    private static string? _ReadOperator(string sql, int index)
    {
        if (index >= sql.Length)
        {
            return null;
        }

        return Array.Find(_Operators, candidate =>
            index + candidate.Length <= sql.Length
            && string.CompareOrdinal(sql, index, candidate, 0, candidate.Length) == 0
        );
    }

    /// <summary>Reads the expression that follows the operator, up to the end of its clause.</summary>
    private static string _ReadClause(string sql, int start)
    {
        var depth = 0;
        var index = start;

        while (index < sql.Length)
        {
            var current = sql[index];

            if (current == '\'')
            {
                index = _SkipStringLiteral(sql, index);
                continue;
            }

            if (current == '(')
            {
                depth++;
                index++;
                continue;
            }

            if (current == ')')
            {
                if (depth == 0)
                {
                    break;
                }

                depth--;
                index++;
                continue;
            }

            if (depth == 0 && current == ',')
            {
                break;
            }

            if (char.IsLetter(current))
            {
                var word = _ReadWord(sql, index);

                if (depth == 0 && _ClauseTerminators.Contains(word, StringComparer.OrdinalIgnoreCase))
                {
                    break;
                }

                index += word.Length;
                continue;
            }

            index++;
        }

        return sql[start..index].Trim();
    }

    private static string _ReadWord(string sql, int index)
    {
        var end = index;
        while (end < sql.Length && (char.IsLetterOrDigit(sql[end]) || sql[end] == '_'))
        {
            end++;
        }

        return sql[index..end];
    }

    private static int _SkipStringLiteral(string sql, int index)
    {
        index++; // opening quote

        while (index < sql.Length)
        {
            if (sql[index] != '\'')
            {
                index++;
                continue;
            }

            // '' is an escaped quote inside the literal.
            if (index + 1 < sql.Length && sql[index + 1] == '\'')
            {
                index += 2;
                continue;
            }

            return index + 1;
        }

        return index;
    }

    private static int _SkipWhitespace(string sql, int index)
    {
        while (index < sql.Length && char.IsWhiteSpace(sql[index]))
        {
            index++;
        }

        return index;
    }

    [GeneratedRegex(
        "@[A-Za-z0-9_]+",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex ParameterReference { get; }

    // Column reference as each dialect spells it: quoted PascalCase on SQL Server, bare snake_case on Postgres. A bare occurrence in a SELECT list or INSERT column list is
    // matched too, but carries no operator, so it falls out below.
    [GeneratedRegex(
        """["\[]LeaseExpiresAt["\]]|\blease_expires_at\b""",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex LeaseColumn { get; }

    [GeneratedRegex(
        """["\[]NextDueAt["\]]|\bnext_due_at\b""",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex ProjectionColumn { get; }
}
