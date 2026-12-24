// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using Headless.Dashboard;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Dashboard;

/// <summary>
/// The Jobs module's read capabilities and its stream feed: Needs you groups failures by cause and names a function no
/// node runs, the Overview reads the store's figures, a change made on this node is published once with the marker
/// read back from its row, and every change reaches the change reader.
/// </summary>
public sealed class JobsModuleSourcesTests : TestBase
{
    private static readonly ClaimsPrincipal _User = new(new ClaimsIdentity("test"));
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task should_list_one_needs_you_item_per_function_and_fingerprint_recommending_requeue_over_the_group()
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var now = _time.GetUtcNow();
        await node.Store.AddTimeJobsAsync(
            [
                JobsModuleNode.FailedJob(now),
                JobsModuleNode.FailedJob(now),
                JobsModuleNode.FailedJob(now, fingerprint: "v1:timeout"),
            ],
            AbortToken
        );

        // when
        var items = await node.Module.GetAttentionAsync(new DashboardAttentionRequest { User = _User }, AbortToken);

        // then
        var declined = items
            .Should()
            .ContainSingle(item => item.GroupKey == "billing.charge:v1:charge-declined")
            .Subject;
        declined.Count.Should().Be(2);
        declined.Title.Should().Be("2 failed runs of billing.charge");
        declined.Severity.Should().Be(DashboardAttentionSeverity.Critical);
        declined.RecommendedCommandId.Should().Be("jobs.requeue");
        declined.RecentCount.Should().Be(2);
        items.Should().ContainSingle(item => item.GroupKey == "billing.charge:v1:timeout");

        var scope = await node.Module.PrepareAsync(
            new DashboardOperationScopeRequest
            {
                CommandId = "jobs.requeue",
                Filter = declined.GroupFilter!.Value,
                CountLimit = 100_000,
                SampleSize = 5,
                User = _User,
                CanReadPayload = true,
            },
            AbortToken
        );
        scope.Count.Should().Be(declined.Count);
    }

    [Fact]
    public async Task should_list_a_function_no_live_node_claims_with_a_link_to_its_function_page()
    {
        // given: this node's job loops are off, so its run filter claims no function
        await using var node = JobsModuleNode.Create(_time);

        // when
        var items = await node.Module.GetAttentionAsync(new DashboardAttentionRequest { User = _User }, AbortToken);

        // then
        var unclaimed = items.Should().ContainSingle(item => item.Id == "unclaimed:billing.charge").Subject;
        unclaimed.Title.Should().Be("No live node runs billing.charge");
        unclaimed
            .Target.Should()
            .Be(
                new ObjectRef
                {
                    Module = "jobs",
                    Kind = "function",
                    Id = "billing.charge",
                }
            );
        unclaimed.RecommendedCommandId.Should().BeNull();
    }

    [Fact]
    public async Task should_report_failed_runs_of_the_last_day_against_the_day_before()
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var now = _time.GetUtcNow();
        var yesterday = JobsModuleNode.FailedJob(now);
        yesterday.ExecutedAt = now.AddHours(-30);
        await node.Store.AddTimeJobsAsync([JobsModuleNode.FailedJob(now), yesterday], AbortToken);

        // when
        var figures = await node.Module.GetOverviewAsync(new DashboardOverviewRequest { User = _User }, AbortToken);

        // then
        figures
            .Select(figure => figure.Id)
            .Should()
            .Equal("jobs.overview.succeeded-share", "jobs.overview.failed", "jobs.overview.late");
        var failed = figures[1];
        failed.Value.Should().Be(1);
        failed.Comparison!.Value.Should().Be(1);
        failed.Comparison.Period.Should().Be(TimeSpan.FromHours(24));
        failed.Comparison.HigherIsBetter.Should().BeFalse();
    }

    [Fact]
    public async Task should_say_the_succeeded_share_has_nothing_to_compare_when_no_run_finished_the_day_before()
    {
        // given: one run failed in the last day, and none finished the day before
        await using var node = JobsModuleNode.Create(_time);
        await node.Store.AddTimeJobsAsync([JobsModuleNode.FailedJob(_time.GetUtcNow())], AbortToken);

        // when
        var figures = await node.Module.GetOverviewAsync(new DashboardOverviewRequest { User = _User }, AbortToken);

        // then
        var share = figures.Single(figure =>
            string.Equals(figure.Id, "jobs.overview.succeeded-share", StringComparison.Ordinal)
        );
        share.Value.Should().Be(0);
        share.Comparison.Should().NotBeNull("every figure carries its comparison");
        share.Comparison!.Value.Should().BeNull();
        share.Comparison.Period.Should().Be(TimeSpan.FromHours(24));
    }

    [Fact]
    public async Task should_draw_one_strip_track_per_function_with_cron_jobs_holding_its_last_hour_and_next_fires()
    {
        // given: an hourly cron job, one of its occurrences failed 30 minutes ago, and one ran two hours ago
        await using var node = JobsModuleNode.Create(_time);
        var now = _time.GetUtcNow().UtcDateTime;
        var cronJob = JobsModuleNode.CronJob();
        await node.Store.InsertCronJobsAsync(
            [cronJob, JobsModuleNode.CronJob(JobsModuleNode.Report, paused: true)],
            AbortToken
        );
        var recent = _Occurrence(cronJob, now.AddMinutes(-30), JobStatus.Failed);
        await node.Store.InsertCronJobOccurrencesAsync(
            [recent, _Occurrence(cronJob, now.AddHours(-2), JobStatus.Succeeded)],
            AbortToken
        );

        // when
        var tracks = await ((IDashboardOverviewSource)node.Module).GetScheduleAsync(
            new DashboardOverviewRequest { User = _User },
            AbortToken
        );

        // then: the past hour's occurrence in its tone, and the active cron job's one fire in the next hour
        var track = tracks.Should().ContainSingle().Subject;
        track.Label.Should().Be(JobsModuleNode.Report);
        track
            .Ticks.Select(tick => (tick.At, tick.Label, tick.Tone))
            .Should()
            .Equal(
                (new DateTimeOffset(now.AddMinutes(-30), TimeSpan.Zero), "failed", "fail"),
                (new DateTimeOffset(now.AddHours(1), TimeSpan.Zero), "next fire", (string?)null)
            );
        track
            .Ticks[0]
            .Target.Should()
            .Be(
                new ObjectRef
                {
                    Module = "jobs",
                    Kind = "run",
                    Id = recent.Id.ToString(),
                }
            );
    }

    private static CronJobOccurrenceEntity<CronJobEntity> _Occurrence(
        CronJobEntity cronJob,
        DateTime executionTime,
        JobStatus status
    ) =>
        new()
        {
            Id = Guid.NewGuid(),
            CronJobId = cronJob.Id,
            Function = cronJob.Function,
            ExecutionTime = executionTime,
            Status = status,
            ExecutedAt = new DateTimeOffset(executionTime.AddSeconds(3), TimeSpan.Zero),
            ExceptionMessage = status is JobStatus.Failed ? "boom" : null,
            CreatedAt = new DateTimeOffset(executionTime.AddMinutes(-1), TimeSpan.Zero),
            UpdatedAt = new DateTimeOffset(executionTime.AddSeconds(3), TimeSpan.Zero),
        };

    [Fact]
    public async Task should_leave_out_the_succeeded_share_when_no_run_finished_in_the_last_day()
    {
        // given: one run succeeded the day before, and none finished since
        await using var node = JobsModuleNode.Create(_time);
        var now = _time.GetUtcNow();
        var yesterday = JobsModuleNode.FailedJob(now);
        yesterday.Status = JobStatus.Succeeded;
        yesterday.ExceptionMessage = null;
        yesterday.FailureFingerprint = null;
        yesterday.ExecutedAt = now.AddHours(-30);
        await node.Store.AddTimeJobsAsync([yesterday, JobsModuleNode.IdleJob(now)], AbortToken);

        // when
        var figures = await node.Module.GetOverviewAsync(new DashboardOverviewRequest { User = _User }, AbortToken);

        // then
        figures.Select(figure => figure.Id).Should().Equal("jobs.overview.failed", "jobs.overview.late");
        figures[0].Value.Should().Be(0);
    }

    [Fact]
    public async Task should_publish_a_run_that_fails_on_this_node_once_with_the_marker_read_back_from_its_row()
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var job = JobsModuleNode.IdleJob(_time.GetUtcNow());
        await node.Store.AddTimeJobsAsync([job], AbortToken);
        var claimed = (await node.Store.AcquireImmediateTimeJobsAsync([job.Id], AbortToken))
            .Should()
            .ContainSingle()
            .Subject;
        var failure = new JobExecutionState
        {
            FunctionName = JobsModuleNode.Charge,
            JobId = job.Id,
            Type = JobType.TimeJob,
            ClaimOwner = claimed.Lease.Holder!,
            ClaimGeneration = claimed.Lease.Generation,
        }
            .SetProperty(x => x.Status, JobStatus.Failed)
            .SetProperty(x => x.ExceptionDetails, "boom");

        // when: the executor's end-state write goes through the job managers, which notify after it returns
        (await node.Services.GetRequiredService<IInternalJobManager>().UpdateTickerAsync(failure, AbortToken))
            .Should()
            .Be(1);
        var change = await node.Published.WaitForAsync(job.Id, AbortToken);
        // The queue publishes in order, so once a change queued after this write is out, any second publish of the
        // run would be out too.
        await _DrainPublisherAsync(node);

        // then
        var stored = await node.Store.GetJobRunAsync(job.Id, AbortToken);
        node.Published.For(job.Id).Should().ContainSingle();
        change.Version.Should().Be(stored!.ChangedAt.Ticks.ToString(CultureInfo.InvariantCulture));
        change.Projection!.Value.GetProperty("status").GetString().Should().Be("Failed");
        change.AffectsAttention.Should().BeTrue();
    }

    [Fact]
    public async Task should_publish_nothing_for_a_batch_add_and_deliver_its_rows_through_the_change_reader()
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var cursor = await node.Module.GetStartCursorAsync(AbortToken);
        var batch = new List<TimeJobEntity>
        {
            JobsModuleNode.IdleJob(_time.GetUtcNow()),
            JobsModuleNode.IdleJob(_time.GetUtcNow()),
        };
        batch.ForEach(job => job.ExecutionTime = _time.GetUtcNow().UtcDateTime.AddHours(1));

        // when
        var added = await node
            .Services.GetRequiredService<ITimeJobManager<TimeJobEntity>>()
            .AddBatchAsync(batch, AbortToken);
        var sentinel = await _DrainPublisherAsync(node);
        var read = await node.Module.ReadChangesAsync(cursor, AbortToken);

        // then
        var sentinelId = sentinel.ToString();
        node.Published.Changes.Should()
            .OnlyContain(
                change => string.Equals(change.Target.Id, sentinelId, StringComparison.Ordinal),
                "a batch add names no row"
            );
        var ids = added.Select(job => job.Id.ToString()).ToArray();
        var batchChanges = read
            .Changes.Where(change => !string.Equals(change.Target.Id, sentinelId, StringComparison.Ordinal))
            .ToList();
        batchChanges.Select(change => change.Target.Id).Should().BeEquivalentTo(ids);
        foreach (var change in batchChanges)
        {
            var stored = await node.Store.GetJobRunAsync(Guid.Parse(change.Target.Id), AbortToken);
            change.Target.Kind.Should().Be("run");
            change.Version.Should().Be(stored!.ChangedAt.Ticks.ToString(CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public async Task should_report_more_changes_waiting_only_while_a_read_returns_a_full_page()
    {
        // given: more changed rows than one page holds
        await using var node = JobsModuleNode.Create(_time);
        var options = node.Services.GetRequiredService<IOptions<JobsDashboardOptions>>().Value;
        var cursor = await node.Module.GetStartCursorAsync(AbortToken);
        var jobs = Enumerable
            .Range(0, options.ChangePageSize + 1)
            .Select(_ => JobsModuleNode.IdleJob(_time.GetUtcNow()))
            .ToList();
        jobs.ForEach(job => job.ExecutionTime = _time.GetUtcNow().UtcDateTime.AddHours(1));
        await node.Services.GetRequiredService<ITimeJobManager<TimeJobEntity>>().AddBatchAsync(jobs, AbortToken);

        // when
        var full = await node.Module.ReadChangesAsync(cursor, AbortToken);
        var rest = await node.Module.ReadChangesAsync(full.Cursor, AbortToken);

        // then
        full.Changes.Should().HaveCount(options.ChangePageSize);
        full.HasMore.Should().BeTrue();
        rest.Changes.Count.Should().BeLessThan(options.ChangePageSize);
        rest.HasMore.Should().BeFalse();
    }

    [Fact]
    public async Task should_count_every_run_status_with_one_capped_store_count_each()
    {
        // given: the store reports Failed past the cap, and one run waits Idle
        var counted = new List<JobRunQuery>();
        await using var node = JobsModuleNode.Create(_time, backend: inner =>
            InterceptedJobsDashboardBackend.Wrap(inner, (method, args, proceed) =>
            {
                if (
                    !string.Equals(method, nameof(IJobsDashboardReader.CountRunsAsync), StringComparison.Ordinal)
                    || args[0] is not JobRunQuery query
                )
                {
                    return proceed();
                }

                counted.Add(query);

                return query.Statuses is { Count: 1 } statuses && statuses.Contains(JobStatus.Failed)
                    ? Task.FromResult(new JobRunCount(JobRunCount.DefaultCap, Capped: true))
                    : proceed();
            })
        );
        await node.Store.AddTimeJobsAsync([JobsModuleNode.IdleJob(_time.GetUtcNow())], AbortToken);

        // when
        var counts = await node.Module.GetCountsAsync(new DashboardCountsRequest { User = _User }, AbortToken);

        // then
        counts
            .Keys.Should()
            .BeEquivalentTo(
                "Idle",
                "Queued",
                "InProgress",
                "Succeeded",
                "DueDone",
                "Failed",
                "Cancelled",
                "Skipped",
                "WorkflowsCompensationFailed"
            );
        counts["Failed"].Should().Be(new DashboardCount { Count = JobRunCount.DefaultCap, Capped = true });
        counts["Idle"].Should().Be(new DashboardCount { Count = 1, Capped = false });
        counts["Succeeded"].Should().Be(new DashboardCount { Count = 0, Capped = false });
        counts["WorkflowsCompensationFailed"].Should().Be(new DashboardCount { Count = 0, Capped = false });
        counted.Select(query => query.Statuses?.Count).Should().HaveCount(8).And.OnlyContain(count => count == 1);
    }

    [Fact]
    public async Task should_trace_a_run_and_its_chain_child_with_the_child_caused_by_the_run()
    {
        // given: a chain scheduled through the manager, which stamps the child's causation itself
        await using var node = JobsModuleNode.Create(_time);
        var child = JobsModuleNode.IdleJob(_time.GetUtcNow());
        child.ExecutionTime = null;
        var parent = JobsModuleNode.IdleJob(_time.GetUtcNow());
        parent.ExecutionTime = _time.GetUtcNow().UtcDateTime.AddHours(1);
        parent.CorrelationId = "ord-7";
        parent.Children = [child];
        var added = await node
            .Services.GetRequiredService<ITimeJobManager<TimeJobEntity>>()
            .AddAsync(parent, AbortToken);

        // when
        var answer = await node.Module.GetTraceAsync(
            new DashboardTraceRequest { CorrelationId = "ord-7", User = _User },
            AbortToken
        );

        // then
        var parentId = added.Id.ToString();
        var childId = added.Children.Single().Id.ToString();
        answer.Items.Select(item => item.StorageId).Should().Equal(parentId, childId);
        var root = answer.Items[0];
        root.Target.Should()
            .Be(
                new ObjectRef
                {
                    Module = "jobs",
                    Kind = "run",
                    Id = parentId,
                }
            );
        root.Key.Should().Be(new DashboardTraceKey { Kind = DashboardTraceKeyKind.Run, Value = parentId });
        root.Causation.Should().BeNull();
        root.Title.Should().Be(JobsModuleNode.Charge);
        root.CorrelationId.Should().Be("ord-7");
        answer
            .Items[1]
            .Causation.Should()
            .Be(new DashboardTraceKey { Kind = DashboardTraceKeyKind.Run, Value = parentId });
        // The waiting child has no due time yet, so it carries none instead of the store's year-9999 sort sentinel.
        answer.Items[1].At.Should().BeNull();
        answer.Items[1].TimestampKind.Should().Be(DashboardTraceTimestampKind.Due);
        answer.Limited.Should().BeFalse();
    }

    [Fact]
    public async Task should_relate_a_fan_out_step_to_every_branch_of_its_group_with_each_state()
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var fanOut = JobsModuleNode.IdleJob(_time.GetUtcNow());
        fanOut.Status = JobStatus.Succeeded;
        var first = JobsModuleNode.IdleJob(_time.GetUtcNow());
        first.ParentId = fanOut.Id;
        first.Status = JobStatus.Failed;
        var second = JobsModuleNode.IdleJob(_time.GetUtcNow());
        second.ParentId = fanOut.Id;
        await node.Store.AddTimeJobsAsync([fanOut, first, second], AbortToken);

        // when
        var groups = await node.Module.GetRelatedAsync(
            new DashboardRelatedRequest
            {
                Target = new ObjectRef
                {
                    Module = "jobs",
                    Kind = "run",
                    Id = fanOut.Id.ToString(),
                },
                User = _User,
            },
            AbortToken
        );

        // then
        var chain = groups.Should().ContainSingle(group => group.Id == "jobs.chain").Subject;
        chain
            .Items.Select(static item => (item.Target.Id, item.Status))
            .Should()
            .BeEquivalentTo([(first.Id.ToString(), "Failed"), (second.Id.ToString(), "Idle")]);
    }

    [Fact]
    public async Task should_stamp_an_idle_run_with_its_due_time_and_a_finished_run_with_when_its_window_opened()
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var now = _time.GetUtcNow();
        var idle = JobsModuleNode.IdleJob(now);
        idle.CorrelationId = "ord-7";
        var failed = JobsModuleNode.FailedJob(now);
        failed.CorrelationId = "ord-7";
        await node.Store.AddTimeJobsAsync([idle, failed], AbortToken);

        // when
        var answer = await node.Module.GetTraceAsync(
            new DashboardTraceRequest { CorrelationId = "ord-7", User = _User },
            AbortToken
        );

        // then
        var due = answer.Items.Should().ContainSingle(item => item.StorageId == idle.Id.ToString()).Subject;
        due.TimestampKind.Should().Be(DashboardTraceTimestampKind.Due);
        due.At.Should().Be(now.AddMinutes(-1));
        due.Status.Should().Be("Idle");
        due.StatusRole.Should().Be("sched");
        var ran = answer.Items.Should().ContainSingle(item => item.StorageId == failed.Id.ToString()).Subject;
        ran.TimestampKind.Should().Be(DashboardTraceTimestampKind.Ran);
        // Its window opened at the due time; ExecutedAt (five minutes later) is when it ended.
        ran.At.Should().Be(now.AddMinutes(-10));
        ran.StatusRole.Should().Be("fail");
    }

    [Fact]
    public async Task should_stop_at_the_trace_limit_and_say_more_runs_carry_the_id()
    {
        // given: one run more than the default limit of 500
        await using var node = JobsModuleNode.Create(_time);
        var now = _time.GetUtcNow();
        var jobs = Enumerable
            .Range(0, 501)
            .Select(i =>
            {
                var job = JobsModuleNode.IdleJob(now);
                job.ExecutionTime = now.UtcDateTime.AddSeconds(i);
                job.CorrelationId = "ord-7";
                return job;
            })
            .ToArray();
        await node.Store.AddTimeJobsAsync(jobs, AbortToken);

        // when
        var answer = await node.Module.GetTraceAsync(
            new DashboardTraceRequest { CorrelationId = "ord-7", User = _User },
            AbortToken
        );

        // then: the oldest 500 come back, and the link opens the runs list filtered by the id
        answer.Items.Should().HaveCount(500);
        answer.Items.Select(item => item.StorageId).Should().Equal(jobs.Take(500).Select(job => job.Id.ToString()));
        answer.Limited.Should().BeTrue();
        answer.ListLink!.Path.Should().Be("runs");
        answer.ListLink.State!.Value.GetProperty("correlationId").GetString().Should().Be("ord-7");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10_001)]
    public void should_refuse_a_trace_limit_outside_1_to_10000(int traceLimit)
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessJobs(jobs => jobs.DisableBackgroundServices().AddModule<DashboardTestJobs>());
        services.AddHeadlessDashboard(dashboard =>
            dashboard.WithNoAuth().AddJobs(options => options.TraceLimit = traceLimit)
        );
        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IOptions<JobsDashboardOptions>>().Value;

        // then
        act.Should().Throw<OptionsValidationException>().WithMessage("*TraceLimit must be between 1 and 10000*");
    }

    [Fact]
    public async Task should_dispose_the_change_publisher_twice_without_throwing_after_its_reader_started()
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var publisher = node.Services.GetRequiredService<JobsChangePublisher>();
        await _DrainPublisherAsync(node);
        await publisher.DisposeAsync();

        // when
        var again = async () => await publisher.DisposeAsync();

        // then
        await again.Should().NotThrowAsync();
    }

    /// <summary>
    /// Queues a change for a new sentinel run behind everything this node already queued, and waits until it is
    /// published: every change queued before it has then been published or dropped.
    /// </summary>
    private async Task<Guid> _DrainPublisherAsync(JobsModuleNode node)
    {
        var sentinel = JobsModuleNode.IdleJob(_time.GetUtcNow());
        sentinel.ExecutionTime = _time.GetUtcNow().UtcDateTime.AddDays(1);
        await node.Store.AddTimeJobsAsync([sentinel], AbortToken);
        node.Services.GetRequiredService<JobsChangePublisher>()
            .Enqueue(JobChangeKind.TimeJob, sentinel.Id, affectsAttention: false);
        await node.Published.WaitForAsync(sentinel.Id, AbortToken);

        return sentinel.Id;
    }
}
