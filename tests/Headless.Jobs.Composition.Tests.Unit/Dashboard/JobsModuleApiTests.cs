// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Text;
using Headless.Coordination;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Tests.Dashboard;

/// <summary>
/// The Jobs module's read API over HTTP on a real host: each route answers its view, a bad kind, status, or cursor
/// answers <c>400</c>, the list and fire counts are clamped, and an id that is not a GUID or names nothing answers
/// <c>404</c>.
/// </summary>
public sealed class JobsModuleApiTests : TestBase
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero));
    private readonly RecordingOperatorLog _log = new();

    [Fact]
    public async Task should_list_the_runs_matching_a_status()
    {
        // given
        await using var host = await _StartAsync();
        var failed = JobsModuleNode.FailedJob(_time.GetUtcNow());
        await host.Store.AddTimeJobsAsync([failed, JobsModuleNode.IdleJob(_time.GetUtcNow())], AbortToken);

        // when
        var body = await host.GetAsync("/runs?status=Failed");

        // then
        _Ids(body).Should().Equal(failed.Id);
        body.GetProperty("count").GetInt32().Should().Be(1);
    }

    [Theory]
    [InlineData("/runs?kind=Recurring", "kind", "enum")]
    [InlineData("/runs?status=Exploded", "status", "enum")]
    [InlineData("/runs?after=not-a-cursor", "after", "format")]
    [InlineData("/runs?sort=payload", "sort", "enum")]
    [InlineData("/runs?direction=sideways", "direction", "enum")]
    [InlineData("/series/daily?from=2026-11-01", "to", "required")]
    [InlineData("/series/daily?from=2026-11-02&to=2026-11-01", "to", "minimum")]
    [InlineData("/series/daily?from=2026-01-01&to=2026-12-31", "to", "maximum")]
    [InlineData("/series/daily?from=2026-11-01&to=2026-11-02&zone=Mars/Olympus", "zone", "enum")]
    [InlineData("/series/daily?from=2026-11-01&to=2026-11-02&kind=Recurring", "kind", "enum")]
    [InlineData("/series/daily?from=9999-12-01&to=9999-12-31", "to", "maximum")]
    [InlineData("/series/daily?from=0001-01-01&to=0001-01-02&zone=Pacific/Kiritimati", "from", "minimum")]
    [InlineData("/workflows?status=Succeeded,Failed", "status", "invalid")]
    [InlineData("/workflows?status=1", "status", "invalid")]
    public async Task should_answer_400_naming_the_field_and_rule_for_a_query_it_cannot_read(
        string path,
        string field,
        string rule
    )
    {
        // given
        await using var host = await _StartAsync();

        // when
        using var response = await host.GetRawAsync(path);

        // then
        await _AssertBadRequestAsync(response, field, rule);
    }

    [Fact]
    public async Task should_count_the_runs_on_the_first_page_only()
    {
        // given
        await using var host = await _StartAsync();
        await host.Store.AddTimeJobsAsync(
            [.. Enumerable.Range(0, 3).Select(_ => JobsModuleNode.IdleJob(_time.GetUtcNow()))],
            AbortToken
        );
        var firstPage = await host.GetAsync("/runs?limit=2");

        // when
        var secondPage = await host.GetAsync(
            "/runs?limit=2&after=" + Uri.EscapeDataString(firstPage.GetProperty("nextCursor").GetString()!)
        );

        // then: the list keeps the first page's count, so a later page skips the count read
        firstPage.GetProperty("count").GetInt32().Should().Be(3);
        firstPage.GetProperty("countCapped").GetBoolean().Should().BeFalse();
        secondPage.GetProperty("items").GetArrayLength().Should().Be(1);
        secondPage.TryGetProperty("count", out _).Should().BeFalse();
        secondPage.TryGetProperty("countCapped", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1_000, 200)]
    public async Task should_clamp_the_runs_page_size_between_1_and_200(int limit, int expected)
    {
        // given
        await using var host = await _StartAsync();
        await host.Store.AddTimeJobsAsync(
            [.. Enumerable.Range(0, 201).Select(_ => JobsModuleNode.IdleJob(_time.GetUtcNow()))],
            AbortToken
        );

        // when
        var body = await host.GetAsync("/runs?limit=" + limit.ToString(CultureInfo.InvariantCulture));

        // then
        body.GetProperty("items").GetArrayLength().Should().Be(expected);
        body.GetProperty("count").GetInt32().Should().Be(201);
        body.GetProperty("nextCursor").GetString().Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task should_sort_and_search_the_runs_on_the_server()
    {
        // given
        await using var host = await _StartAsync();
        var now = _time.GetUtcNow();
        var alpha = JobsModuleNode.FailedJob(now, function: "alpha.job");
        var beta = JobsModuleNode.FailedJob(now, function: "beta.job");
        beta.Description = "Refund 50% of the order";
        var gamma = JobsModuleNode.FailedJob(now, function: "gamma.job");
        await host.Store.AddTimeJobsAsync([beta, gamma, alpha], AbortToken);

        // when
        var descending = await host.RunIdsAsync("/runs?sort=function&direction=descending");
        var ascending = await host.RunIdsAsync("/runs?sort=function");
        var searched = await host.RunIdsAsync("/runs?search=" + Uri.EscapeDataString("50% OF"));

        // then
        descending.Should().Equal(gamma.Id, beta.Id, alpha.Id);
        ascending.Should().Equal(alpha.Id, beta.Id, gamma.Id);
        searched.Should().Equal(beta.Id);
    }

    [Fact]
    public async Task should_answer_400_for_a_cursor_sent_with_another_sort_than_it_was_read_with()
    {
        // given
        await using var host = await _StartAsync();
        var now = _time.GetUtcNow();
        await host.Store.AddTimeJobsAsync(
            [JobsModuleNode.FailedJob(now, function: "alpha.job"), JobsModuleNode.FailedJob(now, function: "beta.job")],
            AbortToken
        );
        var first = await host.GetAsync("/runs?sort=function&limit=1");
        var cursor = Uri.EscapeDataString(first.GetProperty("nextCursor").GetString()!);

        // when
        using var sameSort = await host.GetRawAsync("/runs?sort=function&limit=1&after=" + cursor);
        using var otherSort = await host.GetRawAsync("/runs?sort=status&limit=1&after=" + cursor);

        // then
        sameSort.StatusCode.Should().Be(HttpStatusCode.OK);
        await _AssertBadRequestAsync(otherSort, "after", "invalid");
    }

    [Fact]
    public async Task should_serve_a_runs_retry_settings_and_its_progress_time_only_once_it_reports()
    {
        // given
        await using var host = await _StartAsync();
        var now = _time.GetUtcNow();
        var reporting = JobsModuleNode.IdleJob(now);
        var silent = JobsModuleNode.FailedJob(now);
        silent.Retries = 3;
        silent.RetryDelays = [TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60)];
        await host.Store.AddTimeJobsAsync([reporting, silent], AbortToken);
        var claimed = (await host.Store.AcquireImmediateTimeJobsAsync([reporting.Id], AbortToken))
            .Should()
            .ContainSingle()
            .Subject;
        (
            await host.Store.UpdateTimeJobProgressAsync(
                JobsLeaseTables.TimeJob(reporting.Id, claimed.Lease.Generation),
                new JobProgress(40),
                AbortToken
            )
        )
            .Should()
            .BeTrue();

        // when
        var reported = await host.RunAsync(reporting.Id);
        var neverReported = await host.RunAsync(silent.Id);

        // then
        reported.TryGetProperty("progressUpdatedAt", out var progressAt).Should().BeTrue();
        progressAt.GetDateTimeOffset().Should().Be(now);
        neverReported.TryGetProperty("progressUpdatedAt", out _).Should().BeFalse();
        neverReported.GetProperty("retries").GetInt32().Should().Be(3);
        neverReported
            .GetProperty("retryDelaySeconds")
            .EnumerateArray()
            .Select(static delay => delay.GetDouble())
            .Should()
            .Equal(0.5, 30, 60);
    }

    [Fact]
    public async Task should_answer_a_run_and_its_attempts()
    {
        // given
        await using var host = await _StartAsync();
        var job = JobsModuleNode.FailedJob(_time.GetUtcNow());
        await host.Store.AddTimeJobsAsync([job], AbortToken);

        // when
        var detail = await host.GetAsync("/runs/" + job.Id);
        var attempts = await host.GetAsync("/runs/" + job.Id + "/attempts");

        // then
        detail.GetProperty("run").GetProperty("id").GetGuid().Should().Be(job.Id);
        detail.GetProperty("run").GetProperty("status").GetString().Should().Be("Failed");
        attempts.GetProperty("items").ValueKind.Should().Be(JsonValueKind.Array);
    }

    [Fact]
    public async Task should_answer_a_join_with_its_policy_and_each_branch_of_its_group()
    {
        // given: a succeeded fan-out step whose two branches feed one join
        await using var host = await _StartAsync();
        var fanOut = JobsModuleNode.IdleJob(_time.GetUtcNow());
        fanOut.Status = JobStatus.Succeeded;
        var join = JobsModuleNode.IdleJob(_time.GetUtcNow());
        join.ParentId = fanOut.Id;
        join.JoinPolicy = JoinPolicy.AllSucceeded;
        var done = JobsModuleNode.IdleJob(_time.GetUtcNow());
        done.ParentId = fanOut.Id;
        done.JoinId = join.Id;
        done.Status = JobStatus.Succeeded;
        var waiting = JobsModuleNode.IdleJob(_time.GetUtcNow());
        waiting.ParentId = fanOut.Id;
        waiting.JoinId = join.Id;
        await host.Store.AddTimeJobsAsync([fanOut, join, done, waiting], AbortToken);

        // when
        var joinDetail = await host.GetAsync("/runs/" + join.Id);
        var branchDetail = await host.GetAsync("/runs/" + waiting.Id);

        // then
        joinDetail.GetProperty("run").GetProperty("joinPolicy").GetString().Should().Be("AllSucceeded");
        joinDetail
            .GetProperty("branches")
            .EnumerateArray()
            .Select(static branch => (branch.GetProperty("id").GetGuid(), branch.GetProperty("status").GetString()))
            .Should()
            .BeEquivalentTo([(done.Id, "Succeeded"), (waiting.Id, "Idle")]);
        branchDetail.GetProperty("run").GetProperty("joinId").GetGuid().Should().Be(join.Id);
        (branchDetail.TryGetProperty("branches", out var branches) && branches.ValueKind != JsonValueKind.Null)
            .Should()
            .BeFalse();
    }

    [Theory]
    [InlineData("/runs/not-a-guid")]
    [InlineData("/runs/00000000-0000-0000-0000-00000000abcd")]
    [InlineData("/runs/not-a-guid/attempts")]
    [InlineData("/runs/00000000-0000-0000-0000-00000000abcd/attempts")]
    [InlineData("/cron-jobs/not-a-guid")]
    [InlineData("/cron-jobs/00000000-0000-0000-0000-00000000abcd")]
    public async Task should_answer_404_for_an_id_that_is_not_a_guid_or_names_nothing(string path)
    {
        // given
        await using var host = await _StartAsync();

        // when
        using var response = await host.GetRawAsync(path);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task should_list_cron_jobs_and_answer_one_with_its_next_fires()
    {
        // given
        await using var host = await _StartAsync();
        var cronJob = JobsModuleNode.CronJob();
        await host.Store.InsertCronJobsAsync([cronJob], AbortToken);

        // when
        var list = await host.GetAsync("/cron-jobs");
        var page = await host.GetAsync("/cron-jobs/" + cronJob.Id);
        var one = await host.GetAsync("/cron-jobs/" + cronJob.Id + "?fires=3");

        // then
        _Ids(list).Should().Equal(cronJob.Id);
        page.GetProperty("expression").GetString().Should().Be("0 0 * * * *");
        page.GetProperty("nextFires").GetArrayLength().Should().Be(5);
        one.GetProperty("expression").GetString().Should().Be("0 0 * * * *");
        one.GetProperty("nextFires").GetArrayLength().Should().Be(3);
    }

    [Fact]
    public async Task should_list_each_active_cron_jobs_next_fires_when_the_list_asks_for_them()
    {
        // given
        await using var host = await _StartAsync();
        var active = JobsModuleNode.CronJob();
        var paused = JobsModuleNode.CronJob(paused: true);
        await host.Store.InsertCronJobsAsync([active, paused], AbortToken);

        // when
        var list = await host.GetAsync("/cron-jobs?fires=4");

        // then: a paused cron job fires nothing, so it lists no fires
        list.GetProperty("items")
            .EnumerateArray()
            .ToDictionary(
                static item => item.GetProperty("id").GetGuid(),
                static item => item.GetProperty("nextFires").GetArrayLength()
            )
            .Should()
            .BeEquivalentTo(new Dictionary<Guid, int> { [active.Id] = 4, [paused.Id] = 0 });
    }

    [Fact]
    public async Task should_serve_a_cron_jobs_last_run_with_its_id_status_and_end_time_when_it_ran()
    {
        // given: the latest started occurrence of each, the paused one's included, with a later one still waiting
        await using var host = await _StartAsync();
        var now = _time.GetUtcNow();
        var active = JobsModuleNode.CronJob();
        var paused = JobsModuleNode.CronJob(paused: true);
        await host.Store.InsertCronJobsAsync([active, paused], AbortToken);
        var earlier = _Occurrence(active, JobStatus.Failed, now.AddMinutes(-90), now.AddMinutes(-89));
        var latest = _Occurrence(active, JobStatus.Succeeded, now.AddMinutes(-30), now.AddMinutes(-29));
        var waiting = _Occurrence(active, JobStatus.Idle, now.AddMinutes(30), executedAt: null);
        var beforePause = _Occurrence(paused, JobStatus.Failed, now.AddHours(-5), now.AddHours(-4));
        await host.Store.InsertCronJobOccurrencesAsync([earlier, latest, waiting, beforePause], AbortToken);

        // when
        var list = await host.GetAsync("/cron-jobs");
        var one = await host.GetAsync("/cron-jobs/" + active.Id);

        // then
        var lastRuns = list.GetProperty("items")
            .EnumerateArray()
            .ToDictionary(
                static item => item.GetProperty("id").GetGuid(),
                static item => item.GetProperty("lastRun").Clone()
            );
        lastRuns.Keys.Should().BeEquivalentTo([active.Id, paused.Id]);
        _AssertLastRun(lastRuns[active.Id], latest.Id, "Succeeded", now.AddMinutes(-29));
        _AssertLastRun(lastRuns[paused.Id], beforePause.Id, "Failed", now.AddHours(-4));
        _AssertLastRun(one.GetProperty("lastRun"), latest.Id, "Succeeded", now.AddMinutes(-29));
    }

    [Fact]
    public async Task should_omit_the_last_run_when_a_cron_job_never_ran()
    {
        // given: one cron job with no occurrence, one whose only occurrence still waits
        await using var host = await _StartAsync();
        var now = _time.GetUtcNow();
        var fresh = JobsModuleNode.CronJob();
        var due = JobsModuleNode.CronJob();
        await host.Store.InsertCronJobsAsync([fresh, due], AbortToken);
        await host.Store.InsertCronJobOccurrencesAsync(
            [_Occurrence(due, JobStatus.Idle, now.AddMinutes(-1), executedAt: null)],
            AbortToken
        );

        // when
        var list = await host.GetAsync("/cron-jobs");
        var one = await host.GetAsync("/cron-jobs/" + fresh.Id);

        // then
        list.GetProperty("items").EnumerateArray().Select(_HasLastRun).Should().Equal(false, false);
        _HasLastRun(one).Should().BeFalse();
    }

    [Fact]
    public async Task should_read_every_last_run_in_one_store_call_when_it_lists_several_cron_jobs()
    {
        // given
        var lastRunReads = 0;
        await using var host = await _StartAsync(
            configure: _InterceptReader(nameof(IJobsDashboardReader.GetCronJobLastRunsAsync), proceed =>
            {
                Interlocked.Increment(ref lastRunReads);
                return proceed();
            })
        );
        var now = _time.GetUtcNow();
        CronJobEntity[] cronJobs = [JobsModuleNode.CronJob(), JobsModuleNode.CronJob(), JobsModuleNode.CronJob()];
        await host.Store.InsertCronJobsAsync(cronJobs, AbortToken);
        await host.Store.InsertCronJobOccurrencesAsync(
            [
                .. cronJobs.Select(cronJob =>
                    _Occurrence(cronJob, JobStatus.Succeeded, now.AddMinutes(-30), now.AddMinutes(-29))
                ),
            ],
            AbortToken
        );

        // when
        var list = await host.GetAsync("/cron-jobs");

        // then
        list.GetProperty("items").EnumerateArray().Select(_HasLastRun).Should().Equal(true, true, true);
        Volatile.Read(ref lastRunReads).Should().Be(1);
    }

    [Fact]
    public async Task should_answer_400_for_a_preview_with_no_expression_and_clamp_its_fires_to_50()
    {
        // given
        await using var host = await _StartAsync();

        // when
        using var missing = await host.GetRawAsync("/cron-preview");
        var clamped = await host.GetAsync(
            "/cron-preview?expression=" + Uri.EscapeDataString("0 * * * * *") + "&count=500"
        );
        var invalid = await host.GetAsync(
            "/cron-preview?expression=" + Uri.EscapeDataString("not a cron expression"),
            "an invalid draft is an answer, shown inline, not an error"
        );

        // then
        await _AssertBadRequestAsync(missing, "expression", "required");
        clamped.GetProperty("nextFires").GetArrayLength().Should().Be(50);
        invalid.GetProperty("validationMessage").GetString().Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task should_answer_the_schedule_policies_and_preview_under_one()
    {
        // given
        await using var host = await _StartAsync();
        var scheduler = host.App.Services.GetRequiredService<IJobScheduler>();
        await scheduler.UpsertSchedulePolicyAsync(
            new SchedulePolicyBuilder("office").AllowWeekdays(DayOfWeek.Monday).Build(),
            AbortToken
        );
        var expression = Uri.EscapeDataString("0 0 0 * * *");

        // when
        var list = await host.GetAsync("/schedule-policies");
        var one = await host.GetAsync("/schedule-policies/office");
        var preview = await host.GetAsync($"/cron-preview?expression={expression}&schedulePolicy=office");
        using var missing = await host.GetRawAsync("/schedule-policies/nowhere");
        using var missingPreview = await host.GetRawAsync(
            $"/cron-preview?expression={expression}&schedulePolicy=nowhere"
        );

        // then
        list.GetProperty("items").EnumerateArray().Should().ContainSingle();
        one.GetProperty("name").GetString().Should().Be("office");
        preview.GetProperty("skipped").GetArrayLength().Should().BePositive();
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        missingPreview.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task should_list_the_registered_functions_and_the_live_nodes()
    {
        // given
        await using var host = await _StartAsync();

        // when
        var functions = await host.GetAsync("/functions");
        var nodes = await host.GetAsync("/nodes");

        // then
        functions
            .GetProperty("items")
            .EnumerateArray()
            .Select(static item => item.GetProperty("name").GetString())
            .Should()
            .BeEquivalentTo(JobsModuleNode.Charge, JobsModuleNode.Report);
        nodes.GetProperty("items").ValueKind.Should().Be(JsonValueKind.Array);
    }

    [Fact]
    public async Task should_list_the_runs_of_one_correlation_id_from_a_search_body_and_ignore_one_in_the_url()
    {
        // given
        await using var host = await _StartAsync();
        var now = _time.GetUtcNow();
        var traced = JobsModuleNode.FailedJob(now);
        traced.CorrelationId = "ord-7";
        var tracedIdle = JobsModuleNode.IdleJob(now);
        tracedIdle.CorrelationId = "ord-7";
        var other = JobsModuleNode.FailedJob(now);
        other.CorrelationId = "ORD-7";
        await host.Store.AddTimeJobsAsync([traced, tracedIdle, other], AbortToken);

        // when
        var body = await host.PostAsync("/runs/search", new { correlationId = "ord-7", status = new[] { "Failed" } });
        var unfiltered = await host.RunIdsAsync("/runs?correlationId=ord-7");

        // then: the body filters exactly, with the list's other filters; the URL parameter filters nothing
        _Ids(body).Should().Equal(traced.Id);
        body.GetProperty("count").GetInt32().Should().Be(1);
        unfiltered.Should().BeEquivalentTo([traced.Id, tracedIdle.Id, other.Id]);
    }

    [Fact]
    public async Task should_answer_400_for_a_runs_search_without_an_id_with_one_over_200_characters_or_not_json()
    {
        // given
        await using var host = await _StartAsync();

        // when
        using var missing = await host.PostRawAsync("/runs/search", new { status = new[] { "Failed" } });
        using var tooLong = await host.PostRawAsync("/runs/search", new { correlationId = new string('c', 201) });
        using var notJson = await host.PostRawAsync(
            "/runs/search",
            new StringContent("correlationId=ord-7", Encoding.UTF8, "application/json")
        );

        // then
        await _AssertBadRequestAsync(missing, "correlationId", "required");
        await _AssertBadRequestAsync(tooLong, "correlationId", "invalid");
        await _AssertBadRequestAsync(notJson, "body", "json");
    }

    [Fact]
    public async Task should_record_a_correlation_scoped_operation_in_the_operator_log_with_the_id_redacted()
    {
        // given
        await using var host = await _StartAsync(role: "ops");
        var failed = JobsModuleNode.FailedJob(_time.GetUtcNow());
        failed.CorrelationId = "ord-7";
        await host.Store.AddTimeJobsAsync([failed], AbortToken);

        // when
        var confirm = await host.PostAsync(
            "/jobs.requeue/confirm",
            new
            {
                filter = new { correlationId = "ord-7", statuses = new[] { "Failed" } },
                reason = "card service back",
            },
            commands: true
        );

        // then: the scope still counts the run, and the log keeps the filter without the id
        confirm.GetProperty("count").GetInt32().Should().Be(1);
        var entry = _log.Entries.Should().ContainSingle().Subject;
        entry.Scope.Should().NotBeNull();
        entry.Scope.Should().NotContain("ord-7");
        using var scopeDocument = JsonDocument.Parse(entry.Scope!);
        scopeDocument.RootElement.GetProperty("correlationId").GetString().Should().Be("(redacted)");
    }

    [Fact]
    public async Task should_serve_one_bucket_per_cairo_day_with_the_23_hour_spring_forward_day_included()
    {
        // given: Cairo moves from +02:00 to +03:00 at 22:00Z on 23 April 2026, so 24 April has no midnight.
        await using var host = await _StartAsync();
        await host.Store.AddTimeJobsAsync(
            [
                _Scheduled(JobStatus.Succeeded, new DateTimeOffset(2026, 4, 23, 21, 30, 0, TimeSpan.Zero)),
                _Scheduled(JobStatus.Failed, new DateTimeOffset(2026, 4, 23, 22, 0, 0, TimeSpan.Zero)),
                _Scheduled(JobStatus.Succeeded, new DateTimeOffset(2026, 4, 24, 20, 59, 0, TimeSpan.Zero)),
            ],
            AbortToken
        );

        // when
        var body = await host.SeriesAsync("from=2026-04-23&to=2026-04-25&zone=Africa/Cairo");

        // then
        var days = body.GetProperty("days").EnumerateArray().ToArray();
        days.Select(static day => day.GetProperty("date").GetString())
            .Should()
            .Equal("2026-04-23", "2026-04-24", "2026-04-25");
        days.Select(static day => day.GetProperty("start").GetDateTimeOffset())
            .Should()
            .Equal(
                new DateTimeOffset(2026, 4, 22, 22, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2026, 4, 23, 22, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2026, 4, 24, 21, 0, 0, TimeSpan.Zero)
            );
        (days[1].GetProperty("end").GetDateTimeOffset() - days[1].GetProperty("start").GetDateTimeOffset())
            .Should()
            .Be(TimeSpan.FromHours(23));
        _Count(days[0], JobStatus.Succeeded).Should().Be(1);
        _Count(days[1], JobStatus.Failed).Should().Be(1);
        _Count(days[1], JobStatus.Succeeded).Should().Be(1);
        _Count(days[2], JobStatus.Succeeded).Should().Be(0);
        body.GetProperty("zone").GetString().Should().Be("Africa/Cairo");
        body.GetProperty("exact").GetBoolean().Should().BeTrue();
        body.GetProperty("asOf").GetDateTimeOffset().Should().Be(_time.GetUtcNow());
    }

    [Fact]
    public async Task should_serve_the_25_hour_fall_back_day_as_one_cairo_bucket()
    {
        // given: Cairo moves from +03:00 back to +02:00 at 21:00Z on 29 October 2026.
        await using var host = await _StartAsync();
        await host.Store.AddTimeJobsAsync(
            [_Scheduled(JobStatus.Succeeded, new DateTimeOffset(2026, 10, 29, 21, 30, 0, TimeSpan.Zero))],
            AbortToken
        );

        // when
        var body = await host.SeriesAsync("from=2026-10-29&to=2026-10-30&zone=Africa/Cairo");

        // then
        var days = body.GetProperty("days").EnumerateArray().ToArray();
        days.Should().HaveCount(2);
        days[0]
            .GetProperty("start")
            .GetDateTimeOffset()
            .Should()
            .Be(new DateTimeOffset(2026, 10, 28, 21, 0, 0, TimeSpan.Zero));
        (days[0].GetProperty("end").GetDateTimeOffset() - days[0].GetProperty("start").GetDateTimeOffset())
            .Should()
            .Be(TimeSpan.FromHours(25));
        _Count(days[0], JobStatus.Succeeded).Should().Be(1, "23:30 local on the repeated hour is still 29 October");
        _Count(days[1], JobStatus.Succeeded).Should().Be(0);
    }

    [Fact]
    public async Task should_count_scheduled_idle_and_queued_time_jobs_on_future_days()
    {
        // given
        await using var host = await _StartAsync();
        var tomorrow = new DateTimeOffset(_time.GetUtcNow().UtcDateTime.Date, TimeSpan.Zero).AddDays(1);
        await host.Store.AddTimeJobsAsync(
            [
                _Scheduled(JobStatus.Idle, tomorrow.AddHours(9)),
                _Scheduled(JobStatus.Queued, tomorrow.AddHours(10)),
                _Scheduled(JobStatus.Idle, tomorrow.AddDays(1).AddHours(1)),
            ],
            AbortToken
        );

        // when
        var body = await host.SeriesAsync("from=2026-11-05&to=2026-11-07&zone=UTC&kind=TimeJob");

        // then
        var days = body.GetProperty("days").EnumerateArray().ToArray();
        _Count(days[0], JobStatus.Idle).Should().Be(0);
        _Count(days[1], JobStatus.Idle).Should().Be(1);
        _Count(days[1], JobStatus.Queued).Should().Be(1);
        _Count(days[2], JobStatus.Idle).Should().Be(1);
    }

    [Fact]
    public async Task should_serve_a_day_the_store_could_not_read_as_null_and_the_series_as_inexact()
    {
        // given
        await using var host = await _StartAsync(
            configure: _InterceptReader(nameof(IJobsDashboardReader.CountRunsByBucketAsync), proceed =>
                _WithFirstBucketUnread((Task<IReadOnlyList<JobRunBucket>>)proceed()!)
            )
        );

        // when
        var body = await host.SeriesAsync("from=2026-11-01&to=2026-11-02&zone=UTC");

        // then
        var days = body.GetProperty("days").EnumerateArray().ToArray();
        days[0].GetProperty("counts").ValueKind.Should().Be(JsonValueKind.Null);
        days[1].GetProperty("counts").EnumerateObject().Should().OnlyContain(status => status.Value.GetInt32() == 0);
        days[1].GetProperty("counts").EnumerateObject().Should().HaveCount(Enum.GetValues<JobStatus>().Length);
        body.GetProperty("exact").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task should_mark_the_serving_node_local_with_its_running_count_and_leave_a_peer_without_an_exception()
    {
        // given
        var local = NodeIdentity.Parse("node-a@1");
        var peer = NodeIdentity.Parse("node-b@4");
        var beat = new DateTimeOffset(2026, 11, 5, 11, 59, 30, TimeSpan.Zero);
        var membership = Substitute.For<INodeMembership>();
        membership.Identity.Returns(local);
        membership.ClusterName.Returns("prod");
        membership
            .GetLivenessSnapshotAsync(AbortToken)
            .ReturnsForAnyArgs(
                new ValueTask<IReadOnlyList<NodeLivenessSnapshot>>([
                    new NodeLivenessSnapshot(
                        local,
                        NodeLivenessState.Alive,
                        null,
                        new Dictionary<string, string>(),
                        beat
                    ),
                    new NodeLivenessSnapshot(
                        peer,
                        NodeLivenessState.Alive,
                        null,
                        new Dictionary<string, string> { ["headless.jobs.max-concurrency"] = "16" },
                        beat.AddSeconds(-5)
                    ),
                ])
            );
        await using var host = await _StartAsync(configure: services => services.AddSingleton(membership));
        await host.Store.AddTimeJobsAsync(
            [
                _Running(NodeOwnerTag.Format("prod", peer)),
                _Running(NodeOwnerTag.Format("prod", peer)),
                _Running(NodeOwnerTag.Format("prod", local)),
            ],
            AbortToken
        );
        host.App.Services.GetRequiredService<IJobsNotificationHubSender>().UpdateHostException("Store unreachable");

        // when
        var nodes = await host.NodesAsync();

        // then
        var serving = nodes.Single(static node =>
            string.Equals(node.GetProperty("identity").GetString(), "node-a@1", StringComparison.Ordinal)
        );
        var other = nodes.Single(static node =>
            string.Equals(node.GetProperty("identity").GetString(), "node-b@4", StringComparison.Ordinal)
        );
        serving.GetProperty("isLocal").GetBoolean().Should().BeTrue();
        serving.GetProperty("running").GetInt32().Should().Be(1);
        serving.GetProperty("maxConcurrency").GetInt32().Should().Be(Environment.ProcessorCount);
        serving.GetProperty("lastHeartbeatAt").GetDateTimeOffset().Should().Be(beat);
        serving.GetProperty("lastHostException").GetString().Should().Be("Store unreachable");
        serving.GetProperty("lastHostExceptionAt").GetDateTimeOffset().Should().Be(_time.GetUtcNow());
        other.GetProperty("isLocal").GetBoolean().Should().BeFalse();
        other.GetProperty("running").GetInt32().Should().Be(2);
        other.GetProperty("runningCapped").GetBoolean().Should().BeFalse();
        other.GetProperty("maxConcurrency").GetInt32().Should().Be(16);
        other
            .TryGetProperty("lastHostException", out _)
            .Should()
            .BeFalse("a peer's exception is known only on that node");
    }

    [Fact]
    public async Task should_report_no_host_exception_on_a_freshly_started_host()
    {
        // given: the exception lives in the reporting process, so a new host starts without one.
        await using (var before = await JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken))
        {
            before.Services.GetRequiredService<IJobsNotificationHubSender>().UpdateHostException("boom");
        }

        await using var host = await _StartAsync();

        // when
        var nodes = await host.NodesAsync();

        // then
        var node = nodes.Should().ContainSingle().Subject;
        node.GetProperty("isLocal").GetBoolean().Should().BeTrue();
        node.GetProperty("running").GetInt32().Should().Be(0);
        node.TryGetProperty("lastHostException", out _).Should().BeFalse();
        node.TryGetProperty("lastHeartbeatAt", out _).Should().BeFalse("a host without membership has no heartbeat");
    }

    [Fact]
    public async Task should_list_unmatched_signal_replies_newest_first_clamping_limit_and_omitting_payloads()
    {
        await using var host = await _StartAsync();
        var scheduler = host.App.Services.GetRequiredService<IJobScheduler>();
        var signalKey = new JobSignalKey<string>("orders.payment.captured", "v1");

        await scheduler.SignalAsync(signalKey, "order-1", "secret-payload-1", AbortToken);
        _time.Advance(TimeSpan.FromSeconds(5));
        // Tied ReceivedAt across distinct occurrences verifies canonical key tie-breaking across pages.
        await scheduler.SignalAsync(signalKey, "order-2b", "secret-payload-2b", AbortToken);
        await scheduler.SignalAsync(signalKey, "order-2a", "secret-payload-2a", AbortToken);

        var body = await host.GetAsync("/signals/unmatched?limit=10");
        var items = body.GetProperty("items").EnumerateArray().ToArray();
        items.Should().HaveCount(3);
        items[0].GetProperty("occurrence").GetString().Should().Be("order-2a");
        items[1].GetProperty("occurrence").GetString().Should().Be("order-2b");
        items[2].GetProperty("occurrence").GetString().Should().Be("order-1");
        items[0].GetProperty("signalName").GetString().Should().Be("orders.payment.captured");
        items[0].GetProperty("version").GetString().Should().Be("v1");
        var opaqueId = items[0].GetProperty("id").GetString()!;
        opaqueId.Should().HaveLength(32).And.MatchRegex("^[0-9a-f]{32}$");
        opaqueId.Should().NotContain("order-2a").And.NotContain("orders.payment");
        body.TryGetProperty("snapshotAt", out _).Should().BeTrue();
        body.TryGetProperty("nextCursor", out _).Should().BeFalse();
        body.GetRawText().Should().NotContain("secret-payload");

        // Keyset paging walks through tied timestamps down to the oldest reply.
        var page1 = await host.GetAsync("/signals/unmatched?limit=1");
        page1.GetProperty("items").GetArrayLength().Should().Be(1);
        page1.GetProperty("items")[0].GetProperty("occurrence").GetString().Should().Be("order-2a");
        var cursor1 = page1.GetProperty("nextCursor").GetString()!;
        cursor1.Should().NotBeNullOrWhiteSpace();

        var page2 = await host.GetAsync($"/signals/unmatched?limit=1&after={Uri.EscapeDataString(cursor1)}");
        page2.GetProperty("items").GetArrayLength().Should().Be(1);
        page2.GetProperty("items")[0].GetProperty("occurrence").GetString().Should().Be("order-2b");
        var cursor2 = page2.GetProperty("nextCursor").GetString()!;

        var page3 = await host.GetAsync($"/signals/unmatched?limit=1&after={Uri.EscapeDataString(cursor2)}");
        page3.GetProperty("items").GetArrayLength().Should().Be(1);
        page3.GetProperty("items")[0].GetProperty("occurrence").GetString().Should().Be("order-1");
        page3.TryGetProperty("nextCursor", out _).Should().BeFalse();

        using var badCursorResponse = await host.GetRawAsync("/signals/unmatched?after=!!!not-base64!!!");
        await _AssertBadRequestAsync(badCursorResponse, "after", "invalid");
    }

    [Fact]
    public async Task should_hide_payload_and_expose_wait_fields_for_workflow_wait_runs()
    {
        await using var host = await _StartAsync();
        var now = _time.GetUtcNow();
        var rootId = Guid.NewGuid();
        var waitId = Guid.NewGuid();
        await host.Store.AddWorkflowAsync(
            new JobWorkflowInstanceEntity
            {
                Id = rootId,
                Name = "api-wait-test",
                RootFunction = JobsModuleNode.Charge,
                Status = JobWorkflowStatus.Running,
            },
            new TimeJobEntity
            {
                Id = rootId,
                WorkflowId = rootId,
                Function = JobsModuleNode.Charge,
                Status = JobStatus.Idle,
                ScheduledAt = now,
                CreatedAt = now,
                UpdatedAt = now,
                Children =
                [
                    new TimeJobEntity
                    {
                        Id = waitId,
                        WorkflowId = rootId,
                        ParentId = rootId,
                        Function = JobContract.WorkflowWaitFunction,
                        RunCondition = RunCondition.OnSuccess,
                        Status = JobStatus.Idle,
                        SignalName = "orders.payment.captured",
                        SignalVersion = "v1",
                        SignalOccurrence = "order-42",
                        WaitTimeoutTicks = TimeSpan.FromMinutes(10).Ticks,
                        Request = "{\"secret\":true}"u8.ToArray(),
                        CreatedAt = now,
                        UpdatedAt = now,
                    },
                ],
            },
            new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                WorkflowId = rootId,
                Function = JobContract.WorkflowCompletionFunction,
                Status = JobStatus.Idle,
            },
            [],
            deadlineDuration: null,
            seeder: null,
            AbortToken
        );

        var claimedRoot = (await host.Store.AcquireImmediateTimeJobsAsync([rootId], AbortToken)).Single();
        await JobsSignalScenarios.SettleSucceededAsync(host.Store, claimedRoot, _time, AbortToken);

        var run = await host.RunAsync(waitId);
        run.GetProperty("signalName").GetString().Should().Be("orders.payment.captured");
        run.GetProperty("signalOccurrence").GetString().Should().Be("order-42");
        run.GetProperty("waitOutcome").GetString().Should().Be("Armed");
        var armedAt = run.GetProperty("waitArmedAt").GetDateTimeOffset();
        run.GetProperty("waitDueAt").GetDateTimeOffset().Should().Be(armedAt.AddMinutes(10));

        // Positive control: the payload endpoint is mapped for ordinary runs (200/404 only when absent),
        // while workflow waits always refuse payload access with 404.
        using var rootPayloadResponse = await host.GetRawAsync($"/runs/{rootId}/payload");
        rootPayloadResponse.StatusCode.Should().NotBe(HttpStatusCode.MethodNotAllowed);

        using var payloadResponse = await host.GetRawAsync($"/runs/{waitId}/payload");
        payloadResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private async Task<ApiHost> _StartAsync(string role = "viewer", Action<IServiceCollection>? configure = null)
    {
        var app = await JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken, configure: configure);
        HttpClient? client = null;
        try
        {
            client = JobsDashboardHttpHost.Client(app);
            var cookie = await JobsDashboardHttpHost.SignInAsync(client, role, AbortToken);

            return new ApiHost(app, client, cookie);
        }
        catch
        {
            client?.Dispose();
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static Action<IServiceCollection> _InterceptReader(
        string methodName,
        Func<Func<object?>, object?> onMatch
    ) =>
        services =>
            InterceptedJobsDashboardBackend.Replace(services, inner =>
                InterceptedJobsDashboardBackend.Wrap(inner, (method, _, proceed) =>
                    string.Equals(method, methodName, StringComparison.Ordinal) ? onMatch(proceed) : proceed()
                )
            );

    private static async Task _AssertBadRequestAsync(HttpResponseMessage response, string field, string rule)
    {
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JobsDashboardHttpHost.RulesAsync(response, AbortToken))
            .Should()
            .Equal(new Dictionary<string, string>(StringComparer.Ordinal) { [field] = rule });
    }

    private static void _AssertLastRun(JsonElement lastRun, Guid id, string status, DateTimeOffset executedAt)
    {
        lastRun.GetProperty("id").GetGuid().Should().Be(id);
        lastRun.GetProperty("status").GetString().Should().Be(status);
        lastRun.GetProperty("executedAt").GetDateTimeOffset().Should().Be(executedAt);
    }

    private static List<Guid> _Ids(JsonElement body) =>
        [.. body.GetProperty("items").EnumerateArray().Select(static item => item.GetProperty("id").GetGuid())];

    private static bool _HasLastRun(JsonElement cronJob) => cronJob.TryGetProperty("lastRun", out _);

    private static int _Count(JsonElement day, JobStatus status) =>
        day.GetProperty("counts").GetProperty(status.ToString()).GetInt32();

    private static async Task<IReadOnlyList<JobRunBucket>> _WithFirstBucketUnread(
        Task<IReadOnlyList<JobRunBucket>> read
    )
    {
        var buckets = await read;

        return [buckets[0] with { Counts = null }, .. buckets.Skip(1)];
    }

    private static CronJobOccurrenceEntity _Occurrence(
        CronJobEntity cronJob,
        JobStatus status,
        DateTimeOffset scheduledAt,
        DateTimeOffset? executedAt
    ) =>
        new()
        {
            Id = Guid.NewGuid(),
            CronJobId = cronJob.Id,
            Function = cronJob.Function,
            Status = status,
            ScheduledAt = scheduledAt,
            ExecutedAt = executedAt,
            ExceptionMessage = status == JobStatus.Failed ? "boom" : null,
            CreatedAt = scheduledAt.AddMinutes(-1),
            UpdatedAt = executedAt ?? scheduledAt.AddMinutes(-1),
        };

    private TimeJobEntity _Scheduled(JobStatus status, DateTimeOffset scheduledAt)
    {
        var finished = status is JobStatus.Succeeded or JobStatus.Failed;

        return new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = JobsModuleNode.Charge,
            Status = status,
            ScheduledAt = scheduledAt,
            ExecutedAt = finished ? scheduledAt : null,
            ExceptionMessage = status == JobStatus.Failed ? "boom" : null,
            CreatedAt = _time.GetUtcNow().AddDays(-300),
            UpdatedAt = _time.GetUtcNow().AddDays(-300),
        };
    }

    private TimeJobEntity _Running(string owner)
    {
        var job = _Scheduled(JobStatus.InProgress, _time.GetUtcNow().AddMinutes(-1));
        job.Lease = TestLeases.Held(owner, _time.GetUtcNow().AddMinutes(5));

        return job;
    }

    private sealed class ApiHost(WebApplication app, HttpClient client, string cookie) : IAsyncDisposable
    {
        public WebApplication App { get; } = app;

        public IJobPersistenceProvider Store => App.Services.GetRequiredService<IJobPersistenceProvider>();

        public Task<HttpResponseMessage> GetRawAsync(string path) =>
            JobsDashboardHttpHost.GetAsync(client, JobsDashboardHttpHost.Api + path, cookie, AbortToken);

        public async Task<JsonElement> GetAsync(string path, string because = "")
        {
            using var response = await GetRawAsync(path);
            response.StatusCode.Should().Be(HttpStatusCode.OK, because);

            return await JobsDashboardHttpHost.ReadAsync(response, AbortToken);
        }

        public Task<HttpResponseMessage> PostRawAsync(string path, object body, bool commands = false) =>
            JobsDashboardHttpHost.PostAsync(
                client,
                (commands ? JobsDashboardHttpHost.Commands : JobsDashboardHttpHost.Api) + path,
                body,
                cookie,
                AbortToken
            );

        public Task<HttpResponseMessage> PostRawAsync(string path, HttpContent content) =>
            JobsDashboardHttpHost.PostAsync(client, JobsDashboardHttpHost.Api + path, content, cookie, AbortToken);

        public async Task<JsonElement> PostAsync(string path, object body, bool commands = false)
        {
            using var response = await PostRawAsync(path, body, commands);
            response.StatusCode.Should().Be(HttpStatusCode.OK);

            return await JobsDashboardHttpHost.ReadAsync(response, AbortToken);
        }

        public async Task<List<Guid>> RunIdsAsync(string path) => _Ids(await GetAsync(path));

        public async Task<JsonElement> RunAsync(Guid id) => (await GetAsync("/runs/" + id)).GetProperty("run").Clone();

        public Task<JsonElement> SeriesAsync(string query) => GetAsync("/series/daily?" + query);

        public async Task<JsonElement[]> NodesAsync() =>
            [.. (await GetAsync("/nodes")).GetProperty("items").EnumerateArray()];

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await App.DisposeAsync().ConfigureAwait(false);
        }
    }
}
