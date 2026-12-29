// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.ComponentModel;
using System.Reflection;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Provider;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Provider;

/// <summary>
/// The in-memory store answers the dashboard's reads: one keyset run list over time jobs and cron occurrences, capped
/// counts, failure groups that apply the requeue rules and the cron exit rule, Operation scopes frozen per command, and
/// the Overview figures. The relational providers run the same scenarios in the dashboard-reads conformance suite.
/// </summary>
public sealed class JobsInMemoryDashboardReadsTests : TestBase
{
    private const string _Owner = "node-a@1";
    private static readonly DateTimeOffset _Now = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset _Base = _Now.AddHours(-1);

    [Fact]
    public async Task should_page_both_kinds_in_scheduled_time_order_with_no_repeat_or_gap_at_a_page_boundary()
    {
        // given
        var store = _Create();
        var cron = await _AddCronJobAsync(store, "report.build");
        var t0 = await _AddTimeJobAsync(store, JobStatus.Succeeded, _Base);
        var o1 = await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, _Base.AddMinutes(1));
        var t2 = await _AddTimeJobAsync(store, JobStatus.Succeeded, _Base.AddMinutes(2));
        var o3 = await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, _Base.AddMinutes(3));
        var t4 = await _AddTimeJobAsync(store, JobStatus.Succeeded, _Base.AddMinutes(4));
        var o4 = await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, _Base.AddMinutes(4));
        var o5 = await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, _Base.AddMinutes(5));
        var t8 = await _AddTimeJobAsync(store, JobStatus.Succeeded, _Base.AddMinutes(8));
        var o9 = await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, _Base.AddMinutes(9));

        // when
        var oldestFirst = await _ReadAllPagesAsync(store, new JobRunQuery(), pageSize: 3);
        var newestFirst = await _ReadAllPagesAsync(
            store,
            new JobRunQuery { SortDirection = ListSortDirection.Descending },
            pageSize: 4
        );

        // then
        oldestFirst.Should().Equal(t0, o1, t2, o3, t4, o4, o5, t8, o9);
        newestFirst.Should().Equal(o9, t8, o5, t4, o4, o3, t2, o1, t0);
    }

    [Theory]
    [InlineData(JobRunSortKey.Function, ListSortDirection.Ascending)]
    [InlineData(JobRunSortKey.Function, ListSortDirection.Descending)]
    [InlineData(JobRunSortKey.Status, ListSortDirection.Ascending)]
    [InlineData(JobRunSortKey.Status, ListSortDirection.Descending)]
    public async Task should_page_runs_sorted_by_function_or_status_visiting_every_tied_run_once_in_identifier_order(
        JobRunSortKey sortBy,
        ListSortDirection direction
    )
    {
        // given
        var store = _Create();
        var cron = await _AddCronJobAsync(store, "beta.job");
        string[] functions = ["alpha.job", "beta.job", "gamma.job"];
        JobStatus[] statuses = [JobStatus.Succeeded, JobStatus.Failed, JobStatus.Cancelled];

        for (var index = 0; index < 9; index++)
        {
            var job = _TimeJob(statuses[index % 3], _Base.AddMinutes(index), functions[index % 3]);
            await store.AddTimeJobsAsync([job], AbortToken);
            await _AddOccurrenceAsync(store, cron, statuses[index % 2], _Base.AddHours(index + 1));
        }

        var query = new JobRunQuery { SortBy = sortBy, SortDirection = direction };

        // when
        var single = await _Store(store).ListJobRunsAsync(query, after: null, pageSize: 100, AbortToken);
        var paged = await _ReadAllRunsAsync(store, query, pageSize: 4);

        // then
        single.Runs.Should().HaveCount(18);
        paged.Should().Equal(single.Runs, static (actual, expected) => actual.Id == expected.Id);
        // The sort key, then time jobs before cron occurrences, then the identifier in the list's direction.
        Func<JobRunSummary, string> key =
            sortBy == JobRunSortKey.Function
                ? static run => run.Function
                : static run => ((int)run.Status).ToString("D2", CultureInfo.InvariantCulture);
        var expected =
            direction == ListSortDirection.Ascending
                ? single
                    .Runs.OrderBy(key, StringComparer.Ordinal)
                    .ThenBy(static run => run.Kind)
                    .ThenBy(static run => run.Id)
                : single
                    .Runs.OrderByDescending(key, StringComparer.Ordinal)
                    .ThenBy(static run => run.Kind)
                    .ThenByDescending(static run => run.Id);
        paged.Should().Equal(expected, static (actual, run) => actual.Id == run.Id);
    }

    [Fact]
    public async Task should_match_a_search_literally_and_ignoring_case_on_function_id_business_key_and_description()
    {
        // given
        var store = _Create();
        var cron = await _AddCronJobAsync(store, "Reports.Export");
        var percent = _TimeJob(JobStatus.Succeeded, _Base);
        percent.Description = "Charge 50% off";
        var wildcard = _TimeJob(JobStatus.Succeeded, _Base.AddMinutes(1));
        wildcard.Description = "Charge 50x off";
        await store.AddTimeJobsAsync([percent, wildcard], AbortToken);
        var occurrence = await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, _Base.AddMinutes(2));
        var keyed = await store.ScheduleKeyedTimeJobAsync(
            new JobKey("order-777"),
            JobsKeyedSchedulingScenarios.Candidate(),
            cancellationToken: AbortToken
        );

        // when
        Task<List<Guid>> searchAsync(string text) =>
            _ReadAllPagesAsync(store, new JobRunQuery { Text = text }, pageSize: 10);

        // then
        (await searchAsync("50%")).Should().Equal(percent.Id);
        (await searchAsync("50% OFF")).Should().Equal(percent.Id);
        (await searchAsync("ge_50")).Should().BeEmpty();
        (await searchAsync("reports.export")).Should().Equal(occurrence);
        (await searchAsync("ORDER-777")).Should().Equal(keyed.RunId!.Value);
        (await searchAsync(wildcard.Id.ToString("D")[..13].ToUpperInvariant())).Should().Equal(wildcard.Id);
        (await _Store(store).CountJobRunsAsync(new JobRunQuery { Text = "50%" }, cancellationToken: AbortToken))
            .Should()
            .Be(new JobRunCount(1, Capped: false));
    }

    [Fact]
    public async Task should_refuse_a_cursor_read_with_another_sort_or_filter()
    {
        // given
        var store = _Create();

        for (var index = 0; index < 3; index++)
        {
            await _AddTimeJobAsync(store, JobStatus.Succeeded, _Base.AddMinutes(index));
        }

        var byFunction = new JobRunQuery { SortBy = JobRunSortKey.Function };
        var first = await _Store(store).ListJobRunsAsync(byFunction, after: null, pageSize: 1, AbortToken);
        var cursor = first.Next!;

        // when
        var byStatus = () =>
            _Store(store).ListJobRunsAsync(byFunction with { SortBy = JobRunSortKey.Status }, cursor, 1, AbortToken);
        var searched = () => _Store(store).ListJobRunsAsync(byFunction with { Text = "x" }, cursor, 1, AbortToken);
        var descending = () =>
            _Store(store)
                .ListJobRunsAsync(
                    byFunction with
                    {
                        SortDirection = ListSortDirection.Descending,
                    },
                    cursor,
                    1,
                    AbortToken
                );

        // then
        cursor.Fits(byFunction).Should().BeTrue();
        await byStatus.Should().ThrowAsync<ArgumentException>();
        await searched.Should().ThrowAsync<ArgumentException>();
        await descending.Should().ThrowAsync<ArgumentException>();
        JobRunCursor.TryParse(cursor.ToString(), out var parsed).Should().BeTrue();
        parsed.Should().Be(cursor);
    }

    [Fact]
    public async Task should_serve_the_progress_time_only_once_a_run_reports_and_its_retry_settings()
    {
        // given
        var store = _Create();
        var reporting = _TimeJob(JobStatus.Idle, _Base);
        reporting.Retries = 3;
        reporting.RetryDelays = [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60)];
        var silent = _TimeJob(JobStatus.Succeeded, _Base);
        await store.AddTimeJobsAsync([reporting, silent], AbortToken);
        var claimed = (await store.AcquireImmediateTimeJobsAsync([reporting.Id], AbortToken))
            .Should()
            .ContainSingle()
            .Subject;
        (
            await store.UpdateTimeJobProgressAsync(
                JobsLeaseTables.TimeJob(reporting.Id, claimed.Lease.Generation),
                new JobProgress(40),
                AbortToken
            )
        )
            .Should()
            .BeTrue();
        var cron = await _AddCronJobAsync(store, "report.build", retries: 2, retryDelays: [TimeSpan.FromSeconds(5)]);
        var occurrence = await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, _Base);

        // when
        var reported = (await _Store(store).GetJobRunAsync(reporting.Id, AbortToken))!;
        var neverReported = (await _Store(store).GetJobRunAsync(silent.Id, AbortToken))!;
        var occurrenceRun = (await _Store(store).GetJobRunAsync(occurrence, AbortToken))!;

        // then
        reported.ProgressUpdatedAt.Should().NotBeNull();
        reported.Retries.Should().Be(3);
        reported
            .RetryDelays.Should()
            .Equal(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60));
        neverReported.ProgressUpdatedAt.Should().BeNull();
        neverReported.RetryDelays.Should().BeNull();
        occurrenceRun.Retries.Should().Be(2);
        occurrenceRun.RetryDelays.Should().Equal(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task should_batch_get_job_runs_by_kind_and_exclude_workflow_completion()
    {
        // given
        var store = _Create();
        var cron = await _AddCronJobAsync(store, "report.build");
        var t1 = await _AddTimeJobAsync(store, JobStatus.Succeeded, _Base);
        var t2 = await _AddTimeJobAsync(store, JobStatus.Failed, _Base.AddMinutes(1));
        var wfRoot = _TimeJob(JobStatus.Idle, _Base.AddMinutes(2));
        wfRoot.WorkflowId = wfRoot.Id;
        var hidden = _TimeJob(JobStatus.Idle, _Base.AddMinutes(2), function: JobContract.WorkflowCompletionFunction);
        hidden.WorkflowId = wfRoot.Id;
        var instance = new JobWorkflowInstanceEntity
        {
            Id = wfRoot.Id,
            RootFunction = wfRoot.Function,
            Status = JobWorkflowStatus.Running,
            CreatedAt = _Now,
        };
        await _Store(store)
            .AddWorkflowAsync(instance, wfRoot, hidden, [], deadlineDuration: null, seeder: null, AbortToken);
        var o1 = await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, _Base.AddMinutes(3));
        var missing = Guid.NewGuid();

        // when: in-memory override
        var timeRuns = await _Store(store)
            .GetJobRunsAsync(JobRunKind.TimeJob, [t1, t2, t1, wfRoot.Id, hidden.Id, missing, o1], AbortToken);
        var occRuns = await _Store(store)
            .GetJobRunsAsync(JobRunKind.CronJobOccurrence, [o1, o1, missing, t1], AbortToken);
        var emptyRuns = await _Store(store).GetJobRunsAsync(JobRunKind.TimeJob, [], AbortToken);

        // then
        timeRuns.Keys.Should().BeEquivalentTo([t1, t2, wfRoot.Id]);
        occRuns.Keys.Should().BeEquivalentTo([o1]);
        emptyRuns.Should().BeEmpty();
    }

    [Fact]
    public async Task should_stop_a_count_at_ten_thousand_and_report_it_capped()
    {
        // given
        var store = _Create();
        var jobs = Enumerable
            .Range(0, JobRunCount.DefaultCap + 1)
            .Select(index => _TimeJob(JobStatus.Succeeded, _Base.AddSeconds(index)))
            .ToArray();
        await store.AddTimeJobsAsync(jobs, AbortToken);
        await _AddTimeJobAsync(store, JobStatus.Failed, _Base, function: "other.job");

        // when
        var all = await _Store(store).CountJobRunsAsync(new JobRunQuery(), cancellationToken: AbortToken);
        var other = await _Store(store)
            .CountJobRunsAsync(new JobRunQuery { Functions = ["other.job"] }, cancellationToken: AbortToken);

        // then
        all.Should().Be(new JobRunCount(10_000, Capped: true));
        other.Should().Be(new JobRunCount(1, Capped: false));
    }

    [Fact]
    public async Task should_drop_a_failed_occurrence_once_a_later_one_succeeds_and_keep_a_failed_time_job_until_requeued()
    {
        // given
        var store = _Create();
        var cron = await _AddCronJobAsync(store, "report.build");
        await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, _Base.AddMinutes(-10));
        await _AddOccurrenceAsync(store, cron, JobStatus.Failed, _Base, fingerprint: "v1:occurrence");
        var job = await _AddTimeJobAsync(store, JobStatus.Failed, _Base, fingerprint: "v1:time");

        var before = await _GroupsAsync(store);

        // when
        await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, _Base.AddMinutes(10));
        var afterLaterSuccess = await _GroupsAsync(store);
        (await store.RequeueTimeJobAsync(job, traceParent: null, AbortToken)).Should().Be(JobRequeueOutcome.Requeued);
        var afterRequeue = await _GroupsAsync(store);

        // then
        before
            .Select(x => (x.Function, x.FailureFingerprint, x.Count))
            .Should()
            .BeEquivalentTo([("report.build", "v1:occurrence", 1), ("billing.charge", "v1:time", 1)]);
        afterLaterSuccess
            .Select(x => (x.Function, x.FailureFingerprint, x.Count))
            .Should()
            .Equal(("billing.charge", "v1:time", 1));
        afterRequeue.Should().BeEmpty();
    }

    [Fact]
    public async Task should_report_a_group_s_count_first_and_last_failure_and_recent_count()
    {
        // given
        var store = _Create();
        await _AddTimeJobAsync(store, JobStatus.Failed, _Base, fingerprint: "v1:a", executedAt: _Now.AddHours(-3));
        await _AddTimeJobAsync(store, JobStatus.Failed, _Base, fingerprint: "v1:a", executedAt: _Now.AddMinutes(-30));

        // when
        var group = (await _GroupsAsync(store)).Should().ContainSingle().Subject;

        // then
        group.Count.Should().Be(2);
        group.FirstFailedAt.Should().Be(_Now.AddHours(-3));
        group.LastFailedAt.Should().Be(_Now.AddMinutes(-30));
        group.RecentCount.Should().Be(1, "only one failed within the last hour");
    }

    [Fact]
    public async Task should_not_count_a_superseded_keyed_job_or_a_chain_member_as_actionable()
    {
        // given
        var store = _Create();
        var actionable = await _AddTimeJobAsync(store, JobStatus.Failed, _Base, fingerprint: "v1:x");
        var child = _TimeJob(JobStatus.Failed, scheduledAt: null, fingerprint: "v1:x");
        var parent = _TimeJob(JobStatus.Failed, _Base, fingerprint: "v1:x");
        parent.Children = [child];
        await store.AddTimeJobsAsync([parent], AbortToken);
        await _FailedKeyedAsync(store, "current", isCurrent: true);
        var superseded = await _FailedKeyedAsync(store, "superseded", isCurrent: false);

        // when
        var count = await _Store(store)
            .CountJobRunsAsync(new JobRunQuery { ActionableFailuresOnly = true }, cancellationToken: AbortToken);
        var listed = await _ReadAllPagesAsync(store, new JobRunQuery { ActionableFailuresOnly = true }, 10);

        // then
        count.Should().Be(new JobRunCount(2, Capped: false));
        listed.Should().Contain(actionable).And.NotContain([parent.Id, child.Id, superseded]);
        (await store.RequeueTimeJobAsync(superseded, traceParent: null, AbortToken))
            .Should()
            .Be(JobRequeueOutcome.SupersededGeneration, "the count leaves out exactly what a requeue refuses");
    }

    [Fact]
    public async Task should_leave_a_run_changed_after_the_high_water_mark_out_of_a_requeue_scope()
    {
        // given
        var store = _Create();
        var cron = await _AddCronJobAsync(store, "report.build");
        var unchanged = await _AddTimeJobAsync(store, JobStatus.Failed, _Base);
        var refailed = await _AddTimeJobAsync(store, JobStatus.Failed, _Base);
        var occurrence = await _AddOccurrenceAsync(store, cron, JobStatus.Failed, _Base);
        var highWater = (await store.GetLatestChangeMarkerAsync(AbortToken))!.Value;
        var staleMarker = (await _Store(store).GetJobRunAsync(refailed, AbortToken))!.ChangedAt;

        // A chunk requeued the run and it failed again after the Operation was confirmed.
        (await store.RequeueTimeJobAsync(refailed, traceParent: null, AbortToken))
            .Should()
            .Be(JobRequeueOutcome.Requeued);
        var claimed = (await store.AcquireImmediateTimeJobsAsync([refailed], AbortToken))
            .Should()
            .ContainSingle()
            .Subject;
        var fail = new JobExecutionState
        {
            FunctionName = "billing.charge",
            JobId = refailed,
            ClaimOwner = claimed.Lease.Holder!,
            ClaimGeneration = claimed.Lease.Generation,
        }.SetProperty(x => x.Status, JobStatus.Failed);
        (await store.UpdateTimeJobAsync(fail, AbortToken)).Should().Be(1);

        var scope = _Scope(JobOperationKind.Requeue, highWater);

        // when
        var chunk = await _Store(store).ReadJobOperationScopeAsync(scope, after: null, chunkSize: 10, AbortToken);
        var reach = await _Store(store).CountJobOperationScopeAsync(scope, cancellationToken: AbortToken);

        // then
        chunk.Targets.Select(x => x.Id).Should().Equal(unchanged, occurrence);
        reach.Should().Be(new JobRunCount(2, Capped: false));
        var occurrenceMarker = chunk.Targets[1].ChangedAt;
        (
            await store.RequeueCronJobOccurrenceIfUnchangedAsync(
                occurrence,
                occurrenceMarker.AddTicks(-1),
                null,
                AbortToken
            )
        )
            .Should()
            .Be(JobRequeueOutcome.Conflict);
        (await store.RequeueCronJobOccurrenceIfUnchangedAsync(occurrence, occurrenceMarker, null, AbortToken))
            .Should()
            .Be(JobRequeueOutcome.Requeued);
        (await store.RequeueTimeJobIfUnchangedAsync(refailed, staleMarker, traceParent: null, AbortToken))
            .Should()
            .Be(JobRequeueOutcome.Conflict);
        (await store.RequeueTimeJobIfUnchangedAsync(unchanged, chunk.Targets[0].ChangedAt, null, AbortToken))
            .Should()
            .Be(JobRequeueOutcome.Requeued);
        (await store.RequeueTimeJobIfUnchangedAsync(unchanged, chunk.Targets[0].ChangedAt, null, AbortToken))
            .Should()
            .Be(JobRequeueOutcome.NotFailed, "a resent chunk changes nothing");
    }

    [Fact]
    public async Task should_put_cancelled_and_skipped_runs_in_a_requeue_scope_but_keep_them_out_of_failure_groups()
    {
        // given
        var store = _Create();
        var cron = await _AddCronJobAsync(store, "report.build");
        var failed = await _AddTimeJobAsync(store, JobStatus.Failed, _Base);
        var cancelled = await _AddTimeJobAsync(store, JobStatus.Cancelled, _Base.AddMinutes(1));
        var skipped = await _AddOccurrenceAsync(store, cron, JobStatus.Skipped, _Base.AddMinutes(2));
        await _AddTimeJobAsync(store, JobStatus.Succeeded, _Base.AddMinutes(3));
        var highWater = (await store.GetLatestChangeMarkerAsync(AbortToken))!.Value;

        // when
        var chunk = await _Store(store)
            .ReadJobOperationScopeAsync(_Scope(JobOperationKind.Requeue, highWater), after: null, 10, AbortToken);
        var groups = await _GroupsAsync(store);

        // then
        chunk.Targets.Select(x => x.Id).Should().BeEquivalentTo([failed, cancelled, skipped]);
        groups.Should().ContainSingle().Which.Count.Should().Be(1, "only a failure asks for an operator");
        var skippedMarker = chunk.Targets.Single(x => x.Id == skipped).ChangedAt;
        (await store.RequeueCronJobOccurrenceIfUnchangedAsync(skipped, skippedMarker, null, AbortToken))
            .Should()
            .Be(JobRequeueOutcome.Requeued);
    }

    [Fact]
    public async Task should_keep_a_running_run_that_reported_progress_after_confirm_in_a_cancel_scope()
    {
        // given
        var store = _Create();
        var running = await _AddTimeJobAsync(store, JobStatus.Idle, _Base);
        var claimed = (await store.AcquireImmediateTimeJobsAsync([running], AbortToken))
            .Should()
            .ContainSingle()
            .Subject;
        await _AddTimeJobAsync(store, JobStatus.Idle, _Base, createdAt: _Now.AddMinutes(1));
        var highWater = (await store.GetLatestChangeMarkerAsync(AbortToken))!.Value;
        var scope = _Scope(JobOperationKind.Cancel, highWater);

        // when
        (
            await store.UpdateTimeJobProgressAsync(
                JobsLeaseTables.TimeJob(running, claimed.Lease.Generation),
                new JobProgress(40),
                AbortToken
            )
        )
            .Should()
            .BeTrue();
        var chunk = await _Store(store).ReadJobOperationScopeAsync(scope, after: null, chunkSize: 10, AbortToken);
        var deletable = await _Store(store)
            .ReadJobOperationScopeAsync(_Scope(JobOperationKind.Delete, highWater), null, 10, AbortToken);

        // then
        chunk.Targets.Select(x => x.Id).Should().Equal(running);
        chunk.Targets[0].ChangedAt.Should().BeAfter(highWater, "the progress write advanced the marker");
        deletable.Targets.Select(x => x.Id).Should().NotContain(running, "a running run is never deleted");
    }

    [Fact]
    public async Task should_delete_a_run_only_while_its_marker_is_unchanged()
    {
        // given
        var store = _Create();
        var cron = await _AddCronJobAsync(store, "report.build");
        var job = await _AddTimeJobAsync(store, JobStatus.Failed, _Base);
        var occurrence = await _AddOccurrenceAsync(store, cron, JobStatus.Failed, _Base);
        var highWater = (await store.GetLatestChangeMarkerAsync(AbortToken))!.Value;
        var chunk = await _Store(store)
            .ReadJobOperationScopeAsync(_Scope(JobOperationKind.Delete, highWater), null, 10, AbortToken);
        var jobMarker = chunk.Targets.Single(x => x.Id == job).ChangedAt;
        var occurrenceMarker = chunk.Targets.Single(x => x.Id == occurrence).ChangedAt;

        // when
        (await store.RequeueTimeJobAsync(job, traceParent: null, AbortToken)).Should().Be(JobRequeueOutcome.Requeued);
        var staleDelete = await store.RemoveTimeJobIfUnchangedAsync(job, jobMarker, AbortToken);
        var delete = await store.RemoveCronJobOccurrenceIfUnchangedAsync(occurrence, occurrenceMarker, AbortToken);

        // then
        staleDelete.Should().BeFalse();
        (await store.GetTimeJobByIdAsync(job, AbortToken)).Should().NotBeNull();
        delete.Should().BeTrue();
        (await store.GetCronJobOccurrenceByIdAsync(occurrence, AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task should_count_the_overview_figures_for_the_last_24_hours_and_the_24_hours_before()
    {
        // given
        var store = _Create();
        var cron = await _AddCronJobAsync(store, "report.build");
        await _AddTimeJobAsync(store, JobStatus.Succeeded, _Base, executedAt: _Now.AddHours(-1));
        await _AddTimeJobAsync(store, JobStatus.DueDone, _Base, executedAt: _Now.AddHours(-2));
        await _AddTimeJobAsync(store, JobStatus.Failed, _Base, executedAt: _Now.AddHours(-3));
        await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, _Base, executedAt: _Now.AddHours(-4));
        await _AddTimeJobAsync(store, JobStatus.Succeeded, _Base, executedAt: _Now.AddHours(-30));
        await _AddTimeJobAsync(store, JobStatus.Failed, _Base, executedAt: _Now.AddHours(-26));
        await _AddOccurrenceAsync(store, cron, JobStatus.Failed, _Base.AddHours(-30), executedAt: _Now.AddHours(-28));
        await _StartAsync(store, due: _Now.AddMinutes(-10), started: _Now.AddMinutes(-5));
        await _StartAsync(store, due: _Now.AddMinutes(-10), started: _Now.AddMinutes(-10).AddSeconds(30));
        await _StartAsync(store, due: _Now.AddHours(-31), started: _Now.AddHours(-30));

        // when
        var figures = await _Store(store).GetJobOverviewFiguresAsync(_Now, TimeSpan.FromMinutes(1), AbortToken);

        // then
        figures.Current.Should().Be(new JobRunWindowFigures(Succeeded: 3, Failed: 1, Late: 1));
        figures.Previous.Should().Be(new JobRunWindowFigures(Succeeded: 1, Failed: 2, Late: 1));
        figures.Current.SucceededShare.Should().Be(0.75);
        figures.Previous.SucceededShare.Should().BeApproximately(1d / 3, 1e-9);
    }

    [Fact]
    public async Task should_list_every_run_of_one_correlation_id_and_resolve_a_run_by_id()
    {
        // given
        var store = _Create();
        var cron = await _AddCronJobAsync(store, "report.build");
        var first = await _AddTimeJobAsync(store, JobStatus.Succeeded, _Base, correlationId: "order-7");
        var second = await _AddTimeJobAsync(store, JobStatus.Failed, _Base.AddMinutes(1), correlationId: "order-7");
        await _AddTimeJobAsync(store, JobStatus.Succeeded, _Base, correlationId: "order-8");
        var occurrence = await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, _Base);

        // when
        var traced = await _ReadAllPagesAsync(store, new JobRunQuery { CorrelationId = "order-7" }, 10);
        var resolved = await _Store(store).GetJobRunAsync(occurrence, AbortToken);

        // then
        traced.Should().Equal(first, second);
        resolved!.Kind.Should().Be(JobRunKind.CronJobOccurrence);
        resolved.CronJobId.Should().Be(cron.Id);
        (await _Store(store).GetJobRunAsync(Guid.NewGuid(), AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task should_read_exact_correlation_matches_chain_causation_and_unrun_occurrence_due_time()
    {
        var store = _Create();
        var upperCron = await _AddCronJobAsync(store, "report.build", correlationId: "C-42");
        var lowerCron = await _AddCronJobAsync(store, "report.build", correlationId: "c-42");
        var upper = await _AddTimeJobAsync(store, JobStatus.Succeeded, _Base, correlationId: "C-42");
        var lower = await _AddTimeJobAsync(store, JobStatus.Succeeded, _Base.AddMinutes(1), correlationId: "c-42");
        await _AddTimeJobAsync(store, JobStatus.Succeeded, _Base.AddMinutes(2), correlationId: "c-42 ");
        var upperOccurrence = await _AddOccurrenceAsync(store, upperCron, JobStatus.Succeeded, _Base.AddMinutes(3));
        var lowerOccurrence = await _AddOccurrenceAsync(store, lowerCron, JobStatus.Succeeded, _Base.AddMinutes(4));

        var root = await _AddTimeJobAsync(store, JobStatus.Succeeded, _Base, correlationId: "chain-1");
        var child = await _AddTimeJobAsync(
            store,
            JobStatus.Succeeded,
            _Base.AddMinutes(1),
            correlationId: "chain-1",
            causationId: root.ToString("D")
        );
        var grandchild = await _AddTimeJobAsync(
            store,
            JobStatus.Failed,
            _Base.AddMinutes(2),
            correlationId: "chain-1",
            causationId: child.ToString("D")
        );

        var nightly = await _AddCronJobAsync(store, "report.build", correlationId: "nightly-1");
        var due = _Base.AddHours(2);
        var unrun = await _AddOccurrenceAsync(store, nightly, JobStatus.Idle, due);

        var lowerRead = await _Store(store).ReadJobRunsByCorrelationAsync("c-42", 10, AbortToken);
        var upperRead = await _Store(store).ReadJobRunsByCorrelationAsync("C-42", 10, AbortToken);
        var chain = await _Store(store).ReadJobRunsByCorrelationAsync("chain-1", 10, AbortToken);
        var idleRun = (await _Store(store).ReadJobRunsByCorrelationAsync("nightly-1", 10, AbortToken))
            .Should()
            .ContainSingle()
            .Subject;

        lowerRead.Select(x => x.Id).Should().Equal(lower, lowerOccurrence);
        upperRead.Select(x => x.Id).Should().Equal(upper, upperOccurrence);
        chain.Select(x => x.Id).Should().Equal(root, child, grandchild);
        chain.Select(x => x.CausationId).Should().Equal(null, root.ToString("D"), child.ToString("D"));
        idleRun.Id.Should().Be(unrun);
        idleRun.Kind.Should().Be(JobRunKind.CronJobOccurrence);
        idleRun.Status.Should().Be(JobStatus.Idle);
        idleRun.ScheduledAt.Should().Be(due);
        idleRun.ExecutedAt.Should().BeNull();
    }

    [Fact]
    public async Task should_fill_the_limit_from_matching_runs_when_case_variants_are_interleaved()
    {
        // given
        var store = _Create();
        var matching = new List<Guid>();

        for (var index = 0; index < 1000; index++)
        {
            var variant = index % 5 < 2;
            var id = await _AddTimeJobAsync(
                store,
                JobStatus.Succeeded,
                _Base.AddMinutes(index),
                correlationId: variant ? "LOAD-1" : "load-1"
            );

            if (!variant)
            {
                matching.Add(id);
            }
        }

        // when
        var runs = await _Store(store).ReadJobRunsByCorrelationAsync("load-1", 501, AbortToken);

        // then
        runs.Select(x => x.Id).Should().Equal(matching.Take(501));
    }

    [Fact]
    public async Task should_report_per_function_stats_across_both_kinds()
    {
        // given
        var store = _Create();
        var cron = await _AddCronJobAsync(store, "billing.charge");
        await _AddTimeJobAsync(store, JobStatus.Succeeded, _Base, executedAt: _Now.AddHours(-1));
        await _AddTimeJobAsync(store, JobStatus.Failed, _Base, executedAt: _Now.AddHours(-2));
        await _AddTimeJobAsync(store, JobStatus.Idle, _Base.AddHours(2));
        await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, _Base, executedAt: _Now.AddMinutes(-5));
        await _AddTimeJobAsync(store, JobStatus.Succeeded, _Base, executedAt: _Now.AddDays(-3));

        // when
        var stats = await _Store(store).GetJobFunctionStatsAsync(_Now.AddDays(-1), AbortToken);

        // then
        var charge = stats.Should().ContainSingle().Subject;
        charge.Function.Should().Be("billing.charge");
        charge.Succeeded.Should().Be(2);
        charge.Failed.Should().Be(1);
        charge.Waiting.Should().Be(1);
        charge.LastExecutedAt.Should().Be(_Now.AddMinutes(-5));
    }

    [Fact]
    public async Task should_select_latest_started_occurrence_per_cron_job_ignoring_idle_and_queued()
    {
        var store = _Create();
        await _AddCronJobAsync(store, "empty.job");
        var waitingOnly = await _AddCronJobAsync(store, "waiting.job");
        await _AddOccurrenceAsync(store, waitingOnly, JobStatus.Idle, _Base);
        await _AddOccurrenceAsync(store, waitingOnly, JobStatus.Queued, _Base.AddMinutes(1));

        // Earliest ended last (like a requeue): scheduled time decides, not ExecutedAt.
        var multi = await _AddCronJobAsync(store, "multi.job");
        await _AddOccurrenceAsync(store, multi, JobStatus.Succeeded, _Base, executedAt: _Now.AddMinutes(-1));
        await _AddOccurrenceAsync(store, multi, JobStatus.Succeeded, _Base.AddMinutes(10));
        var multiLatest = await _AddOccurrenceAsync(
            store,
            multi,
            JobStatus.Failed,
            _Base.AddMinutes(20),
            executedAt: _Now.AddMinutes(-50)
        );

        var withWaiting = await _AddCronJobAsync(store, "finished.job");
        var finished = await _AddOccurrenceAsync(store, withWaiting, JobStatus.Succeeded, _Base);
        await _AddOccurrenceAsync(store, withWaiting, JobStatus.Queued, _Base.AddMinutes(10));
        await _AddOccurrenceAsync(store, withWaiting, JobStatus.Idle, _Base.AddHours(2));

        var runningCron = await _AddCronJobAsync(store, "running.job");
        await _AddOccurrenceAsync(store, runningCron, JobStatus.Succeeded, _Base);
        var inProgress = await _AddOccurrenceAsync(store, runningCron, JobStatus.InProgress, _Base.AddMinutes(30));

        var lastRuns = await _Store(store).GetCronJobLastRunsAsync(AbortToken);

        lastRuns.Keys.Should().BeEquivalentTo([multi.Id, withWaiting.Id, runningCron.Id]);
        lastRuns[multi.Id].CronJobId.Should().Be(multi.Id);
        lastRuns[multi.Id].OccurrenceId.Should().Be(multiLatest);
        lastRuns[multi.Id].Status.Should().Be(JobStatus.Failed);
        lastRuns[multi.Id].ExecutedAt.Should().Be(_Now.AddMinutes(-50));
        lastRuns[withWaiting.Id].OccurrenceId.Should().Be(finished);
        lastRuns[withWaiting.Id].Status.Should().Be(JobStatus.Succeeded);
        lastRuns[runningCron.Id].OccurrenceId.Should().Be(inProgress);
        lastRuns[runningCron.Id].Status.Should().Be(JobStatus.InProgress);
        lastRuns[runningCron.Id].ExecutedAt.Should().BeNull();
    }

    [Fact]
    public async Task should_return_the_run_lists_newest_occurrence_when_two_share_a_scheduled_time()
    {
        // given
        var store = _Create();
        var cron = await _AddCronJobAsync(store, "report.build");
        await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, _Base.AddMinutes(-10));

        for (var index = 0; index < 6; index++)
        {
            await _AddOccurrenceAsync(store, cron, JobStatus.Skipped, _Base);
        }

        // when
        var lastRuns = await _Store(store).GetCronJobLastRunsAsync(AbortToken);

        // then
        var newestFirst = await _Store(store)
            .ListJobRunsAsync(
                new JobRunQuery { CronJobId = cron.Id, SortDirection = ListSortDirection.Descending },
                after: null,
                pageSize: 1,
                AbortToken
            );
        lastRuns[cron.Id].OccurrenceId.Should().Be(newestFirst.Runs.Should().ContainSingle().Subject.Id);
    }

    [Fact]
    public async Task should_count_runs_per_status_in_each_bucket_by_scheduled_time_and_an_empty_bucket_as_zero()
    {
        // given
        var store = _Create();
        var start = new DateTimeOffset(_Now.UtcDateTime.Date, TimeSpan.Zero).AddDays(-2);
        DateTimeOffset[] edges = [start, start.AddDays(1), start.AddDays(2), start.AddDays(3), start.AddDays(4)];
        var cron = await _AddCronJobAsync(store, "report.build");
        await _AddTimeJobAsync(store, JobStatus.Succeeded, start);
        await _AddTimeJobAsync(store, JobStatus.Failed, start.AddHours(23).AddMinutes(59));
        await _AddOccurrenceAsync(store, cron, JobStatus.Succeeded, start.AddHours(5));
        await _AddTimeJobAsync(store, JobStatus.Idle, start.AddDays(3).AddHours(1));
        await _AddTimeJobAsync(store, JobStatus.Queued, start.AddDays(3).AddHours(2));
        await _AddTimeJobAsync(store, JobStatus.Idle, start.AddDays(4));
        await _AddTimeJobAsync(store, JobStatus.Idle, scheduledAt: null);

        // when
        var buckets = await _Store(store).CountJobRunsByBucketAsync(new JobRunQuery(), edges, AbortToken);
        var timeJobs = await _Store(store)
            .CountJobRunsByBucketAsync(new JobRunQuery { Kind = JobRunKind.TimeJob }, edges, AbortToken);

        // then
        buckets.Select(x => x.Start).Should().Equal(edges[..^1]);
        buckets.Select(x => x.End).Should().Equal(edges[1..]);
        buckets[0]
            .Counts.Should()
            .BeEquivalentTo(new Dictionary<JobStatus, int> { [JobStatus.Succeeded] = 2, [JobStatus.Failed] = 1 });
        buckets[1].Counts.Should().NotBeNull().And.BeEmpty();
        buckets[2].Counts.Should().NotBeNull().And.BeEmpty();
        buckets[3]
            .Counts.Should()
            .BeEquivalentTo(new Dictionary<JobStatus, int> { [JobStatus.Idle] = 1, [JobStatus.Queued] = 1 });
        timeJobs[0]
            .Counts.Should()
            .BeEquivalentTo(new Dictionary<JobStatus, int> { [JobStatus.Succeeded] = 1, [JobStatus.Failed] = 1 });
    }

    [Fact]
    public async Task should_refuse_bucket_edges_that_are_too_few_or_not_strictly_ascending()
    {
        // given
        var store = _Create();

        // when
        var single = () => _Store(store).CountJobRunsByBucketAsync(new JobRunQuery(), [_Base], AbortToken);
        var repeated = () => _Store(store).CountJobRunsByBucketAsync(new JobRunQuery(), [_Base, _Base], AbortToken);

        // then
        await single.Should().ThrowAsync<ArgumentException>();
        await repeated.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task should_count_in_progress_runs_per_claim_owner_and_stop_each_at_the_cap()
    {
        // given
        var store = _Create();
        await _StartAsync(store, _Now.AddMinutes(-10), _Now.AddMinutes(-9));
        await _StartAsync(store, _Now.AddMinutes(-8), _Now.AddMinutes(-7));
        await _AddTimeJobAsync(store, JobStatus.Succeeded, _Base);

        // when
        var running = await _Store(store).CountInProgressJobRunsByOwnerAsync(cancellationToken: AbortToken);
        var capped = await _Store(store).CountInProgressJobRunsByOwnerAsync(cap: 1, AbortToken);

        // then
        running.Should().BeEquivalentTo(new Dictionary<string, JobRunCount> { [_Owner] = new(2, Capped: false) });
        capped[_Owner].Should().Be(new JobRunCount(1, Capped: true));
    }

    [Fact]
    public async Task should_exclude_fan_out_branches_and_join_from_delete_scope_and_guarded_single_delete()
    {
        // given
        var store = _Create();
        var join = _TimeJob(JobStatus.Failed, _Base);
        join.JoinPolicy = JoinPolicy.AllSucceeded;
        join.RunCondition = RunCondition.OnSuccess;
        var branch1 = _TimeJob(JobStatus.Failed, _Base);
        branch1.JoinId = join.Id;
        branch1.RunCondition = RunCondition.OnSuccess;
        var branch2 = _TimeJob(JobStatus.Failed, _Base);
        branch2.JoinId = join.Id;
        branch2.RunCondition = RunCondition.OnSuccess;
        var fanOut = _TimeJob(JobStatus.Failed, _Base);
        fanOut.Children = [branch1, branch2, join];
        await store.AddTimeJobsAsync([fanOut], AbortToken);

        var highWater = (await _Store(store).GetLatestChangeMarkerAsync(AbortToken))!.Value;
        var scope = _Scope(JobOperationKind.Delete, highWater);

        // when
        var count = await _Store(store).CountJobOperationScopeAsync(scope, cancellationToken: AbortToken);
        var chunk = await _Store(store).ReadJobOperationScopeAsync(scope, after: null, chunkSize: 10, AbortToken);
        var branchRun = (await _Store(store).GetJobRunAsync(branch1.Id, AbortToken))!;
        var joinRun = (await _Store(store).GetJobRunAsync(join.Id, AbortToken))!;
        var branchDeleted = await _Store(store)
            .RemoveTimeJobIfUnchangedAsync(branch1.Id, branchRun.ChangedAt, AbortToken);
        var joinDeleted = await _Store(store).RemoveTimeJobIfUnchangedAsync(join.Id, joinRun.ChangedAt, AbortToken);

        // then
        count.Should().Be(new JobRunCount(1, Capped: false));
        chunk.Targets.Select(x => x.Id).Should().Equal(fanOut.Id);
        branchDeleted.Should().BeFalse();
        joinDeleted.Should().BeFalse();
        (await store.GetTimeJobByIdAsync(branch1.Id, AbortToken)).Should().NotBeNull();
        (await store.GetTimeJobByIdAsync(join.Id, AbortToken)).Should().NotBeNull();

        // Plain RemoveTimeJobsAsync still refuses partial fan-out deletion.
        var plainPartial = () => store.RemoveTimeJobsAsync([branch1.Id], AbortToken);
        await plainPartial.Should().ThrowAsync<InvalidOperationException>();

        // Deleting the fan-out node itself removes the whole group.
        var fanOutDeleted = await _Store(store)
            .RemoveTimeJobIfUnchangedAsync(fanOut.Id, chunk.Targets[0].ChangedAt, AbortToken);
        fanOutDeleted.Should().BeTrue();
        (await store.GetTimeJobByIdAsync(fanOut.Id, AbortToken)).Should().BeNull();
        (await store.GetTimeJobByIdAsync(branch1.Id, AbortToken)).Should().BeNull();
        (await store.GetTimeJobByIdAsync(branch2.Id, AbortToken)).Should().BeNull();
        (await store.GetTimeJobByIdAsync(join.Id, AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task should_keep_today_and_recent_runs_in_cron_graph_range_and_clamp_calendar_bounds()
    {
        // given
        var store = _Create();
        var manyPast = await _AddCronJobAsync(store, "report.many-past");
        var emptyCron = await _AddCronJobAsync(store, "report.empty");
        var today = _Now.UtcDateTime.Date;

        for (var daysAgo = 1; daysAgo <= 10; daysAgo++)
        {
            await _AddOccurrenceAsync(
                store,
                manyPast,
                JobStatus.Succeeded,
                new DateTimeOffset(today.AddDays(-daysAgo), TimeSpan.Zero).AddHours(6)
            );
        }

        await _AddOccurrenceAsync(
            store,
            manyPast,
            JobStatus.Failed,
            new DateTimeOffset(today, TimeSpan.Zero).AddHours(6)
        );

        // when
        var manyPastCounts = await store.GetCronOccurrenceGraphStatusCountsAsync(manyPast.Id, today, AbortToken);
        var emptyCounts = await store.GetCronOccurrenceGraphStatusCountsAsync(emptyCron.Id, today, AbortToken);
        var minBoundCounts = await store.GetCronOccurrenceGraphStatusCountsAsync(
            emptyCron.Id,
            DateTime.SpecifyKind(DateTime.MinValue.Date, DateTimeKind.Utc),
            AbortToken
        );
        var maxBoundCounts = await store.GetCronOccurrenceGraphStatusCountsAsync(
            emptyCron.Id,
            DateTime.SpecifyKind(DateTime.MaxValue.Date, DateTimeKind.Utc),
            AbortToken
        );

        // then
        var manyPastBoundaries = manyPastCounts.Where(x => x.IsRangeBoundary).Select(x => x.Date).Order().ToArray();
        manyPastBoundaries.Should().Equal(today.AddDays(-10), today.AddDays(3));
        manyPastCounts.Should().Contain(x => !x.IsRangeBoundary && x.Date == today && x.Status == JobStatus.Failed);
        manyPastCounts.Where(x => !x.IsRangeBoundary).Sum(x => x.Count).Should().Be(11);

        var emptyBoundaries = emptyCounts.Where(x => x.IsRangeBoundary).Select(x => x.Date).Order().ToArray();
        emptyBoundaries.Should().Equal(today.AddDays(-6), today.AddDays(7));
        ((emptyBoundaries[1] - emptyBoundaries[0]).Days + 1).Should().Be(14);

        minBoundCounts
            .Where(x => x.IsRangeBoundary)
            .Select(x => x.Date)
            .Order()
            .Should()
            .Equal(DateTime.MinValue.Date, DateTime.MinValue.Date.AddDays(7));
        maxBoundCounts
            .Where(x => x.IsRangeBoundary)
            .Select(x => x.Date)
            .Order()
            .Should()
            .Equal(DateTime.MaxValue.Date.AddDays(-6), DateTime.MaxValue.Date);
    }

    [Fact]
    public async Task should_handle_empty_and_non_positive_page_sizes_in_pagination_result_and_in_memory_pages()
    {
        // given
        var store = _Create();
        var zeroSizeResult = new PaginationResult<int>
        {
            Items = [],
            TotalCount = 5,
            PageNumber = 1,
            PageSize = 0,
        };
        var negativeSizeResult = new PaginationResult<int>
        {
            Items = [],
            TotalCount = 5,
            PageNumber = 1,
            PageSize = -10,
        };
        var emptyResult = new PaginationResult<int>
        {
            Items = [],
            TotalCount = 0,
            PageNumber = 1,
            PageSize = 20,
        };

        // when
        var emptyTimePage = await store.GetTimeJobsPaginatedAsync(null, pageNumber: 0, pageSize: 0, AbortToken);
        var emptyCronPage = await store.GetCronJobsPaginatedAsync(null, pageNumber: 0, pageSize: -1, AbortToken);
        var emptyOccurrencePage = await store.GetAllCronJobOccurrencesPaginatedAsync(
            null,
            pageNumber: 0,
            pageSize: 0,
            AbortToken
        );

        // then
        zeroSizeResult.TotalPages.Should().Be(0);
        zeroSizeResult.HasNextPage.Should().BeFalse();
        zeroSizeResult.FirstItemIndex.Should().Be(0);
        zeroSizeResult.LastItemIndex.Should().Be(0);

        negativeSizeResult.TotalPages.Should().Be(0);
        negativeSizeResult.HasNextPage.Should().BeFalse();
        negativeSizeResult.FirstItemIndex.Should().Be(0);
        negativeSizeResult.LastItemIndex.Should().Be(0);

        emptyResult.TotalPages.Should().Be(0);
        emptyResult.FirstItemIndex.Should().Be(0);
        emptyResult.LastItemIndex.Should().Be(0);

        emptyTimePage.PageNumber.Should().Be(1);
        emptyTimePage.PageSize.Should().Be(1);
        emptyTimePage.FirstItemIndex.Should().Be(0);
        emptyTimePage.LastItemIndex.Should().Be(0);

        emptyCronPage.PageNumber.Should().Be(1);
        emptyCronPage.PageSize.Should().Be(1);
        emptyOccurrencePage.PageNumber.Should().Be(1);
        emptyOccurrencePage.PageSize.Should().Be(1);
    }

    [Theory]
    [InlineData((JobRunKind)0)]
    [InlineData((JobRunKind)99)]
    public void should_refuse_formatting_an_undefined_job_operation_cursor_kind(JobRunKind invalidKind)
    {
        // given
        var cursor = new JobOperationCursor(invalidKind, Guid.NewGuid());

        // when
        var act = () => cursor.ToString();

        // then
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task should_clamp_overview_figure_windows_at_min_value_and_normalize_offset()
    {
        // given
        var store = _Create();
        var nearMin = DateTimeOffset.MinValue.AddHours(10);
        var localNow = _Now.ToOffset(TimeSpan.FromHours(2));
        await _AddTimeJobAsync(store, JobStatus.Succeeded, _Base, executedAt: _Now.AddHours(-1));

        // when
        var minFigures = await _Store(store)
            .GetJobOverviewFiguresAsync(DateTimeOffset.MinValue, TimeSpan.FromMinutes(1), AbortToken);
        var nearMinFigures = await _Store(store)
            .GetJobOverviewFiguresAsync(nearMin, TimeSpan.FromMinutes(1), AbortToken);
        var localFigures = await _Store(store)
            .GetJobOverviewFiguresAsync(localNow, TimeSpan.FromMinutes(1), AbortToken);

        // then
        minFigures.Current.Should().Be(new JobRunWindowFigures(Succeeded: 0, Failed: 0, Late: 0));
        minFigures.Previous.Should().Be(new JobRunWindowFigures(Succeeded: 0, Failed: 0, Late: 0));
        nearMinFigures.Current.Should().Be(new JobRunWindowFigures(Succeeded: 0, Failed: 0, Late: 0));
        nearMinFigures.Previous.Should().Be(new JobRunWindowFigures(Succeeded: 0, Failed: 0, Late: 0));
        localFigures.Current.Succeeded.Should().Be(1);
    }

    [Fact]
    public async Task should_count_full_inclusive_utc_calendar_days_when_daily_status_bounds_have_time_of_day()
    {
        // given
        var store = _Create();
        var cron = await _AddCronJobAsync(store, "report.daily");
        var day = _Now.UtcDateTime.Date;
        await _AddTimeJobAsync(store, JobStatus.Succeeded, new DateTimeOffset(day, TimeSpan.Zero).AddHours(3));
        await _AddOccurrenceAsync(store, cron, JobStatus.Failed, new DateTimeOffset(day, TimeSpan.Zero).AddHours(4));
        var midday = DateTime.SpecifyKind(day.AddHours(12), DateTimeKind.Utc);

        // when
        var timeCounts = await store.GetTimeJobDailyStatusCountsAsync(midday, midday, AbortToken);
        var allCronCounts = await store.GetCronOccurrenceDailyStatusCountsAsync(midday, midday, AbortToken);
        var singleCronCounts = await store.GetCronOccurrenceDailyStatusCountsAsync(cron.Id, midday, midday, AbortToken);

        // then
        timeCounts.Should().ContainSingle().Which.Should().Be((day, JobStatus.Succeeded, 1));
        allCronCounts.Should().ContainSingle().Which.Should().Be((day, JobStatus.Failed, 1));
        singleCronCounts.Should().ContainSingle().Which.Should().Be((day, JobStatus.Failed, 1));
    }

    private static JobOperationScope _Scope(JobOperationKind kind, DateTimeOffset highWater)
    {
        return new JobOperationScope
        {
            Kind = kind,
            Query = new JobRunQuery(),
            HighWaterMark = highWater,
            ConfirmedAt = _Now,
        };
    }

    private async Task<List<Guid>> _ReadAllPagesAsync(
        JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        JobRunQuery query,
        int pageSize
    )
    {
        return [.. (await _ReadAllRunsAsync(store, query, pageSize)).Select(static x => x.Id)];
    }

    private async Task<List<JobRunSummary>> _ReadAllRunsAsync(
        JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        JobRunQuery query,
        int pageSize
    )
    {
        var runs = new List<JobRunSummary>();
        JobRunCursor? cursor = null;

        do
        {
            var page = await _Store(store).ListJobRunsAsync(query, cursor, pageSize, AbortToken);
            runs.AddRange(page.Runs);
            // The cursor crosses HTTP as text between pages.
            cursor = page.Next is { } next && JobRunCursor.TryParse(next.ToString(), out var parsed) ? parsed : null;
        } while (cursor is not null);

        return runs;
    }

    private async Task<IReadOnlyList<JobFailureGroup>> _GroupsAsync(
        JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity> store
    )
    {
        return await _Store(store).GetJobFailureGroupsAsync(_Now.AddHours(-1), cancellationToken: AbortToken);
    }

    private async Task _StartAsync(
        JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        DateTimeOffset due,
        DateTimeOffset started
    )
    {
        var id = await _AddTimeJobAsync(store, JobStatus.Idle, due);
        var claimed = (await store.AcquireImmediateTimeJobsAsync([id], AbortToken)).Should().ContainSingle().Subject;
        (
            await store.OpenTimeJobAttemptAsync(
                JobsLeaseTables.TimeJob(id, claimed.Lease.Generation),
                claimed.Lease.Holder!,
                started,
                AbortToken
            )
        )
            .Should()
            .BeTrue();
    }

    private async Task<Guid> _AddTimeJobAsync(
        JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        JobStatus status,
        DateTimeOffset? scheduledAt,
        string function = "billing.charge",
        string? fingerprint = null,
        DateTimeOffset? executedAt = null,
        DateTimeOffset? createdAt = null,
        string? correlationId = null,
        string? causationId = null
    )
    {
        var job = _TimeJob(status, scheduledAt, function, fingerprint, executedAt, createdAt);
        job.CorrelationId = correlationId;
        job.CausationId = causationId;
        await store.AddTimeJobsAsync([job], AbortToken);

        return job.Id;
    }

    private static TimeJobEntity _TimeJob(
        JobStatus status,
        DateTimeOffset? scheduledAt,
        string function = "billing.charge",
        string? fingerprint = null,
        DateTimeOffset? executedAt = null,
        DateTimeOffset? createdAt = null
    )
    {
        var finished = status is JobStatus.Succeeded or JobStatus.DueDone or JobStatus.Failed;

        return new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = function,
            Status = status,
            ScheduledAt = scheduledAt,
            ExecutedAt = finished ? executedAt ?? _Now.AddMinutes(-30) : null,
            ExceptionMessage = status == JobStatus.Failed ? "boom" : null,
            FailureFingerprint = status == JobStatus.Failed ? fingerprint ?? "v1:default" : null,
            CreatedAt = createdAt ?? _Now.AddHours(-2),
            UpdatedAt = _Now.AddHours(-2),
        };
    }

    private async Task<CronJobEntity> _AddCronJobAsync(
        JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        string function,
        int retries = 0,
        TimeSpan[]? retryDelays = null,
        string? correlationId = null
    )
    {
        var cron = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = function,
            CorrelationId = correlationId,
            Retries = retries,
            RetryDelays = retryDelays,
            Expression = "0 0 * * * *",
            ReconciledThrough = _Base,
            NextDueAt = _Base.AddHours(2),
            CreatedAt = _Now.AddDays(-1),
            UpdatedAt = _Now.AddDays(-1),
        };
        await store.InsertCronJobsAsync([cron], AbortToken);

        return cron;
    }

    private async Task<Guid> _AddOccurrenceAsync(
        JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        CronJobEntity cron,
        JobStatus status,
        DateTimeOffset scheduledAt,
        string? fingerprint = null,
        DateTimeOffset? executedAt = null
    )
    {
        var finished = status is JobStatus.Succeeded or JobStatus.Failed;
        var occurrence = new CronJobOccurrenceEntity<CronJobEntity>
        {
            Id = Guid.NewGuid(),
            CronJobId = cron.Id,
            CronJob = cron,
            Function = cron.Function,
            Status = status,
            ScheduledAt = scheduledAt,
            ExecutedAt = finished ? executedAt ?? _Now.AddMinutes(-30) : null,
            ExceptionMessage = status == JobStatus.Failed ? "boom" : null,
            FailureFingerprint = status == JobStatus.Failed ? fingerprint ?? "v1:default" : null,
            CreatedAt = _Now.AddHours(-2),
            UpdatedAt = _Now.AddHours(-2),
        };
        await store.InsertCronJobOccurrencesAsync([occurrence], AbortToken);

        return occurrence.Id;
    }

    // A keyed row reaches Failed only by executing, which this store test does not drive; the stored row is edited in
    // place instead, as the requeue tests do.
    private async Task<Guid> _FailedKeyedAsync(
        JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        string key,
        bool isCurrent
    )
    {
        var scheduled = await store.ScheduleKeyedTimeJobAsync(
            new JobKey(key),
            JobsKeyedSchedulingScenarios.Candidate(),
            cancellationToken: AbortToken
        );
        var id = scheduled.RunId!.Value;
        var rows =
            (ConcurrentDictionary<Guid, TimeJobEntity>)
                typeof(JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>)
                    .GetField("_timeJobs", BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)!
                    .GetValue(store)!;
        var failed = rows[id].Clone();
        failed.Status = JobStatus.Failed;
        failed.ExceptionMessage = "boom";
        failed.FailureFingerprint = "v1:x";
        failed.IsCurrentGeneration = isCurrent;
        rows[id] = failed;

        return id;
    }

    private static IJobPersistenceProvider<TimeJobEntity, CronJobEntity> _Store(
        JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity> store
    ) => store;

    [Fact]
    public async Task requeue_time_job_clears_cancel_requested_at()
    {
        var store = _Create();
        var job = _TimeJob(JobStatus.Cancelled, _Base);
        job.CancelRequested = true;
        job.CancelRequestedAt = _Base.AddMinutes(1);
        await store.AddTimeJobsAsync([job], AbortToken);

        var outcome = await store.RequeueTimeJobAsync(job.Id, traceParent: null, AbortToken);

        outcome.Should().Be(JobRequeueOutcome.Requeued);
        var requeued = (await store.GetTimeJobByIdAsync(job.Id, AbortToken))!;
        requeued.CancelRequested.Should().BeFalse();
        requeued.CancelRequestedAt.Should().BeNull();
    }

    [Fact]
    public async Task requeue_cron_occurrence_resets_disposition_to_accounted()
    {
        var store = _Create();
        var cron = await _AddCronJobAsync(store, "cron.requeue");
        var occurrence = new CronJobOccurrenceEntity<CronJobEntity>
        {
            Id = Guid.NewGuid(),
            CronJobId = cron.Id,
            CronJob = cron,
            Function = cron.Function,
            Status = JobStatus.Skipped,
            SkippedReason = "Missed run",
            Disposition = CronOccurrenceDisposition.ReplacementOwed,
            ScheduledAt = _Base,
            CreatedAt = _Base,
            UpdatedAt = _Base,
        };
        await store.InsertCronJobOccurrencesAsync([occurrence], AbortToken);

        var outcome = await store.RequeueCronJobOccurrenceAsync(occurrence.Id, traceParent: null, AbortToken);

        outcome.Should().Be(JobRequeueOutcome.Requeued);
        var requeued = (await store.GetAllCronJobOccurrencesAsync(x => x.Id == occurrence.Id, AbortToken)).Single();
        requeued.Disposition.Should().Be(CronOccurrenceDisposition.Accounted);
        requeued.SkippedReason.Should().BeNull();
    }

    [Fact]
    public async Task count_job_run_window_does_not_overflow_when_scheduled_at_is_near_max_value()
    {
        var store = _Create();
        var job = _TimeJob(JobStatus.InProgress, DateTimeOffset.MaxValue.AddSeconds(-1));
        job.Lease = TestLeases.Held(_Owner, _Now.AddMinutes(5));
        await store.AddTimeJobsAsync([job], AbortToken);
        (await store.OpenTimeJobAttemptAsync(JobsLeaseTables.TimeJob(job.Id, 1), _Owner, _Now, AbortToken))
            .Should()
            .BeTrue();

        var figures = await store.CountJobRunWindowAsync(
            JobRunKind.TimeJob,
            _Now.AddMinutes(-5),
            _Now.AddMinutes(5),
            TimeSpan.FromMinutes(5),
            AbortToken
        );

        figures.Late.Should().Be(0);

        var negativeThreshold = await store.CountJobRunWindowAsync(
            JobRunKind.TimeJob,
            _Now.AddMinutes(-5),
            _Now.AddMinutes(5),
            TimeSpan.FromMinutes(-5),
            AbortToken
        );

        negativeThreshold.Late.Should().Be(0);
    }

    [Fact]
    public async Task count_job_run_bucket_rows_rejects_invalid_boundaries()
    {
        var store = _Create();

        var empty = () => store.CountJobRunBucketRowsAsync(JobRunKind.TimeJob, new JobRunQuery(), [], AbortToken);
        var single = () => store.CountJobRunBucketRowsAsync(JobRunKind.TimeJob, new JobRunQuery(), [_Base], AbortToken);
        var equal = () =>
            store.CountJobRunBucketRowsAsync(JobRunKind.TimeJob, new JobRunQuery(), [_Base, _Base], AbortToken);
        var descending = () =>
            store.CountJobRunBucketRowsAsync(
                JobRunKind.TimeJob,
                new JobRunQuery(),
                [_Base.AddMinutes(1), _Base],
                AbortToken
            );

        await empty.Should().ThrowAsync<ArgumentException>().WithParameterName("boundaries");
        await single.Should().ThrowAsync<ArgumentException>().WithParameterName("boundaries");
        await equal.Should().ThrowAsync<ArgumentException>().WithParameterName("boundaries");
        await descending.Should().ThrowAsync<ArgumentException>().WithParameterName("boundaries");
    }

    [Fact]
    public async Task count_job_runs_and_operation_scope_handle_int_max_value_cap_without_overflow()
    {
        var store = _Create();
        await _AddTimeJobAsync(store, JobStatus.Failed, _Base);
        var cron = await _AddCronJobAsync(store, "cap.cron");
        await _AddOccurrenceAsync(store, cron, JobStatus.Failed, _Base.AddMinutes(1));

        var runsCount = await _Store(store).CountJobRunsAsync(new JobRunQuery(), cap: int.MaxValue, AbortToken);
        runsCount.Count.Should().Be(2);
        runsCount.Capped.Should().BeFalse();

        var highWater = (await store.GetLatestChangeMarkerAsync(AbortToken))!.Value;
        var scope = new JobOperationScope
        {
            Kind = JobOperationKind.Requeue,
            Query = new JobRunQuery { Statuses = [JobStatus.Failed] },
            HighWaterMark = highWater,
            ConfirmedAt = _Now,
        };
        var scopeCount = await _Store(store).CountJobOperationScopeAsync(scope, cap: int.MaxValue, AbortToken);
        scopeCount.Count.Should().Be(2);
        scopeCount.Capped.Should().BeFalse();
    }

    private static JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity> _Create()
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(_Now));
        services.AddHeadlessGuidGenerator();
        services.AddSingleton(new SchedulerOptionsBuilder { NodeId = _Owner, LeaseDuration = TimeSpan.FromMinutes(5) });

        return new JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>(services.BuildServiceProvider());
    }
}
