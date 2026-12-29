// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;

namespace Tests;

/// <summary>
/// A job time is an instant, whatever offset the caller wrote it with. Every store must keep, claim, filter, sort, and
/// count by that instant, so these scenarios run against memory, SQLite, PostgreSQL, and SQL Server.
/// </summary>
/// <remarks>
/// Each scenario picks offsets whose wall-clock order contradicts the order of the instants. A store that drops the
/// offset, compares the text it wrote, or reads a value in its host's zone gives another answer.
/// </remarks>
public static class JobsInstantScenarios
{
    private const string _Function = "orders.report";
    private const string _CronFunction = "orders.sweep";

    private static readonly TimeSpan _FarEast = TimeSpan.FromHours(14);
    private static readonly TimeSpan _FarWest = TimeSpan.FromHours(-12);
    private static readonly TimeSpan _Cairo = TimeSpan.FromHours(2);
    private static readonly TimeSpan _Kolkata = new(5, 30, 0);

    /// <summary>Every stored time of a job, a cron definition, and an occurrence reads back as the instant written.</summary>
    public static async Task KeepsEveryStoredTimeAsTheSameInstantAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        CancellationToken cancellationToken
    )
    {
        var nineInCairo = new DateTimeOffset(2027, 1, 10, 9, 0, 0, _Cairo).AddTicks(1_234_560);
        var job = _Job(JobStatus.Succeeded, nineInCairo);
        var cron = _Cron(reconciledThrough: nineInCairo.ToOffset(_Kolkata), nextDueAt: nineInCairo.AddDays(1));
        var exhausted = _Cron(reconciledThrough: nineInCairo, nextDueAt: DateTimeOffset.MaxValue);
        await store.AddTimeJobsAsync([job], cancellationToken);
        await store.InsertCronJobsAsync([cron, exhausted], cancellationToken);

        var storedJob = await store.GetTimeJobByIdAsync(job.Id, cancellationToken);
        var storedCron = await store.GetCronJobByIdAsync(cron.Id, cancellationToken);
        var storedExhausted = await store.GetCronJobByIdAsync(exhausted.Id, cancellationToken);

        var sevenUtc = new DateTimeOffset(2027, 1, 10, 7, 0, 0, TimeSpan.Zero).AddTicks(1_234_560);
        storedJob!.ScheduledAt.Should().Be(sevenUtc);
        storedCron!.ReconciledThrough.Should().Be(sevenUtc);
        storedCron.NextDueAt.Should().Be(sevenUtc.AddDays(1));
        storedExhausted!
            .NextDueAt.Should()
            .Be(DateTimeOffset.MaxValue, "a schedule that never fires again keeps its mark");
    }

    /// <summary>
    /// The hour a fall-back repeats: two occurrences read 23:30 on the wall in Cairo, one hour apart. Both are stored,
    /// each at its own instant.
    /// </summary>
    public static async Task KeepsBothOccurrencesOfARepeatedHourAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        CancellationToken cancellationToken
    )
    {
        var cron = _Cron(reconciledThrough: FixedInstants.LongPast, nextDueAt: FixedInstants.FarFuture);
        await store.InsertCronJobsAsync([cron], cancellationToken);
        var summerTime = new DateTimeOffset(2026, 10, 29, 23, 30, 0, TimeSpan.FromHours(3));
        var standardTime = new DateTimeOffset(2026, 10, 29, 23, 30, 0, TimeSpan.FromHours(2));

        await store.InsertCronJobOccurrencesAsync(
            [_Occurrence(cron, JobStatus.Succeeded, standardTime), _Occurrence(cron, JobStatus.Succeeded, summerTime)],
            cancellationToken
        );

        var stored = await store.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cron.Id, cancellationToken);
        stored
            .Select(x => x.ScheduledAt)
            .Should()
            .BeEquivalentTo([
                new DateTimeOffset(2026, 10, 29, 20, 30, 0, TimeSpan.Zero),
                new DateTimeOffset(2026, 10, 29, 21, 30, 0, TimeSpan.Zero),
            ]);
    }

    /// <summary>
    /// A job that is due reads as tomorrow on its own wall clock, and one that is not due reads as yesterday. Only the
    /// first is claimed.
    /// </summary>
    public static async Task ClaimsAJobAtItsInstantAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var due = _Job(JobStatus.Idle, now.AddMinutes(-5).ToOffset(_FarEast));
        var notDue = _Job(JobStatus.Idle, now.AddHours(1).ToOffset(_FarWest));
        var cron = _Cron(reconciledThrough: FixedInstants.LongPast, nextDueAt: FixedInstants.FarFuture);
        var dueOccurrence = _Occurrence(cron, JobStatus.Idle, now.AddMinutes(-5).ToOffset(_FarEast));
        var laterOccurrence = _Occurrence(cron, JobStatus.Idle, now.AddHours(1).ToOffset(_FarWest));
        await store.AddTimeJobsAsync([due, notDue], cancellationToken);
        await store.InsertCronJobsAsync([cron], cancellationToken);
        await store.InsertCronJobOccurrencesAsync([dueOccurrence, laterOccurrence], cancellationToken);

        var peek = await store.GetEarliestTimeJobsAsync(cancellationToken);
        var claimed = await store.QueueTimedOutTimeJobsAsync(cancellationToken).ToListAsync(cancellationToken);
        var claimedOccurrences = await store
            .QueueTimedOutCronJobOccurrencesAsync(cancellationToken)
            .ToListAsync(cancellationToken);

        peek.Jobs.Should()
            .ContainSingle("a job past the peek window is left to the sweep")
            .Which.Id.Should()
            .Be(notDue.Id);
        claimed.Should().ContainSingle().Which.Id.Should().Be(due.Id);
        claimed[0].ScheduledAt.Should().BeCloseTo(due.ScheduledAt!.Value, TimeSpan.FromMilliseconds(1));
        claimedOccurrences.Should().ContainSingle().Which.Id.Should().Be(dueOccurrence.Id);
    }

    /// <summary>
    /// A claim takes a row only while its last change is the one the claim read. The store's own clock stamps that
    /// change when a node gives a claimed run back, and the next claim must find the row by that instant.
    /// </summary>
    public static async Task ClaimsAReleasedRunAgainAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var job = _Job(JobStatus.Idle, now.AddMinutes(-5));
        var cron = _Cron(reconciledThrough: FixedInstants.LongPast, nextDueAt: FixedInstants.FarFuture);
        var occurrence = _Occurrence(cron, JobStatus.Idle, now.AddMinutes(-5));
        await store.AddTimeJobsAsync([job], cancellationToken);
        await store.InsertCronJobsAsync([cron], cancellationToken);
        await store.InsertCronJobOccurrencesAsync([occurrence], cancellationToken);
        var claimedJob = await store.QueueTimedOutTimeJobsAsync(cancellationToken).SingleAsync(cancellationToken);
        var claimedOccurrence = await store
            .QueueTimedOutCronJobOccurrencesAsync(cancellationToken)
            .SingleAsync(cancellationToken);

        var nullTimeRows = () => store.ReleaseAcquiredTimeJobsAsync(null!, claimedJob.Lease.Holder!, cancellationToken);
        var emptyTimeOwner = () => store.ReleaseAcquiredTimeJobsAsync([], "", cancellationToken);
        var nullCronRows = () =>
            store.ReleaseAcquiredCronJobOccurrencesAsync(null!, claimedOccurrence.Lease.Holder!, cancellationToken);
        var emptyCronOwner = () => store.ReleaseAcquiredCronJobOccurrencesAsync([], "", cancellationToken);
        await nullTimeRows.Should().ThrowAsync<ArgumentNullException>();
        await emptyTimeOwner.Should().ThrowAsync<ArgumentException>();
        await nullCronRows.Should().ThrowAsync<ArgumentNullException>();
        await emptyCronOwner.Should().ThrowAsync<ArgumentException>();

        (await store.ReleaseAcquiredTimeJobsAsync([], claimedJob.Lease.Holder!, cancellationToken)).Should().BeEmpty();
        await store.ReleaseAcquiredCronJobOccurrencesAsync([], claimedOccurrence.Lease.Holder!, cancellationToken);

        (await store.QueueTimedOutTimeJobsAsync(cancellationToken).ToListAsync(cancellationToken)).Should().BeEmpty();
        (await store.QueueTimedOutCronJobOccurrencesAsync(cancellationToken).ToListAsync(cancellationToken))
            .Should()
            .BeEmpty();

        await store.ReleaseAcquiredTimeJobsAsync(
            [JobsLeaseTables.TimeJob(claimedJob.Id, claimedJob.Lease.Generation)],
            claimedJob.Lease.Holder!,
            cancellationToken
        );
        await store.ReleaseAcquiredCronJobOccurrencesAsync(
            [JobsLeaseTables.CronOccurrence(claimedOccurrence.Id, claimedOccurrence.Lease.Generation)],
            claimedOccurrence.Lease.Holder!,
            cancellationToken
        );

        var jobs = await store.QueueTimedOutTimeJobsAsync(cancellationToken).ToListAsync(cancellationToken);
        var occurrences = await store
            .QueueTimedOutCronJobOccurrencesAsync(cancellationToken)
            .ToListAsync(cancellationToken);
        jobs.Should().ContainSingle().Which.Id.Should().Be(job.Id);
        occurrences.Should().ContainSingle().Which.Id.Should().Be(occurrence.Id);
    }

    /// <summary>
    /// The run list filters by scheduled time and sorts time jobs and occurrences into one order of instants, whatever
    /// offsets the rows and the bounds were written with.
    /// </summary>
    public static async Task FiltersAndSortsRunsByInstantAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        CancellationToken cancellationToken
    )
    {
        var noon = new DateTimeOffset(2027, 1, 10, 12, 0, 0, TimeSpan.Zero);
        var cron = _Cron(reconciledThrough: FixedInstants.LongPast, nextDueAt: FixedInstants.FarFuture);
        var before = _Job(JobStatus.Succeeded, noon.AddTicks(-10).ToOffset(_FarEast));
        var first = _Job(JobStatus.Succeeded, noon.ToOffset(_FarEast));
        var second = _Occurrence(cron, JobStatus.Succeeded, noon.AddHours(1).ToOffset(_FarWest));
        var third = _Job(JobStatus.Succeeded, noon.AddHours(2).ToOffset(_Cairo));
        var atEnd = _Occurrence(cron, JobStatus.Succeeded, noon.AddHours(3).ToOffset(_FarWest));
        await store.InsertCronJobsAsync([cron], cancellationToken);
        await store.AddTimeJobsAsync([third, before, first], cancellationToken);
        await store.InsertCronJobOccurrencesAsync([atEnd, second], cancellationToken);
        var query = new JobRunQuery
        {
            ScheduledFrom = noon.ToOffset(_Kolkata),
            ScheduledBefore = noon.AddHours(3).ToOffset(_FarEast),
            SortBy = JobRunSortKey.ScheduledAt,
        };

        // One run per page, so the cursor carries the scheduled time across every boundary.
        List<JobRunSummary> runs = [];
        JobRunCursor? cursor = null;

        do
        {
            var page = await store.ListJobRunsAsync(query, cursor, pageSize: 1, cancellationToken);
            runs.AddRange(page.Runs);
            cursor = page.Next;
        } while (cursor is not null);

        runs.Select(x => x.Id).Should().Equal(first.Id, second.Id, third.Id);
        runs.Select(x => x.ScheduledAt).Should().Equal(noon, noon.AddHours(1), noon.AddHours(2));
        (await store.CountJobRunsAsync(query, cancellationToken: cancellationToken)).Count.Should().Be(3);
    }

    /// <summary>
    /// The recurring jobs are listed by the instant they were created, newest first, also when their own wall clocks
    /// say another order.
    /// </summary>
    public static async Task ListsRecurringJobsNewestFirstAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        CancellationToken cancellationToken
    )
    {
        var noon = new DateTimeOffset(2027, 1, 10, 12, 0, 0, TimeSpan.Zero);
        var middle = _Cron(reconciledThrough: FixedInstants.LongPast, nextDueAt: FixedInstants.FarFuture);
        middle.CreatedAt = noon.ToOffset(_FarEast);
        var newest = _Cron(reconciledThrough: FixedInstants.LongPast, nextDueAt: FixedInstants.FarFuture);
        newest.CreatedAt = noon.AddTicks(10).ToOffset(_FarWest);
        var oldest = _Cron(reconciledThrough: FixedInstants.LongPast, nextDueAt: FixedInstants.FarFuture);
        oldest.CreatedAt = noon.AddHours(-1).ToOffset(_Cairo);
        await store.InsertCronJobsAsync([middle, newest, oldest], cancellationToken);

        var listed = await store.GetCronJobsAsync(predicate: null, cancellationToken);

        listed.Select(x => x.Id).Should().Equal(newest.Id, middle.Id, oldest.Id);
    }

    /// <summary>
    /// The counts per bucket, per calendar day, and per overview window place each run by its instant. A day is a UTC
    /// day, so a run that reads as the next day on its own wall clock counts on the UTC day it falls in.
    /// </summary>
    public static async Task CountsRunsByInstantAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        CancellationToken cancellationToken
    )
    {
        var midnight = new DateTimeOffset(2027, 1, 11, 0, 0, 0, TimeSpan.Zero);
        var dayBefore = midnight.AddDays(-1);
        var lateOnTheFirstDay = midnight.AddHours(-1).ToOffset(_FarEast);
        var earlyOnTheSecondDay = midnight.AddHours(1).ToOffset(_FarWest);
        var cron = _Cron(reconciledThrough: FixedInstants.LongPast, nextDueAt: FixedInstants.FarFuture);
        await store.InsertCronJobsAsync([cron], cancellationToken);
        await store.AddTimeJobsAsync(
            [_Job(JobStatus.Succeeded, lateOnTheFirstDay), _Job(JobStatus.Failed, earlyOnTheSecondDay)],
            cancellationToken
        );
        await store.InsertCronJobOccurrencesAsync(
            [
                _Occurrence(cron, JobStatus.Succeeded, lateOnTheFirstDay),
                _Occurrence(cron, JobStatus.Failed, earlyOnTheSecondDay),
            ],
            cancellationToken
        );
        (DateTime, JobStatus, int)[] onePerDay =
        [
            (dayBefore.UtcDateTime, JobStatus.Succeeded, 1),
            (midnight.UtcDateTime, JobStatus.Failed, 1),
        ];

        var buckets = await store.CountJobRunsByBucketAsync(
            new JobRunQuery(),
            [dayBefore.ToOffset(_Cairo), midnight.ToOffset(_Kolkata), midnight.AddDays(1)],
            cancellationToken
        );
        var jobDays = await store.GetTimeJobDailyStatusCountsAsync(
            dayBefore.UtcDateTime,
            midnight.UtcDateTime,
            cancellationToken
        );
        var occurrenceDays = await store.GetCronOccurrenceDailyStatusCountsAsync(
            cron.Id,
            dayBefore.UtcDateTime,
            midnight.UtcDateTime,
            cancellationToken
        );
        var graph = await store.GetCronOccurrenceGraphStatusCountsAsync(
            cron.Id,
            midnight.UtcDateTime,
            cancellationToken
        );

        buckets.Should().HaveCount(2);
        buckets[0].Counts.Should().Equal(new Dictionary<JobStatus, int> { [JobStatus.Succeeded] = 2 });
        buckets[1].Counts.Should().Equal(new Dictionary<JobStatus, int> { [JobStatus.Failed] = 2 });
        jobDays.Should().BeEquivalentTo(onePerDay);
        occurrenceDays.Should().BeEquivalentTo(onePerDay);
        graph
            .Where(x => !x.IsRangeBoundary)
            .Select(x => (x.Date, x.Status, x.Count))
            .Should()
            .BeEquivalentTo(onePerDay);
    }

    /// <summary>The overview's window follows the instant it is given, whatever offset that carries.</summary>
    public static async Task CountsTheRunsBeforeAnInstantAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        CancellationToken cancellationToken
    )
    {
        var midnight = new DateTimeOffset(2027, 1, 11, 0, 0, 0, TimeSpan.Zero);
        await store.AddTimeJobsAsync(
            [
                _Job(JobStatus.Succeeded, midnight.AddHours(-1).ToOffset(_FarEast)),
                _Job(JobStatus.Failed, midnight.AddHours(1).ToOffset(_FarWest)),
            ],
            cancellationToken
        );

        var overview = await store.GetJobOverviewFiguresAsync(
            midnight.ToOffset(_FarWest),
            TimeSpan.FromSeconds(5),
            cancellationToken
        );

        // Each run ended at its scheduled time, so only the first one ended before midnight.
        overview.Current.Succeeded.Should().Be(1);
        overview.Current.Failed.Should().Be(0);
    }

    /// <summary>A change poll finds a row by the change marker the store stamped, on the insert and on an update.</summary>
    public static async Task PollsChangesByTheirMarkerAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var start = await store.GetChangeStartCursorAsync(cancellationToken);
        var job = _Job(JobStatus.Idle, FixedInstants.FarFuture.ToOffset(_Cairo));
        await store.AddTimeJobsAsync([job], cancellationToken);

        var inserted = await store.ReadChangesAsync(start, 10, TimeSpan.FromSeconds(5), cancellationToken);
        await store.RequestTimeJobCancellationAsync(job.Id, cancellationToken);
        var updated = await store.ReadChangesAsync(inserted.Cursor, 10, TimeSpan.FromSeconds(5), cancellationToken);

        var insertedAt = inserted.Changes.Should().ContainSingle(x => x.Id == job.Id).Which.ChangedAt;
        insertedAt.Should().BeCloseTo(now, TimeSpan.FromMinutes(1));
        updated.Changes.Should().ContainSingle(x => x.Id == job.Id).Which.ChangedAt.Should().BeOnOrAfter(insertedAt);
    }

    /// <summary>
    /// A cron occurrence the scheduler queues for an instant is one occurrence of that instant, on the UTC day it falls
    /// in, whatever offset the instant was passed with.
    /// </summary>
    public static async Task QueuesACronOccurrenceAtItsInstantAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        CancellationToken cancellationToken
    )
    {
        var midnight = new DateTimeOffset(2027, 1, 11, 0, 0, 0, TimeSpan.Zero);
        var dayBefore = midnight.AddDays(-1);
        var lateOnTheFirstDay = midnight.AddHours(-1).ToOffset(_FarEast);
        var cron = _Cron(reconciledThrough: FixedInstants.LongPast, nextDueAt: FixedInstants.FarFuture);
        await store.InsertCronJobsAsync([cron], cancellationToken);
        var context = new JobManagerDispatchContext(cron.Id)
        {
            FunctionName = cron.Function,
            Expression = cron.Expression,
        };

        var queued = await store
            .QueueCronJobOccurrencesAsync((lateOnTheFirstDay, [context]), cancellationToken)
            .ToListAsync(cancellationToken);

        var stored = await store.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cron.Id, cancellationToken);
        var days = await store.GetCronOccurrenceDailyStatusCountsAsync(
            cron.Id,
            dayBefore.UtcDateTime,
            midnight.UtcDateTime,
            cancellationToken
        );
        queued.Should().ContainSingle().Which.ScheduledAt.Should().Be(lateOnTheFirstDay);
        stored.Should().ContainSingle().Which.ScheduledAt.Should().Be(lateOnTheFirstDay);
        (DateTime, JobStatus, int)[] onTheFirstDay = [(dayBefore.UtcDateTime, JobStatus.Queued, 1)];
        days.Should().BeEquivalentTo(onTheFirstDay);
    }

    /// <summary>A workflow whose first step is due later becomes eligible at the instant that step is due.</summary>
    public static async Task KeepsTheInstantAWorkflowStartsAtAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        CancellationToken cancellationToken
    )
    {
        var startsAt = FixedInstants.FarFuture.ToOffset(_Cairo);
        var root = _Job(JobStatus.Idle, startsAt);
        root.WorkflowId = root.Id;
        var completion = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            WorkflowId = root.Id,
            Function = JobContract.WorkflowCompletionFunction,
            Status = JobStatus.Idle,
        };
        var instance = new JobWorkflowInstanceEntity
        {
            Id = root.Id,
            Name = "orders-report",
            RootFunction = root.Function,
            Status = JobWorkflowStatus.Running,
        };

        await store.AddWorkflowAsync(
            instance,
            root,
            completion,
            [],
            deadlineDuration: null,
            seeder: null,
            cancellationToken
        );

        var stored = await store.GetTimeJobByIdAsync(root.Id, cancellationToken);
        stored!.ScheduledAt.Should().Be(startsAt);
        stored.EligibleAt.Should().Be(startsAt);
    }

    private static TimeJobEntity _Job(JobStatus status, DateTimeOffset scheduledAt) =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = _Function,
            Status = status,
            ScheduledAt = scheduledAt,
            ExecutedAt = status is JobStatus.Succeeded or JobStatus.Failed ? scheduledAt.ToUniversalTime() : null,
        };

    private static CronJobEntity _Cron(DateTimeOffset reconciledThrough, DateTimeOffset nextDueAt) =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = _CronFunction,
            Expression = "0 0 9 * * *",
            ReconciledThrough = reconciledThrough,
            NextDueAt = nextDueAt,
        };

    private static CronJobOccurrenceEntity<CronJobEntity> _Occurrence(
        CronJobEntity cron,
        JobStatus status,
        DateTimeOffset scheduledAt
    ) =>
        new()
        {
            Id = Guid.NewGuid(),
            CronJobId = cron.Id,
            Function = cron.Function,
            Status = status,
            ScheduledAt = scheduledAt,
            ExecutedAt = status is JobStatus.Succeeded or JobStatus.Failed ? scheduledAt.ToUniversalTime() : null,
        };
}
