// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// The dashboard's reads on a relational store: one keyset run list over time jobs and cron occurrences, capped counts,
/// failure groups that apply the requeue rules and the cron exit rule in the query, Operation scopes frozen per command
/// with their compare-and-set writes, the Overview figures, per-function stats, and each cron job's last run. The
/// in-memory store runs the same scenarios in its own tests.
/// </summary>
public abstract class JobsDashboardReadsConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    private const string _Function = "billing.charge";
    private const string _CronFunction = "report.build";

    protected TFixture Fixture => fixture;

    [Fact]
    public virtual Task the_run_list_pages_both_kinds_in_scheduled_time_order_with_no_repeat_or_gap() =>
        _RunAsync("reads-paging", async (store, _, ct) =>
        {
            var at = _Minute(-60);
            var cron = await _SeedCronAsync(ct);
            var t0 = await _AddTimeJobAsync(store, JobStatus.Succeeded, at, ct);
            var o1 = await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, at.AddMinutes(1), ct);
            var t2 = await _AddTimeJobAsync(store, JobStatus.Succeeded, at.AddMinutes(2), ct);
            var o3 = await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, at.AddMinutes(3), ct);
            var t4 = await _AddTimeJobAsync(store, JobStatus.Succeeded, at.AddMinutes(4), ct);
            var o4 = await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, at.AddMinutes(4), ct);
            var o5 = await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, at.AddMinutes(5), ct);
            var t8 = await _AddTimeJobAsync(store, JobStatus.Succeeded, at.AddMinutes(8), ct);
            var o9 = await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, at.AddMinutes(9), ct);

            var oldestFirst = await _ReadAllPagesAsync(store, new JobRunQuery(), pageSize: 3, ct);
            var newestFirst = await _ReadAllPagesAsync(
                store,
                new JobRunQuery { SortDirection = ListSortDirection.Descending },
                4,
                ct
            );
            var occurrencesOnly = await _ReadAllPagesAsync(
                store,
                new JobRunQuery { CronJobId = cron },
                pageSize: 2,
                ct
            );

            oldestFirst.Should().Equal(t0, o1, t2, o3, t4, o4, o5, t8, o9);
            newestFirst.Should().Equal(o9, t8, o5, t4, o4, o3, t2, o1, t0);
            occurrencesOnly.Should().Equal(o1, o3, o4, o5, o9);
        });

    [Fact]
    public virtual Task a_search_matches_function_id_business_key_and_description_literally_ignoring_case() =>
        _RunAsync("reads-search", async (store, _, ct) =>
        {
            var at = _Minute(-60);
            var cron = await _SeedCronAsync(ct, function: "Reports.Export");
            var percent = _TimeJob(JobStatus.Succeeded, at);
            percent.Description = "Charge 50% off";
            var wildcard = _TimeJob(JobStatus.Succeeded, at.AddMinutes(1));
            wildcard.Description = "Charge 50x off";
            await store.AddTimeJobsAsync([percent, wildcard], ct);
            var occurrence = await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, at.AddMinutes(2), ct);

            Task<List<Guid>> searchAsync(string text) =>
                _ReadAllPagesAsync(store, new JobRunQuery { Text = text }, pageSize: 10, ct);

            (await searchAsync("50%")).Should().Equal(percent.Id);
            (await searchAsync("50% OFF")).Should().Equal(percent.Id);
            (await searchAsync("ge_50")).Should().BeEmpty();
            (await searchAsync("reports.export")).Should().Equal(occurrence);

            if (fixture.SupportsKeyedAndIdempotency)
            {
                var keyed = await store.ScheduleKeyedTimeJobAsync(
                    new JobKey("order-777"),
                    _KeyedCandidate(),
                    cancellationToken: ct
                );
                (await searchAsync("ORDER-777")).Should().Equal(keyed.RunId!.Value);
            }

            (await searchAsync(wildcard.Id.ToString("D")[..13].ToUpperInvariant())).Should().Equal(wildcard.Id);
            (await store.CountJobRunsAsync(new JobRunQuery { Text = "50%" }, cancellationToken: ct))
                .Should()
                .Be(new JobRunCount(1, Capped: false));
        });

    [Fact]
    public virtual Task a_run_serves_its_progress_time_only_once_it_reports_and_its_retry_settings() =>
        _RunAsync("reads-progress-retries", async (store, _, ct) =>
        {
            var at = _Minute(-60);
            var reporting = _TimeJob(JobStatus.Idle, at);
            reporting.Retries = 3;
            reporting.RetryDelays = [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60)];
            var silent = _TimeJob(JobStatus.Succeeded, at);
            await store.AddTimeJobsAsync([reporting, silent], ct);
            var claimed = (await store.AcquireImmediateTimeJobsAsync([reporting.Id], ct))
                .Should()
                .ContainSingle()
                .Subject;
            (
                await store.UpdateTimeJobProgressAsync(
                    JobsLeaseTables.TimeJob(reporting.Id, claimed.Lease.Generation),
                    new JobProgress(40),
                    ct
                )
            )
                .Should()
                .BeTrue();
            var cron = await _SeedCronAsync(ct);
            await _SetCronRetriesAsync(cron, 2, ct);
            var occurrence = await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, at, ct);

            var reported = (await store.GetJobRunAsync(reporting.Id, ct))!;
            var neverReported = (await store.GetJobRunAsync(silent.Id, ct))!;
            var listed = await store.ListJobRunsAsync(new JobRunQuery { CronJobId = cron }, null, 10, ct);

            reported.ProgressUpdatedAt.Should().NotBeNull();
            reported.Retries.Should().Be(3);
            reported
                .RetryDelays.Should()
                .Equal(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60));
            neverReported.ProgressUpdatedAt.Should().BeNull();
            neverReported.Retries.Should().Be(0);
            neverReported.RetryDelays.Should().BeNull();
            var occurrenceRun = listed.Runs.Should().ContainSingle().Subject;
            occurrenceRun.Id.Should().Be(occurrence);
            occurrenceRun.Retries.Should().Be(2);
        });

    [Fact]
    public virtual Task get_job_runs_batches_by_kind_and_omits_missing_ids() =>
        _RunAsync("reads-batch", async (store, _, ct) =>
        {
            var at = _Minute(-60);
            var cron = await _SeedCronAsync(ct);
            var t1 = await _AddTimeJobAsync(store, JobStatus.Succeeded, at, ct);
            var t2 = await _AddTimeJobAsync(store, JobStatus.Failed, at.AddMinutes(1), ct);
            var o1 = await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, at.AddMinutes(2), ct);
            var o2 = await _AddOccurrenceAsync(store, cron, JobStatus.Failed, at.AddMinutes(3), ct);
            var missing = Guid.NewGuid();

            var timeRuns = await store.GetJobRunsAsync(JobRunKind.TimeJob, [t1, t2, t1, missing, o1], ct);
            var occRuns = await store.GetJobRunsAsync(JobRunKind.CronJobOccurrence, [o1, o2, o2, missing, t1], ct);
            var emptyRuns = await store.GetJobRunsAsync(JobRunKind.TimeJob, [], ct);

            // Over 500 distinct IDs exercises the parameter-limit chunking loop.
            var chunkedQuery = new List<Guid>(505) { t1 };
            for (var i = 0; i < 503; i++)
            {
                chunkedQuery.Add(Guid.NewGuid());
            }
            chunkedQuery.Add(t2);
            var chunkedRuns = await store.GetJobRunsAsync(JobRunKind.TimeJob, chunkedQuery, ct);

            timeRuns.Keys.Should().BeEquivalentTo([t1, t2]);
            timeRuns[t1].Status.Should().Be(JobStatus.Succeeded);
            timeRuns[t2].Status.Should().Be(JobStatus.Failed);
            chunkedRuns.Keys.Should().BeEquivalentTo([t1, t2]);

            occRuns.Keys.Should().BeEquivalentTo([o1, o2]);
            occRuns[o1].Status.Should().Be(JobStatus.Succeeded);
            occRuns[o2].Status.Should().Be(JobStatus.Failed);

            emptyRuns.Should().BeEmpty();
        });

    [Fact]
    public virtual async Task a_count_over_ten_thousand_rows_stops_at_ten_thousand_and_reports_capped()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("reads-count", ct);
        var store = host.Persistence;
        var at = _Minute(-60);
        var first = await _AddTimeJobAsync(store, JobStatus.Succeeded, at, ct);
        await fixture.CopyRowAsync<TimeJobEntity>(
            first,
            Enumerable.Range(1, JobRunCount.DefaultCap).Select(index => at.AddSeconds(index)),
            ct
        );
        await _AddTimeJobAsync(store, JobStatus.Failed, at, ct, function: "other.job");

        var all = await store.CountJobRunsAsync(new JobRunQuery(), cancellationToken: ct);
        var other = await store.CountJobRunsAsync(
            new JobRunQuery { Functions = ["other.job"], Statuses = [JobStatus.Failed] },
            cancellationToken: ct
        );

        all.Should().Be(new JobRunCount(10_000, Capped: true));
        other.Should().Be(new JobRunCount(1, Capped: false));
    }

    [Fact]
    public virtual Task a_failed_occurrence_leaves_its_group_once_a_later_one_succeeds_and_a_failed_time_job_stays_until_requeued() =>
        _RunAsync("reads-groups", async (store, _, ct) =>
        {
            var at = _Minute(-60);
            var recentSince = FixedInstants.LongPast.AddHours(-1);
            var cron = await _SeedCronAsync(ct);
            await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, at.AddMinutes(-10), ct);
            await _AddOccurrenceAsync(store, cron, JobStatus.Failed, at, ct, fingerprint: "v1:occurrence");
            var job = await _AddTimeJobAsync(store, JobStatus.Failed, at, ct, fingerprint: "v1:time");
            await _AddTimeJobAsync(
                store,
                JobStatus.Failed,
                at,
                ct,
                fingerprint: "v1:time",
                executedAt: FixedInstants.LongPast.AddHours(-3)
            );

            var before = await store.GetJobFailureGroupsAsync(recentSince, null, ct);
            await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, at.AddMinutes(10), ct);
            var afterLaterSuccess = await store.GetJobFailureGroupsAsync(recentSince, null, ct);
            (await store.RequeueTimeJobAsync(job, traceParent: null, ct)).Should().Be(JobRequeueOutcome.Requeued);
            var afterRequeue = await store.GetJobFailureGroupsAsync(recentSince, null, ct);

            before
                .Select(x => (x.Function, x.FailureFingerprint, x.Count, x.RecentCount))
                .Should()
                .BeEquivalentTo([(_CronFunction, "v1:occurrence", 1, 1), (_Function, "v1:time", 2, 1)]);
            var timeGroup = afterLaterSuccess.Should().ContainSingle().Subject;
            timeGroup.Function.Should().Be(_Function);
            timeGroup.LastFailedAt.Should().BeAfter(timeGroup.FirstFailedAt);
            afterRequeue
                .Select(x => (x.Function, x.FailureFingerprint, x.Count))
                .Should()
                .Equal((_Function, "v1:time", 1));
        });

    [Fact]
    public virtual Task a_superseded_keyed_job_and_a_chain_member_are_not_actionable() =>
        _RunAsync("reads-actionable", async (store, _, ct) =>
        {
            var at = _Minute(-60);
            var plain = await _AddTimeJobAsync(store, JobStatus.Failed, at, ct);
            var child = _TimeJob(JobStatus.Failed, scheduledAt: null);
            var parent = _TimeJob(JobStatus.Failed, at);
            parent.Children = [child];
            await store.AddTimeJobsAsync([parent], ct);
            List<Guid> actionable = [plain];
            var superseded = Guid.Empty;

            if (fixture.SupportsKeyedAndIdempotency)
            {
                var key = new JobKey("reads-key");
                var first = await store.ScheduleKeyedTimeJobAsync(key, _KeyedCandidate(), cancellationToken: ct);
                var second = await store.ScheduleKeyedTimeJobAsync(key, _KeyedCandidate(), 1, ct);
                await _MarkTimeJobFailedAsync(first.RunId!.Value, ct);
                await _MarkTimeJobFailedAsync(second.RunId!.Value, ct);
                superseded = first.RunId.Value;
                actionable.Add(second.RunId.Value);
            }

            var query = new JobRunQuery { ActionableFailuresOnly = true };
            var count = await store.CountJobRunsAsync(query, cancellationToken: ct);
            var listed = await _ReadAllPagesAsync(store, query, pageSize: 10, ct);

            count.Should().Be(new JobRunCount(actionable.Count, Capped: false));
            listed.Should().BeEquivalentTo(actionable);

            if (fixture.SupportsKeyedAndIdempotency)
            {
                (await store.RequeueTimeJobAsync(superseded, traceParent: null, ct))
                    .Should()
                    .Be(JobRequeueOutcome.SupersededGeneration);
            }
        });

    [Fact]
    public virtual Task a_requeue_scope_leaves_out_a_run_changed_after_the_high_water_mark() =>
        _RunAsync("reads-requeue-scope", async (store, _, ct) =>
        {
            var at = _Minute(-60);
            var cron = await _SeedCronAsync(ct);
            var unchanged = await _AddTimeJobAsync(store, JobStatus.Failed, at, ct);
            var refailed = await _AddTimeJobAsync(store, JobStatus.Failed, at, ct);
            var occurrence = await _AddOccurrenceAsync(store, cron, JobStatus.Failed, at, ct);
            var highWater = (await store.GetLatestChangeMarkerAsync(ct))!.Value;
            var staleMarker = (await store.GetJobRunAsync(refailed, ct))!.ChangedAt;

            // A chunk requeued the run and it failed again after the Operation was confirmed.
            (await store.RequeueTimeJobAsync(refailed, traceParent: null, ct)).Should().Be(JobRequeueOutcome.Requeued);
            var claimed = (await store.AcquireImmediateTimeJobsAsync([refailed], ct)).Should().ContainSingle().Subject;
            var fail = new JobExecutionState
            {
                FunctionName = _Function,
                JobId = refailed,
                ClaimOwner = claimed.Lease.Holder!,
                ClaimGeneration = claimed.Lease.Generation,
            }.SetProperty(x => x.Status, JobStatus.Failed);
            (await store.UpdateTimeJobAsync(fail, ct)).Should().Be(1);

            var scope = _Scope(JobOperationKind.Requeue, highWater);
            var chunk = await store.ReadJobOperationScopeAsync(scope, after: null, chunkSize: 10, ct);
            var reach = await store.CountJobOperationScopeAsync(scope, cancellationToken: ct);

            chunk.Targets.Select(x => x.Id).Should().Equal(unchanged, occurrence);
            reach.Should().Be(new JobRunCount(2, Capped: false));
            var occurrenceMarker = chunk.Targets[1].ChangedAt;
            (await store.RequeueCronJobOccurrenceIfUnchangedAsync(occurrence, occurrenceMarker.AddTicks(-10), null, ct))
                .Should()
                .Be(JobRequeueOutcome.Conflict);
            (await store.RequeueCronJobOccurrenceIfUnchangedAsync(occurrence, occurrenceMarker, null, ct))
                .Should()
                .Be(JobRequeueOutcome.Requeued);
            (await store.RequeueTimeJobIfUnchangedAsync(refailed, staleMarker, traceParent: null, ct))
                .Should()
                .Be(JobRequeueOutcome.Conflict);
            (await store.RequeueTimeJobIfUnchangedAsync(unchanged, chunk.Targets[0].ChangedAt, null, ct))
                .Should()
                .Be(JobRequeueOutcome.Requeued);
            (await store.RequeueTimeJobIfUnchangedAsync(unchanged, chunk.Targets[0].ChangedAt, null, ct))
                .Should()
                .Be(JobRequeueOutcome.NotFailed, "a resent chunk changes nothing");
        });

    [Fact]
    public virtual Task a_cancel_scope_keeps_a_running_run_that_reported_progress_after_confirm() =>
        _RunAsync("reads-cancel-scope", async (store, _, ct) =>
        {
            var running = await _AddTimeJobAsync(store, JobStatus.Idle, _Minute(-60), ct);
            var claimed = (await store.AcquireImmediateTimeJobsAsync([running], ct)).Should().ContainSingle().Subject;
            var highWater = (await store.GetLatestChangeMarkerAsync(ct))!.Value;

            (
                await store.UpdateTimeJobProgressAsync(
                    JobsLeaseTables.TimeJob(running, claimed.Lease.Generation),
                    new JobProgress(40),
                    ct
                )
            )
                .Should()
                .BeTrue();
            var cancel = await store.ReadJobOperationScopeAsync(
                _Scope(JobOperationKind.Cancel, highWater),
                after: null,
                chunkSize: 10,
                ct
            );
            var delete = await store.ReadJobOperationScopeAsync(
                _Scope(JobOperationKind.Delete, highWater),
                after: null,
                chunkSize: 10,
                ct
            );

            cancel.Targets.Select(x => x.Id).Should().Equal(running);
            cancel.Targets[0].ChangedAt.Should().BeAfter(highWater, "the progress write advanced the marker");
            delete.Targets.Should().BeEmpty("a running run is never deleted");
        });

    [Fact]
    public virtual Task a_cancel_scope_leaves_out_a_run_created_after_confirm() =>
        _RunAsync("reads-cancel-created", async (store, _, ct) =>
        {
            var existing = await _AddTimeJobAsync(store, JobStatus.Idle, _Minute(-60), ct);
            var later = _TimeJob(JobStatus.Idle, _Minute(-60));
            later.CreatedAt = later.UpdatedAt = FixedInstants.LongPast.AddMinutes(2);
            (await store.AddTimeJobsAsync([later], ct)).Should().Be(1);
            var scope = _Scope(JobOperationKind.Cancel, (await store.GetLatestChangeMarkerAsync(ct))!.Value);

            var chunk = await store.ReadJobOperationScopeAsync(scope, after: null, chunkSize: 10, ct);
            var reach = await store.CountJobOperationScopeAsync(scope, cancellationToken: ct);

            chunk.Targets.Select(x => x.Id).Should().Equal(existing);
            reach.Should().Be(new JobRunCount(1, Capped: false));
        });

    [Fact]
    public virtual Task a_delete_applies_only_while_the_marker_is_unchanged() =>
        _RunAsync("reads-delete", async (store, _, ct) =>
        {
            var at = _Minute(-60);
            var cron = await _SeedCronAsync(ct);
            var job = await _AddTimeJobAsync(store, JobStatus.Failed, at, ct);
            var occurrence = await _AddOccurrenceAsync(store, cron, JobStatus.Failed, at, ct);
            var highWater = (await store.GetLatestChangeMarkerAsync(ct))!.Value;
            var chunk = await store.ReadJobOperationScopeAsync(
                _Scope(JobOperationKind.Delete, highWater),
                after: null,
                chunkSize: 1,
                ct
            );
            var next = await store.ReadJobOperationScopeAsync(
                _Scope(JobOperationKind.Delete, highWater),
                chunk.Next,
                chunkSize: 10,
                ct
            );
            var targets = chunk.Targets.Concat(next.Targets).ToArray();
            targets.Select(x => x.Id).Should().Equal(job, occurrence);

            (await store.RequeueTimeJobAsync(job, traceParent: null, ct)).Should().Be(JobRequeueOutcome.Requeued);
            var staleDelete = await store.RemoveTimeJobIfUnchangedAsync(job, targets[0].ChangedAt, ct);
            var delete = await store.RemoveCronJobOccurrenceIfUnchangedAsync(occurrence, targets[1].ChangedAt, ct);

            staleDelete.Should().BeFalse();
            (await store.GetTimeJobByIdAsync(job, ct)).Should().NotBeNull();
            delete.Should().BeTrue();
            (await store.GetCronJobOccurrenceByIdAsync(occurrence, ct)).Should().BeNull();
        });

    [Fact]
    public virtual Task a_delete_scope_and_guarded_delete_exclude_plain_fan_out_branches_and_join() =>
        _RunAsync("reads-delete-fanout", async (store, _, ct) =>
        {
            var at = _Minute(-60);
            var join = _TimeJob(JobStatus.Failed, at);
            join.JoinPolicy = JoinPolicy.AllSucceeded;
            join.RunCondition = RunCondition.OnSuccess;
            var branch1 = _TimeJob(JobStatus.Failed, at);
            branch1.JoinId = join.Id;
            branch1.RunCondition = RunCondition.OnSuccess;
            var branch2 = _TimeJob(JobStatus.Failed, at);
            branch2.JoinId = join.Id;
            branch2.RunCondition = RunCondition.OnSuccess;
            var fanOut = _TimeJob(JobStatus.Failed, at);
            fanOut.Children = [branch1, branch2, join];
            await store.AddTimeJobsAsync([fanOut], ct);

            var highWater = (await store.GetLatestChangeMarkerAsync(ct))!.Value;
            var scope = _Scope(JobOperationKind.Delete, highWater);

            var count = await store.CountJobOperationScopeAsync(scope, cancellationToken: ct);
            var chunk = await store.ReadJobOperationScopeAsync(scope, after: null, chunkSize: 10, ct);
            var branchRun = (await store.GetJobRunAsync(branch1.Id, ct))!;
            var joinRun = (await store.GetJobRunAsync(join.Id, ct))!;
            var branchDeleted = await store.RemoveTimeJobIfUnchangedAsync(branch1.Id, branchRun.ChangedAt, ct);
            var joinDeleted = await store.RemoveTimeJobIfUnchangedAsync(join.Id, joinRun.ChangedAt, ct);

            count.Should().Be(new JobRunCount(1, Capped: false));
            chunk.Targets.Select(x => x.Id).Should().Equal(fanOut.Id);
            branchDeleted.Should().BeFalse();
            joinDeleted.Should().BeFalse();
            (await store.GetTimeJobByIdAsync(branch1.Id, ct)).Should().NotBeNull();
            (await store.GetTimeJobByIdAsync(join.Id, ct)).Should().NotBeNull();

            var fanOutDeleted = await store.RemoveTimeJobIfUnchangedAsync(fanOut.Id, chunk.Targets[0].ChangedAt, ct);
            fanOutDeleted.Should().BeTrue();
            (await store.GetTimeJobByIdAsync(fanOut.Id, ct)).Should().BeNull();
            (await store.GetTimeJobByIdAsync(branch1.Id, ct)).Should().BeNull();
            (await store.GetTimeJobByIdAsync(branch2.Id, ct)).Should().BeNull();
            (await store.GetTimeJobByIdAsync(join.Id, ct)).Should().BeNull();
        });

    [Fact]
    public virtual Task the_overview_figures_count_the_last_24_hours_and_the_24_hours_before() =>
        _RunAsync("reads-overview", async (store, _, ct) =>
        {
            var now = _Minute(0);
            var at = now.AddHours(-1);
            var cron = await _SeedCronAsync(ct);
            await _AddTimeJobAsync(store, JobStatus.Succeeded, at, ct, executedAt: _Ago(now, hours: 1));
            await _AddTimeJobAsync(store, JobStatus.DueDone, at, ct, executedAt: _Ago(now, hours: 2));
            await _AddTimeJobAsync(store, JobStatus.Failed, at, ct, executedAt: _Ago(now, hours: 3));
            await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, at, ct, executedAt: _Ago(now, hours: 4));
            await _AddTimeJobAsync(store, JobStatus.Succeeded, at, ct, executedAt: _Ago(now, hours: 30));
            await _AddTimeJobAsync(store, JobStatus.Failed, at, ct, executedAt: _Ago(now, hours: 26));
            await _AddOccurrenceAsync(
                store,
                cron,
                JobStatus.Failed,
                at.AddHours(-30),
                ct,
                executedAt: _Ago(now, hours: 28)
            );
            await _StartAsync(store, due: now.AddMinutes(-10), started: now.AddMinutes(-5), ct);
            await _StartAsync(store, due: now.AddMinutes(-11), started: now.AddMinutes(-11).AddSeconds(30), ct);
            await _StartAsync(store, due: now.AddHours(-31), started: now.AddHours(-30), ct);

            var figures = await store.GetJobOverviewFiguresAsync(now, TimeSpan.FromMinutes(1), ct);

            figures.Current.Should().Be(new JobRunWindowFigures(Succeeded: 3, Failed: 1, Late: 1));
            figures.Previous.Should().Be(new JobRunWindowFigures(Succeeded: 1, Failed: 2, Late: 1));
        });

    [Fact]
    public virtual async Task count_job_run_window_preserves_sub_second_late_after_and_avoids_max_date_overflow()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("reads-window-subsecond", ct);
        var store = host.Persistence;
        var now = _Minute(0);
        var from = now.AddHours(-1);
        var to = now;
        await _StartAsync(store, due: now.AddMinutes(-10), started: now.AddMinutes(-10).AddMilliseconds(300), ct);
        await _StartAsync(store, due: now.AddMinutes(-11), started: now.AddMinutes(-11).AddMilliseconds(700), ct);
        var maxDueId = await _AddTimeJobAsync(store, JobStatus.Idle, now.AddMinutes(-5), ct);
        var claimed = (await store.AcquireImmediateTimeJobsAsync([maxDueId], ct)).Should().ContainSingle().Subject;
        (
            await store.OpenTimeJobAttemptAsync(
                JobsLeaseTables.TimeJob(maxDueId, claimed.Lease.Generation),
                claimed.Lease.Holder!,
                now.AddMinutes(-5),
                ct
            )
        )
            .Should()
            .BeTrue();
        await using (var db = await host.Services.GetRequiredService<JobsTestDbFactory>().CreateDbContextAsync(ct))
        {
            await db.Set<TimeJobEntity>()
                .Where(x => x.Id == maxDueId)
                .ExecuteUpdateAsync(
                    setters =>
                        setters.SetProperty(
                            x => x.ScheduledAt,
                            new DateTimeOffset(9999, 12, 31, 23, 59, 0, TimeSpan.Zero)
                        ),
                    ct
                );
        }

        var subSecond = await store.CountJobRunWindowAsync(
            JobRunKind.TimeJob,
            from,
            to,
            TimeSpan.FromMilliseconds(500),
            ct
        );
        subSecond.Late.Should().Be(1, "only the run delayed past 500ms should count as late");

        var hugeLateAfter = await store.CountJobRunWindowAsync(
            JobRunKind.TimeJob,
            from,
            to,
            TimeSpan.FromDays(30_000),
            ct
        );
        hugeLateAfter.Late.Should().Be(0, "lateAfter exceeding int.MaxValue seconds must not overflow");
    }

    [Fact]
    public virtual Task cron_and_occurrence_batch_writes_skip_duplicates_and_daily_counts_normalize_dates() =>
        _RunAsync("reads-batch-skip-and-daily", async (store, _, ct) =>
        {
            var existingCron = new CronJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "conformance.cron.existing",
                Expression = "0 0 * * * *",
                Description = "original",
                ReconciledThrough = FixedInstants.LongPast,
                NextDueAt = FixedInstants.FarFuture,
            };
            (await store.InsertCronJobsAsync([existingCron], ct)).Should().Be(1);

            var addedCron = new CronJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "conformance.cron.added",
                Expression = "0 */5 * * * *",
                Description = "added",
                ReconciledThrough = FixedInstants.LongPast,
                NextDueAt = FixedInstants.FarFuture,
            };
            var duplicateCron = new CronJobEntity
            {
                Id = existingCron.Id,
                Function = existingCron.Function,
                Expression = "0 */10 * * * *",
                Description = "dup",
                ReconciledThrough = FixedInstants.LongPast,
                NextDueAt = FixedInstants.FarFuture,
            };
            (await store.InsertCronJobsAsync([duplicateCron, addedCron], ct)).Should().Be(1);

            var unknownCron = new CronJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "conformance.cron.missing",
                Expression = "0 0 * * * *",
                ReconciledThrough = FixedInstants.LongPast,
                NextDueAt = FixedInstants.FarFuture,
            };
            var editedExisting = (await store.GetCronJobByIdAsync(existingCron.Id, ct))!;
            editedExisting.Description = "edited";
            (await store.UpdateCronJobsAsync([unknownCron, editedExisting], ct)).Should().Be(1);
            (await store.GetCronJobByIdAsync(existingCron.Id, ct))!.Description.Should().Be("edited");

            var day1Early = new DateTimeOffset(2026, 8, 10, 0, 10, 0, TimeSpan.Zero);
            var day2Late = new DateTimeOffset(2026, 8, 11, 23, 50, 0, TimeSpan.Zero);
            var occ1 = new CronJobOccurrenceEntity
            {
                Id = Guid.NewGuid(),
                CronJobId = existingCron.Id,
                Function = existingCron.Function,
                ScheduledAt = day1Early,
                Status = JobStatus.Succeeded,
            };
            (await store.InsertCronJobOccurrencesAsync([occ1], ct)).Should().Be(1);

            var occ1Dup = new CronJobOccurrenceEntity
            {
                Id = occ1.Id,
                CronJobId = existingCron.Id,
                Function = existingCron.Function,
                ScheduledAt = day1Early.AddMinutes(5),
                Status = JobStatus.Succeeded,
            };
            var occ2 = new CronJobOccurrenceEntity
            {
                Id = Guid.NewGuid(),
                CronJobId = existingCron.Id,
                Function = existingCron.Function,
                ScheduledAt = day2Late,
                Status = JobStatus.Failed,
            };
            (await store.InsertCronJobOccurrencesAsync([occ1Dup, occ2], ct)).Should().Be(1);

            await _AddTimeJobAsync(store, JobStatus.Succeeded, day1Early, ct);
            await _AddTimeJobAsync(store, JobStatus.Failed, day2Late, ct);

            var startWithTime = new DateTime(2026, 8, 10, 18, 0, 0, DateTimeKind.Utc);
            var endWithTime = new DateTime(2026, 8, 11, 6, 0, 0, DateTimeKind.Utc);
            var expectedDay1 = new DateTime(2026, 8, 10, 0, 0, 0, DateTimeKind.Utc);
            var expectedDay2 = new DateTime(2026, 8, 11, 0, 0, 0, DateTimeKind.Utc);

            var timeDays = await store.GetTimeJobDailyStatusCountsAsync(startWithTime, endWithTime, ct);
            var cronDays = await store.GetCronOccurrenceDailyStatusCountsAsync(
                existingCron.Id,
                startWithTime,
                endWithTime,
                ct
            );

            timeDays
                .Should()
                .BeEquivalentTo([(expectedDay1, JobStatus.Succeeded, 1), (expectedDay2, JobStatus.Failed, 1)]);
            cronDays
                .Should()
                .BeEquivalentTo([(expectedDay1, JobStatus.Succeeded, 1), (expectedDay2, JobStatus.Failed, 1)]);
        });

    [Fact]
    public virtual Task the_trace_list_and_the_id_reads_return_the_runs_they_name() =>
        _RunAsync("reads-trace", async (store, _, ct) =>
        {
            var at = _Minute(-60);
            var cron = await _SeedCronAsync(ct);
            var first = await _AddTimeJobAsync(store, JobStatus.Succeeded, at, ct, correlationId: "order-7");
            var second = await _AddTimeJobAsync(
                store,
                JobStatus.Failed,
                at.AddMinutes(1),
                ct,
                correlationId: "order-7"
            );
            await _AddTimeJobAsync(store, JobStatus.Succeeded, at, ct, correlationId: "order-8");
            var occurrence = await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, at, ct);

            var traced = await _ReadAllPagesAsync(store, new JobRunQuery { CorrelationId = "order-7" }, 10, ct);
            var resolved = await store.GetJobRunAsync(occurrence, ct);
            var stored = await store.GetCronJobOccurrenceByIdAsync(occurrence, ct);

            traced.Should().Equal(first, second);
            resolved!.Kind.Should().Be(JobRunKind.CronJobOccurrence);
            resolved.CronJobId.Should().Be(cron);
            stored!.CronJobId.Should().Be(cron);
            (await store.GetJobRunAsync(second, ct))!.Kind.Should().Be(JobRunKind.TimeJob);
            (await store.GetJobRunAsync(Guid.NewGuid(), ct)).Should().BeNull();
        });

    [Fact]
    public virtual Task a_correlation_read_returns_only_runs_whose_id_matches_character_for_character() =>
        _RunAsync("reads-correlation-case", async (store, _, ct) =>
        {
            var at = _Minute(-60);
            var (upper, lower, upperOccurrence, lowerOccurrence) = await _SeedCaseVariantCorrelationRunsAsync(
                store,
                JobStatus.Succeeded,
                at,
                ct
            );
            await _AddTimeJobAsync(store, JobStatus.Succeeded, at.AddMinutes(2), ct, correlationId: "c-42 ");

            var lowerRead = await store.ReadJobRunsByCorrelationAsync("c-42", 10, ct);
            var upperRead = await store.ReadJobRunsByCorrelationAsync("C-42", 10, ct);
            var count = await store.CountJobRunsAsync(
                new JobRunQuery { CorrelationId = "c-42" },
                cancellationToken: ct
            );

            var buckets = await store.CountJobRunBucketRowsAsync(
                JobRunKind.TimeJob,
                new JobRunQuery { CorrelationId = "c-42" },
                [at.AddMinutes(-1), at.AddMinutes(10)],
                ct
            );

            lowerRead.Select(x => x.Id).Should().Equal(lower, lowerOccurrence);
            upperRead.Select(x => x.Id).Should().Equal(upper, upperOccurrence);
            count.Count.Should().Be(2);
            // The runs chart counts only the exact id, though the store groups C-42 and c-42 alike.
            buckets
                .Should()
                .ContainSingle()
                .Which.Counts.Should()
                .Equal(new Dictionary<JobStatus, int> { [JobStatus.Succeeded] = 1 });
        });

    [Fact]
    public virtual Task an_operation_scope_for_a_correlation_id_never_reaches_a_run_with_a_different_case() =>
        _RunAsync("reads-correlation-scope", async (store, _, ct) =>
        {
            var at = _Minute(-60);
            var (upper, lower, upperOccurrence, lowerOccurrence) = await _SeedCaseVariantCorrelationRunsAsync(
                store,
                JobStatus.Failed,
                at,
                ct
            );
            var highWater = (await store.GetLatestChangeMarkerAsync(ct))!.Value;
            var query = new JobRunQuery { CorrelationId = "c-42" };

            foreach (var kind in (JobOperationKind[])[JobOperationKind.Requeue, JobOperationKind.Delete])
            {
                var scope = _Scope(kind, highWater) with { Query = query };

                var chunk = await store.ReadJobOperationScopeAsync(scope, after: null, chunkSize: 10, ct);
                var reach = await store.CountJobOperationScopeAsync(scope, cancellationToken: ct);

                chunk.Targets.Select(x => x.Id).Should().BeEquivalentTo([lower, lowerOccurrence], kind.ToString());
                reach.Should().Be(new JobRunCount(2, Capped: false), kind.ToString());
                chunk.Targets.Select(x => x.Id).Should().NotContain([upper, upperOccurrence], kind.ToString());
            }

            var timeScope = _Scope(JobOperationKind.Delete, highWater) with { Query = query };
            var firstOnly = await store.ReadJobOperationScopeAsync(timeScope, after: null, chunkSize: 1, ct);
            firstOnly.Targets.Should().ContainSingle().Which.Id.Should().Be(lower);

            var buckets = await store.CountJobRunsByBucketAsync(query, [at.AddMinutes(-1), at.AddMinutes(10)], ct);
            buckets
                .Should()
                .ContainSingle()
                .Which.Counts.Should()
                .BeEquivalentTo(new Dictionary<JobStatus, int> { [JobStatus.Failed] = 2 });
        });

    [Fact]
    public virtual Task a_correlation_read_lists_a_chain_oldest_first_with_each_causation_key() =>
        _RunAsync("reads-correlation-chain", async (store, _, ct) =>
        {
            var at = _Minute(-60);
            var root = await _AddTimeJobAsync(store, JobStatus.Succeeded, at, ct, correlationId: "chain-1");
            var child = await _AddTimeJobAsync(
                store,
                JobStatus.Succeeded,
                at.AddMinutes(1),
                ct,
                correlationId: "chain-1",
                causationId: root.ToString("D")
            );
            var grandchild = await _AddTimeJobAsync(
                store,
                JobStatus.Failed,
                at.AddMinutes(2),
                ct,
                correlationId: "chain-1",
                causationId: child.ToString("D")
            );

            var runs = await store.ReadJobRunsByCorrelationAsync("chain-1", 10, ct);

            runs.Select(x => x.Id).Should().Equal(root, child, grandchild);
            runs.Select(x => x.CausationId).Should().Equal(null, root.ToString("D"), child.ToString("D"));
            runs.Should().OnlyContain(x => x.Kind == JobRunKind.TimeJob);
        });

    [Fact]
    public virtual Task a_correlation_read_returns_an_occurrence_that_has_not_run_with_its_due_time() =>
        _RunAsync("reads-correlation-due", async (store, _, ct) =>
        {
            var due = _Minute(30);
            var cron = await _SeedCronAsync(ct, correlationId: "nightly-1");
            var occurrence = await _AddOccurrenceAsync(store, cron, JobStatus.Idle, due, ct);

            var run = (await store.ReadJobRunsByCorrelationAsync("nightly-1", 10, ct)).Should().ContainSingle().Subject;

            run.Id.Should().Be(occurrence);
            run.Kind.Should().Be(JobRunKind.CronJobOccurrence);
            run.Function.Should().Be(_CronFunction);
            run.Status.Should().Be(JobStatus.Idle);
            run.ScheduledAt.Should().Be(due);
            run.ExecutedAt.Should().BeNull();
        });

    [Fact]
    public virtual Task a_correlation_read_fills_its_limit_from_confirmed_runs_when_case_variants_crowd_the_store_matches() =>
        _RunAsync("reads-correlation-limit", async (store, _, ct) =>
        {
            var at = _Minute(-2000);
            var jobs = new List<TimeJobEntity>(1000);
            var matching = new List<Guid>(600);

            // Two of every five rows are case variants the store may match too, spread through the whole range so
            // a single page of the store's matches cannot hold the answer.
            for (var index = 0; index < 1000; index++)
            {
                var job = _TimeJob(JobStatus.Succeeded, at.AddMinutes(index));
                var variant = index % 5 < 2;
                job.CorrelationId = variant ? "LOAD-1" : "load-1";
                jobs.Add(job);

                if (!variant)
                {
                    matching.Add(job.Id);
                }
            }

            (await store.AddTimeJobsAsync([.. jobs], ct)).Should().Be(1000);

            var runs = await store.ReadJobRunsByCorrelationAsync("load-1", 501, ct);

            runs.Should().HaveCount(501);
            runs.Select(x => x.Id).Should().Equal(matching.Take(501), "the read is oldest first");
            (await store.ReadJobRunsByCorrelationAsync("load-1", 5000, ct)).Should().HaveCount(600);
        });

    protected Task VerifyACorrelationReadFiltersOnTheCorrelationIdColumnInTheStoreAsync() =>
        _RunInterceptedAsync("reads-correlation-sql", async (store, capture, ct) =>
        {
            await _AddTimeJobAsync(store, JobStatus.Succeeded, _Minute(-60), ct, correlationId: "indexed-1");

            capture.Clear();
            await store.ReadJobRunsByCorrelationAsync("indexed-1", 10, ct);

            foreach (var table in (string[])["TimeJobs", "CronJobOccurrences"])
            {
                var statement = capture
                    .Statements.Should()
                    .ContainSingle(sql => sql.Contains(fixture.JobsTable(table), StringComparison.Ordinal))
                    .Subject;
                // PostgreSQL names the column correlation_id, SQL Server CorrelationId.
                var where = statement[statement.IndexOf("WHERE", StringComparison.Ordinal)..]
                    .Replace("_", "", StringComparison.Ordinal);

                where.Should().ContainEquivalentOf("CorrelationId", "the filter seeks the CorrelationId index");
            }
        });

    [Fact]
    public virtual Task per_function_stats_count_both_kinds() => _RunAsync("reads-stats", async (store, _, ct) =>
        {
            var now = _Minute(0);
            var at = now.AddHours(-1);
            var cron = await _SeedCronAsync(ct, function: _Function);
            await _AddTimeJobAsync(store, JobStatus.Succeeded, at, ct, executedAt: _Ago(now, hours: 1));
            await _AddTimeJobAsync(store, JobStatus.Failed, at, ct, executedAt: _Ago(now, hours: 2));
            await _AddTimeJobAsync(store, JobStatus.Idle, now.AddHours(2), ct);
            var latest = now.AddMinutes(-5);
            await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, at, ct, executedAt: latest);
            await _AddTimeJobAsync(store, JobStatus.Succeeded, at, ct, executedAt: _Ago(now, hours: 72));

            var stats = await store.GetJobFunctionStatsAsync(now.AddDays(-1), ct);

            var charge = stats.Should().ContainSingle().Subject;
            charge.Function.Should().Be(_Function);
            charge.Succeeded.Should().Be(2);
            charge.Failed.Should().Be(1);
            charge.Waiting.Should().Be(1);
            charge.LastExecutedAt.Should().Be(latest);
        });

    [Fact]
    public virtual Task should_return_no_last_run_when_a_cron_job_has_no_started_occurrence() =>
        _RunAsync("reads-last-run-none", async (store, _, ct) =>
        {
            var at = _Minute(-60);
            await _SeedCronAsync(ct);
            var waiting = await _SeedCronAsync(ct);
            await _AddOccurrenceAsync(store, waiting, JobStatus.Idle, at, ct);
            await _AddOccurrenceAsync(store, waiting, JobStatus.Queued, at.AddMinutes(1), ct);

            var lastRuns = await store.GetCronJobLastRunsAsync(ct);

            lastRuns.Should().BeEmpty();
        });

    [Fact]
    public virtual Task should_return_the_occurrence_latest_by_scheduled_time_when_a_cron_job_ran_several_times() =>
        _RunAsync("reads-last-run-latest", async (store, _, ct) =>
        {
            var at = _Minute(-60);
            var endedLast = _Minute(-1);
            var endedFirst = _Minute(-50);
            var cron = await _SeedCronAsync(ct);
            // The earliest occurrence ended last, as a requeued one does: the scheduled time decides, not the end.
            await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, at, ct, executedAt: endedLast);
            await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, at.AddMinutes(10), ct);
            var latest = await _AddOccurrenceAsync(
                store,
                cron,
                JobStatus.Failed,
                at.AddMinutes(20),
                ct,
                executedAt: endedFirst
            );

            var lastRuns = await store.GetCronJobLastRunsAsync(ct);

            var lastRun = lastRuns.Should().ContainSingle().Subject;
            lastRun.Key.Should().Be(cron);
            lastRun.Value.CronJobId.Should().Be(cron);
            lastRun.Value.OccurrenceId.Should().Be(latest);
            lastRun.Value.Status.Should().Be(JobStatus.Failed);
            lastRun.Value.ExecutedAt.Should().Be(endedFirst);
        });

    [Fact]
    public virtual Task should_keep_a_finished_last_run_when_a_later_occurrence_is_idle_or_queued() =>
        _RunAsync("reads-last-run-waiting", async (store, _, ct) =>
        {
            var at = _Minute(-60);
            var cron = await _SeedCronAsync(ct);
            var finished = await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, at, ct);
            await _AddOccurrenceAsync(store, cron, JobStatus.Queued, at.AddMinutes(10), ct);
            await _AddOccurrenceAsync(store, cron, JobStatus.Idle, at.AddMinutes(120), ct);

            var lastRuns = await store.GetCronJobLastRunsAsync(ct);

            var lastRun = lastRuns.Should().ContainSingle().Subject.Value;
            lastRun.OccurrenceId.Should().Be(finished);
            lastRun.Status.Should().Be(JobStatus.Succeeded);
        });

    [Fact]
    public virtual Task should_return_a_running_last_run_without_an_end_time_when_the_latest_occurrence_is_in_progress() =>
        _RunAsync("reads-last-run-running", async (store, _, ct) =>
        {
            var at = _Minute(-60);
            var cron = await _SeedCronAsync(ct);
            await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, at, ct);
            var running = await _AddOccurrenceAsync(store, cron, JobStatus.InProgress, at.AddMinutes(10), ct);

            var lastRuns = await store.GetCronJobLastRunsAsync(ct);

            var lastRun = lastRuns.Should().ContainSingle().Subject.Value;
            lastRun.OccurrenceId.Should().Be(running);
            lastRun.Status.Should().Be(JobStatus.InProgress);
            lastRun.ExecutedAt.Should().BeNull();
        });

    [Fact]
    public virtual Task should_return_each_cron_job_its_own_last_run_when_two_cron_jobs_ran() =>
        _RunAsync("reads-last-run-two", async (store, _, ct) =>
        {
            var at = _Minute(-60);
            var first = await _SeedCronAsync(ct);
            var second = await _SeedCronAsync(ct, function: _Function);
            await _AddOccurrenceAsync(store, first, JobStatus.Succeeded, at, ct);
            var firstLatest = await _AddOccurrenceAsync(store, first, JobStatus.Failed, at.AddMinutes(5), ct);
            // The other cron job's occurrence is the latest of all, and must not become the first one's last run.
            var secondLatest = await _AddOccurrenceAsync(store, second, JobStatus.Succeeded, at.AddMinutes(30), ct);

            var lastRuns = await store.GetCronJobLastRunsAsync(ct);

            lastRuns.Should().HaveCount(2);
            lastRuns[first].OccurrenceId.Should().Be(firstLatest);
            lastRuns[first].Status.Should().Be(JobStatus.Failed);
            lastRuns[second].OccurrenceId.Should().Be(secondLatest);
            lastRuns[second].Status.Should().Be(JobStatus.Succeeded);
        });

    [Fact]
    public virtual Task should_return_the_run_lists_newest_occurrence_when_two_share_a_scheduled_time() =>
        _RunAsync("reads-last-run-tie", async (store, _, ct) =>
        {
            var at = _Minute(-60);
            var cron = await _SeedCronAsync(ct);
            await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, at.AddMinutes(-10), ct);

            for (var index = 0; index < 6; index++)
            {
                await _AddOccurrenceAsync(store, cron, JobStatus.Skipped, at, ct);
            }

            var lastRuns = await store.GetCronJobLastRunsAsync(ct);
            var newestFirst = await store.ListJobRunsAsync(
                new JobRunQuery { CronJobId = cron, SortDirection = ListSortDirection.Descending },
                after: null,
                pageSize: 1,
                ct
            );

            lastRuns[cron].OccurrenceId.Should().Be(newestFirst.Runs.Should().ContainSingle().Subject.Id);
        });

    protected Task VerifyShouldReadEveryLastRunInOneQueryWhenSeveralCronJobsRanAsync() =>
        _RunInterceptedAsync("reads-last-run-sql", async (store, capture, ct) =>
        {
            var at = _Minute(-60);

            for (var index = 0; index < 4; index++)
            {
                var cron = await _SeedCronAsync(ct);
                await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, at, ct);
                await _AddOccurrenceAsync(store, cron, JobStatus.Failed, at.AddMinutes(index + 1), ct);
            }

            capture.Clear();
            var lastRuns = await store.GetCronJobLastRunsAsync(ct);

            lastRuns.Should().HaveCount(4);
            lastRuns.Values.Should().OnlyContain(lastRun => lastRun.Status == JobStatus.Failed);
            // Scoped to the occurrences table: the host's own services may read other tables in the meantime.
            capture
                .Statements.Where(sql =>
                    sql.Contains(fixture.JobsTable("CronJobOccurrences"), StringComparison.Ordinal)
                )
                .Should()
                .ContainSingle("the read is one query, never one per cron job");
        });

    [Fact]
    public virtual Task bucketed_counts_place_each_run_by_scheduled_time_and_count_an_empty_bucket_as_zero() =>
        _RunAsync("reads-buckets", async (store, _, ct) =>
        {
            // Thirty daily buckets, twenty in the past and ten ahead, so the store's CASE has far more arms than
            // a nested expression could hold.
            var start = new DateTimeOffset(_Minute(0).UtcDateTime.Date, TimeSpan.Zero).AddDays(-20);
            DateTimeOffset[] edges = [.. Enumerable.Range(0, 31).Select(day => start.AddDays(day))];
            var cron = await _SeedCronAsync(ct);
            await _AddTimeJobAsync(store, JobStatus.Succeeded, start.AddHours(1), ct);
            await _AddTimeJobAsync(store, JobStatus.Succeeded, start.AddHours(23), ct);
            await _AddTimeJobAsync(store, JobStatus.Failed, start.AddDays(1), ct);
            await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, start.AddDays(1).AddHours(2), ct);
            await _AddTimeJobAsync(store, JobStatus.Idle, start.AddDays(25), ct);
            await _AddTimeJobAsync(store, JobStatus.Queued, start.AddDays(25).AddHours(3), ct);
            await _AddTimeJobAsync(store, JobStatus.Idle, start.AddDays(29).AddHours(23), ct);
            await _AddTimeJobAsync(store, JobStatus.Succeeded, start.AddDays(-1), ct);
            await _AddTimeJobAsync(store, JobStatus.Idle, start.AddDays(30), ct);
            await _AddTimeJobAsync(store, JobStatus.Idle, scheduledAt: null, ct);

            var buckets = await store.CountJobRunsByBucketAsync(new JobRunQuery(), edges, ct);
            var occurrences = await store.CountJobRunsByBucketAsync(new JobRunQuery { CronJobId = cron }, edges, ct);

            buckets.Should().HaveCount(30);
            buckets.Select(x => x.Start).Should().Equal(edges[..^1]);
            buckets[0].Counts.Should().BeEquivalentTo(new Dictionary<JobStatus, int> { [JobStatus.Succeeded] = 2 });
            buckets[1]
                .Counts.Should()
                .BeEquivalentTo(new Dictionary<JobStatus, int> { [JobStatus.Failed] = 1, [JobStatus.Succeeded] = 1 });
            buckets[2].Counts.Should().NotBeNull().And.BeEmpty();
            buckets[25]
                .Counts.Should()
                .BeEquivalentTo(new Dictionary<JobStatus, int> { [JobStatus.Idle] = 1, [JobStatus.Queued] = 1 });
            buckets[29].Counts.Should().BeEquivalentTo(new Dictionary<JobStatus, int> { [JobStatus.Idle] = 1 });
            buckets
                .Sum(x => x.Counts!.Values.Sum())
                .Should()
                .Be(7, "runs outside the edges or unscheduled are in no bucket");
            occurrences[1].Counts.Should().BeEquivalentTo(new Dictionary<JobStatus, int> { [JobStatus.Succeeded] = 1 });
            occurrences.Sum(x => x.Counts!.Values.Sum()).Should().Be(1);
        });

    [Fact]
    public virtual Task in_progress_runs_are_counted_per_claim_owner() =>
        _RunAsync("reads-running", async (store, owner, ct) =>
        {
            var first = await _AddTimeJobAsync(store, JobStatus.Idle, _Minute(-60), ct);
            var second = await _AddTimeJobAsync(store, JobStatus.Idle, _Minute(-61), ct);
            await _AddTimeJobAsync(store, JobStatus.Succeeded, _Minute(-62), ct);
            (await store.AcquireImmediateTimeJobsAsync([first, second], ct)).Should().HaveCount(2);

            var running = await store.CountInProgressJobRunsByOwnerAsync(cancellationToken: ct);
            var capped = await store.CountInProgressJobRunsByOwnerAsync(cap: 1, ct);

            running.Should().BeEquivalentTo(new Dictionary<string, JobRunCount> { [owner] = new(2, Capped: false) });
            capped[owner].Should().Be(new JobRunCount(1, Capped: true));
        });

    #region Helpers

    private async Task _RunAsync(string nodeId, Func<IJobPersistenceProvider, string, CancellationToken, Task> scenario)
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(nodeId, ct);
        await scenario(host.Persistence, host.OwnerTag, ct);
    }

    private async Task _RunInterceptedAsync(
        string nodeId,
        Func<IJobPersistenceProvider, JobsCommandRecorder, CancellationToken, Task> scenario
    )
    {
        var ct = AbortToken;
        var capture = new JobsCommandRecorder();
        await using var host = await fixture.StartInterceptedHostAsync(nodeId, capture, cancellationToken: ct);
        await scenario(host.Persistence, capture, ct);
    }

    private async Task<(
        Guid Upper,
        Guid Lower,
        Guid UpperOccurrence,
        Guid LowerOccurrence
    )> _SeedCaseVariantCorrelationRunsAsync(
        IJobPersistenceProvider store,
        JobStatus status,
        DateTimeOffset at,
        CancellationToken cancellationToken
    )
    {
        // An occurrence takes its correlation id from its cron job when it is created.
        var upperCron = await _SeedCronAsync(cancellationToken, correlationId: "C-42");
        var lowerCron = await _SeedCronAsync(cancellationToken, correlationId: "c-42");
        var upper = await _AddTimeJobAsync(store, status, at, cancellationToken, correlationId: "C-42");
        var lower = await _AddTimeJobAsync(store, status, at.AddMinutes(1), cancellationToken, correlationId: "c-42");
        var upperOccurrence = await _AddOccurrenceAsync(store, upperCron, status, at.AddMinutes(3), cancellationToken);
        var lowerOccurrence = await _AddOccurrenceAsync(store, lowerCron, status, at.AddMinutes(4), cancellationToken);
        return (upper, lower, upperOccurrence, lowerOccurrence);
    }

    private static async Task<List<Guid>> _ReadAllPagesAsync(
        IJobPersistenceProvider store,
        JobRunQuery query,
        int pageSize,
        CancellationToken cancellationToken
    )
    {
        var ids = new List<Guid>();
        JobRunCursor? cursor = null;

        do
        {
            var page = await store.ListJobRunsAsync(query, cursor, pageSize, cancellationToken);
            ids.AddRange(page.Runs.Select(x => x.Id));
            // The cursor crosses HTTP as text between pages.
            cursor = page.Next is { } next && JobRunCursor.TryParse(next.ToString(), out var parsed) ? parsed : null;
        } while (cursor is not null);

        return ids;
    }

    private static JobOperationScope _Scope(JobOperationKind kind, DateTimeOffset highWater) =>
        new()
        {
            Kind = kind,
            Query = new JobRunQuery(),
            HighWaterMark = highWater,
            ConfirmedAt = FixedInstants.LongPast.AddMinutes(1),
        };

    private static async Task _StartAsync(
        IJobPersistenceProvider store,
        DateTimeOffset due,
        DateTimeOffset started,
        CancellationToken cancellationToken
    )
    {
        var id = await _AddTimeJobAsync(store, JobStatus.Idle, due, cancellationToken);
        var claimed = (await store.AcquireImmediateTimeJobsAsync([id], cancellationToken))
            .Should()
            .ContainSingle()
            .Subject;
        (
            await store.OpenTimeJobAttemptAsync(
                JobsLeaseTables.TimeJob(id, claimed.Lease.Generation),
                claimed.Lease.Holder!,
                started,
                cancellationToken
            )
        )
            .Should()
            .BeTrue();
    }

    private static async Task<Guid> _AddTimeJobAsync(
        IJobPersistenceProvider store,
        JobStatus status,
        DateTimeOffset? scheduledAt,
        CancellationToken cancellationToken,
        string function = _Function,
        string? fingerprint = null,
        DateTimeOffset? executedAt = null,
        string? correlationId = null,
        string? causationId = null
    )
    {
        var job = _TimeJob(status, scheduledAt, function, fingerprint, executedAt);
        job.CorrelationId = correlationId;
        job.CausationId = causationId;
        (await store.AddTimeJobsAsync([job], cancellationToken)).Should().Be(1);

        return job.Id;
    }

    private static TimeJobEntity _TimeJob(
        JobStatus status,
        DateTimeOffset? scheduledAt,
        string function = _Function,
        string? fingerprint = null,
        DateTimeOffset? executedAt = null
    )
    {
        var finished = status is JobStatus.Succeeded or JobStatus.DueDone or JobStatus.Failed;

        return new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = function,
            Status = status,
            ScheduledAt = scheduledAt,
            ExecutedAt = finished ? executedAt ?? FixedInstants.LongPast.AddMinutes(-30) : null,
            ExceptionMessage = status == JobStatus.Failed ? "boom" : null,
            FailureFingerprint = status == JobStatus.Failed ? fingerprint ?? "v1:default" : null,
            CreatedAt = FixedInstants.LongPast.AddHours(-2),
            UpdatedAt = FixedInstants.LongPast.AddHours(-2),
        };
    }

    private async Task<Guid> _SeedCronAsync(
        CancellationToken cancellationToken,
        string function = _CronFunction,
        string? correlationId = null
    )
    {
        var id = Guid.NewGuid();
        await fixture.SeedCronJobAsync(
            id,
            function,
            "0 0 * * * *",
            NodeDeathPolicy.Retry,
            cancellationToken,
            reconciledThroughOffsetSeconds: -3600,
            nextDueOffsetSeconds: 3600
        );

        if (correlationId is not null)
        {
            await _SetCronCorrelationAsync(id, correlationId, cancellationToken);
        }

        return id;
    }

    private static async Task<Guid> _AddOccurrenceAsync(
        IJobPersistenceProvider store,
        Guid cronJobId,
        JobStatus status,
        DateTimeOffset scheduledAt,
        CancellationToken cancellationToken,
        string? fingerprint = null,
        DateTimeOffset? executedAt = null
    )
    {
        var finished = status is JobStatus.Succeeded or JobStatus.Failed;
        var occurrence = new CronJobOccurrenceEntity
        {
            Id = Guid.NewGuid(),
            CronJobId = cronJobId,
            Status = status,
            ScheduledAt = scheduledAt,
            ExecutedAt = finished ? executedAt ?? FixedInstants.LongPast.AddMinutes(-30) : null,
            ExceptionMessage = status == JobStatus.Failed ? "boom" : null,
            FailureFingerprint = status == JobStatus.Failed ? fingerprint ?? "v1:default" : null,
            CreatedAt = FixedInstants.LongPast.AddHours(-2),
            UpdatedAt = FixedInstants.LongPast.AddHours(-2),
        };
        (await store.InsertCronJobOccurrencesAsync([occurrence], cancellationToken)).Should().Be(1);

        return occurrence.Id;
    }

    private static TimeJobEntity _KeyedCandidate() =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = "reads-keyed",
            ContractVersion = "1",
            ScheduledAt = FixedInstants.FarFuture,
            Request = [1, 2, 3],
        };

    private async Task _SetCronCorrelationAsync(
        Guid cronJobId,
        string correlationId,
        CancellationToken cancellationToken
    ) =>
        (
            await fixture.ExecuteSqlAsync(
                $"UPDATE {fixture.QualifiedCronJobsTable} SET \"CorrelationId\" = @correlationId WHERE \"Id\" = @id;",
                cancellationToken,
                ("@correlationId", correlationId),
                ("@id", cronJobId)
            )
        )
            .Should()
            .Be(1);

    private async Task _SetCronRetriesAsync(Guid cronJobId, int retries, CancellationToken cancellationToken) =>
        (
            await fixture.ExecuteSqlAsync(
                $"UPDATE {fixture.QualifiedCronJobsTable} SET \"Retries\" = @retries WHERE \"Id\" = @id;",
                cancellationToken,
                ("@retries", retries),
                ("@id", cronJobId)
            )
        )
            .Should()
            .Be(1);

    // A keyed row reaches Failed only by executing, which a storage test does not drive; set it directly instead.
    private async Task _MarkTimeJobFailedAsync(Guid id, CancellationToken cancellationToken) =>
        (
            await fixture.ExecuteSqlAsync(
                $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"Status\" = @status, \"ExceptionMessage\" = 'boom' "
                    + "WHERE \"Id\" = @id;",
                cancellationToken,
                ("@status", nameof(JobStatus.Failed)),
                ("@id", id)
            )
        )
            .Should()
            .Be(1);

    // Whole minutes around one fixed instant, so a value survives both providers' timestamp precision.
    private static DateTimeOffset _Minute(int minutesFromAnchor) =>
        FixedInstants.LongPast.AddMinutes(minutesFromAnchor);

    private static DateTimeOffset _Ago(DateTimeOffset now, int hours) => now.AddHours(-hours);

    #endregion
}

/// <summary>
/// Adds the facts that need a database server: a second writer while a transaction is open, a clock of its own, command
/// events, or keyed jobs.
/// </summary>
public abstract class JobsServerDashboardReadsConformanceTests<TFixture>(TFixture fixture)
    : JobsDashboardReadsConformanceTests<TFixture>(fixture)
    where TFixture : class, IJobsCoordinationFixture
{
    [Fact]
    public virtual Task should_read_every_last_run_in_one_query_when_several_cron_jobs_ran() =>
        VerifyShouldReadEveryLastRunInOneQueryWhenSeveralCronJobsRanAsync();

    [Fact]
    public virtual Task a_correlation_read_filters_on_the_correlation_id_column_in_the_store() =>
        VerifyACorrelationReadFiltersOnTheCorrelationIdColumnInTheStoreAsync();
}
