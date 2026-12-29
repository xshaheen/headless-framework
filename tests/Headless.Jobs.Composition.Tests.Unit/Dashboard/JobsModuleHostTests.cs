// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Text;
using System.Text.Json;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Tests.Dashboard;

/// <summary>
/// The Jobs module registered with <c>AddJobs()</c> on a real host: the shell's command endpoints enforce the operate
/// policy before the module runs, a refused call answers <c>409</c> with the module's reason, the create endpoints
/// need operate, and a host without Headless Jobs fails to start naming the missing call.
/// </summary>
public sealed class JobsModuleHostTests : TestBase
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero));
    private readonly RecordingOperatorLog _log = new();

    [Fact]
    public async Task should_answer_the_jobs_sidebar_counts_for_every_run_status_in_one_request()
    {
        // given
        await using var app = await JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken);
        var store = app.Services.GetRequiredService<IJobPersistenceProvider>();
        await store.AddTimeJobsAsync(
            [JobsModuleNode.FailedJob(_time.GetUtcNow()), JobsModuleNode.FailedJob(_time.GetUtcNow())],
            AbortToken
        );
        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "viewer", AbortToken);

        // when
        using var response = await JobsDashboardHttpHost.GetAsync(
            client,
            "/headless/api/counts?product=jobs",
            cookie,
            AbortToken
        );

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(AbortToken));
        var counts = body.RootElement.GetProperty("counts");
        counts
            .EnumerateObject()
            .Select(property => property.Name)
            .Should()
            .BeEquivalentTo([.. Enum.GetNames<JobStatus>(), "WorkflowsCompensationFailed"]);
        counts.GetProperty("Failed").GetProperty("count").GetInt64().Should().Be(2);
        counts.GetProperty("Failed").GetProperty("capped").GetBoolean().Should().BeFalse();
        counts.GetProperty("Queued").GetProperty("count").GetInt64().Should().Be(0);
    }

    [Fact]
    public async Task should_answer_403_and_log_nothing_when_a_viewer_posts_requeue()
    {
        // given
        await using var app = await JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken);
        var store = app.Services.GetRequiredService<IJobPersistenceProvider>();
        var job = JobsModuleNode.FailedJob(_time.GetUtcNow());
        await store.AddTimeJobsAsync([job], AbortToken);
        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "viewer", AbortToken);

        // when
        using var response = await JobsDashboardHttpHost.PostAsync(
            client,
            JobsDashboardHttpHost.Commands + "/jobs.requeue",
            new
            {
                ids = new[] { job.Id.ToString() },
                reason = "retry",
                confirmed = true,
            },
            cookie,
            AbortToken
        );

        // then
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        _log.Entries.Should().BeEmpty();
        (await store.GetJobRunAsync(job.Id, AbortToken))!.Status.Should().Be(JobStatus.Failed);
    }

    [Fact]
    public async Task should_answer_409_with_resume_first_when_run_now_is_posted_on_a_paused_cron_job()
    {
        // given
        await using var app = await JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken);
        var store = app.Services.GetRequiredService<IJobPersistenceProvider>();
        var cronJob = JobsModuleNode.CronJob(paused: true);
        await store.InsertCronJobsAsync([cronJob], AbortToken);
        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var response = await JobsDashboardHttpHost.PostAsync(
            client,
            JobsDashboardHttpHost.Commands + "/jobs.run-now",
            new { ids = new[] { cronJob.Id.ToString() } },
            cookie,
            AbortToken
        );

        // then
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await JobsDashboardHttpHost.ReadAsync(response, AbortToken))
            .GetProperty("detail")
            .GetString()
            .Should()
            .Be("Paused — resume first");
        _log.Entries.Should().BeEmpty("a refused command writes no operator-log entry");
    }

    [Theory]
    [InlineData("jobs.requeue")]
    [InlineData("jobs.cancel")]
    [InlineData("jobs.delete")]
    public async Task should_refuse_an_operation_confirm_naming_the_filter_fields_it_does_not_know(string command)
    {
        // given: a failed run of each function, and a filter in the words of the runs list's query string
        await using var app = await JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken);
        var store = app.Services.GetRequiredService<IJobPersistenceProvider>();
        await store.AddTimeJobsAsync(
            [
                JobsModuleNode.FailedJob(_time.GetUtcNow()),
                JobsModuleNode.FailedJob(_time.GetUtcNow(), JobsModuleNode.Report),
            ],
            AbortToken
        );
        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var refused = await JobsDashboardHttpHost.PostAsync(
            client,
            $"{JobsDashboardHttpHost.Commands}/{command}/confirm",
            new { filter = new { function = JobsModuleNode.Charge, status = "Failed" }, reason = "provider is back" },
            cookie,
            AbortToken
        );

        // then: ignoring them would put the runs of every function in scope
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JobsDashboardHttpHost.RulesAsync(refused, AbortToken))
            .Should()
            .Equal(new Dictionary<string, string>(StringComparer.Ordinal) { ["filter"] = "invalid" });
        (await JobsDashboardHttpHost.ReadAsync(refused, AbortToken))
            .GetProperty("errors")
            .GetProperty("filter")[0]
            .GetString()
            .Should()
            .Be("The filter does not take these fields: 'function', 'status'.");
        _log.Entries.Should().BeEmpty();
    }

    [Theory]
    [InlineData(
        """{"filter":{"status":"Failed","status":"Cancelled"},"reason":"provider is back"}""",
        "body",
        "json",
        "The request body must be a JSON object that names each field once."
    )]
    [InlineData(
        """{"filter":{"statuses":["Failed"],"statuses":["Cancelled"]},"reason":"provider is back"}""",
        "body",
        "json",
        "The request body must be a JSON object that names each field once."
    )]
    [InlineData(
        """{"filter":{"statuses":["Failed"]},"filter":{"statuses":["Cancelled"]},"reason":"provider is back"}""",
        "body",
        "json",
        "The request body must be a JSON object that names each field once."
    )]
    [InlineData("""{"filter":null,"reason":"provider is back"}""", "filter", "required", null)]
    [InlineData("""{"filter":"Failed","reason":"provider is back"}""", "filter", "invalid", null)]
    public async Task should_refuse_an_operation_confirm_with_repeated_null_or_non_object_filter_before_counting(
        string json,
        string field,
        string rule,
        string? expectedMessage
    )
    {
        // given: a reader spy so a refused filter never asks the runner for a scope
        var reader = Substitute.For<IJobsDashboardReader>();
        reader
            .CountOperationScopeAsync(Arg.Any<JobOperationScope>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new JobRunCount(0, Capped: false));
        reader
            .ReadOperationScopeAsync(
                Arg.Any<JobOperationScope>(),
                Arg.Any<JobOperationCursor?>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new JobOperationChunk { Targets = [] });
        await using var app = await JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken, configure: services =>
            services.Replace(ServiceDescriptor.Singleton(reader))
        );
        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var refused = await JobsDashboardHttpHost.PostAsync(
            client,
            $"{JobsDashboardHttpHost.Commands}/jobs.delete/confirm",
            content,
            cookie,
            AbortToken
        );

        // then
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await JobsDashboardHttpHost.ReadAsync(refused, AbortToken);
        problem.GetProperty("rules").GetProperty(field).GetString().Should().Be(rule);

        if (expectedMessage is not null)
        {
            problem.GetProperty("errors").GetProperty(field)[0].GetString().Should().Be(expectedMessage);
        }

        _log.Entries.Should().BeEmpty();
        await reader.DidNotReceiveWithAnyArgs().GetLatestChangeMarkerAsync(CancellationToken.None);
        await reader.DidNotReceiveWithAnyArgs().CountOperationScopeAsync(default!, default, CancellationToken.None);
    }

    [Fact]
    public async Task should_refuse_a_duplicate_whose_start_time_sits_beside_the_ids_and_create_no_run()
    {
        // given: the start time is an argument of Duplicate, sent here one level too high
        await using var app = await JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken);
        var store = app.Services.GetRequiredService<IJobPersistenceProvider>();
        var job = JobsModuleNode.FailedJob(_time.GetUtcNow());
        await store.AddTimeJobsAsync([job], AbortToken);
        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var refused = await JobsDashboardHttpHost.PostAsync(
            client,
            JobsDashboardHttpHost.Commands + "/jobs.duplicate",
            new
            {
                ids = new[] { job.Id.ToString() },
                reason = "replay later",
                confirmed = true,
                scheduledAt = "2026-11-06T13:00:00Z",
            },
            cookie,
            AbortToken
        );

        // then: without its time the copy would start at once
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JobsDashboardHttpHost.RulesAsync(refused, AbortToken))
            .Should()
            .Equal(new Dictionary<string, string>(StringComparer.Ordinal) { ["scheduledAt"] = "invalid" });
        (await store.GetTimeJobsAsync(static _ => true, AbortToken))
            .Should()
            .ContainSingle()
            .Which.Id.Should()
            .Be(job.Id);
        _log.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task should_create_a_time_job_for_an_operator_and_refuse_a_viewer()
    {
        // given
        await using var app = await JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken);
        using var client = JobsDashboardHttpHost.Client(app);
        var viewer = await JobsDashboardHttpHost.SignInAsync(client, "viewer", AbortToken);
        var operatorCookie = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);
        var body = new { function = JobsModuleNode.Charge, description = "from the dashboard" };

        // when
        using var refused = await JobsDashboardHttpHost.PostAsync(
            client,
            JobsDashboardHttpHost.Api + "/time-jobs",
            body,
            viewer,
            AbortToken
        );
        using var created = await JobsDashboardHttpHost.PostAsync(
            client,
            JobsDashboardHttpHost.Api + "/time-jobs",
            body,
            operatorCookie,
            AbortToken
        );

        // then
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await JobsDashboardHttpHost.ReadAsync(created, AbortToken)).GetProperty("id").GetGuid();
        var store = app.Services.GetRequiredService<IJobPersistenceProvider>();
        (await store.GetJobRunAsync(id, AbortToken))!.Description.Should().Be("from the dashboard");
    }

    [Fact]
    public async Task should_create_a_time_job_with_the_retries_and_delays_the_operator_chose()
    {
        // given
        await using var app = await JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken);
        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var created = await JobsDashboardHttpHost.PostAsync(
            client,
            JobsDashboardHttpHost.Api + "/time-jobs",
            new
            {
                function = JobsModuleNode.Charge,
                retries = 2,
                retryDelaySeconds = new[] { 0.5, 30 },
            },
            cookie,
            AbortToken
        );

        // then
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await JobsDashboardHttpHost.ReadAsync(created, AbortToken)).GetProperty("id").GetGuid();
        var store = app.Services.GetRequiredService<IJobPersistenceProvider>();
        var job = await store.GetTimeJobByIdAsync(id, AbortToken);
        job!.Retries.Should().Be(2);
        job.RetryDelays.Should().Equal(TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task should_create_a_cron_job_with_the_retries_and_delays_the_operator_chose()
    {
        // given
        await using var app = await JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken);
        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var created = await JobsDashboardHttpHost.PostAsync(
            client,
            JobsDashboardHttpHost.Api + "/cron-jobs",
            new
            {
                function = JobsModuleNode.Report,
                expression = "0 0 * * * *",
                retries = 3,
                retryDelaySeconds = new[] { 0.5, 30, 60 },
            },
            cookie,
            AbortToken
        );

        // then
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await JobsDashboardHttpHost.ReadAsync(created, AbortToken)).GetProperty("id").GetGuid();
        var store = app.Services.GetRequiredService<IJobPersistenceProvider>();
        var cronJob = await store.GetCronJobByIdAsync(id, AbortToken);
        cronJob!.Retries.Should().Be(3);
        cronJob
            .RetryDelays.Should()
            .Equal(TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task should_refuse_a_time_job_for_an_unknown_function_with_the_reason_alone()
    {
        // given
        await using var app = await JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken);
        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var refused = await JobsDashboardHttpHost.PostAsync(
            client,
            JobsDashboardHttpHost.Api + "/time-jobs",
            new { function = "no.such" },
            cookie,
            AbortToken
        );

        // then: the operator reads the reason, not the parameter name .NET appends for a developer
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JobsDashboardHttpHost.ReadAsync(refused, AbortToken))
            .GetProperty("detail")
            .GetString()
            .Should()
            .Be("No function named 'no.such' is registered.");
        (await JobsDashboardHttpHost.RulesAsync(refused, AbortToken))
            .Should()
            .Equal(new Dictionary<string, string>(StringComparer.Ordinal) { ["function"] = "enum" });
    }

    [Fact]
    public async Task should_refuse_a_time_job_body_naming_each_field_with_the_rule_it_broke()
    {
        // given
        await using var app = await JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken);
        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var refused = await JobsDashboardHttpHost.PostAsync(
            client,
            JobsDashboardHttpHost.Api + "/time-jobs",
            new
            {
                function = "",
                retries = 101,
                retryDelaySeconds = new[] { 30, -1, 1e300 },
            },
            cookie,
            AbortToken
        );

        // then
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JobsDashboardHttpHost.RulesAsync(refused, AbortToken))
            .Should()
            .Equal(
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["function"] = "required",
                    ["retries"] = "maximum",
                    ["retryDelaySeconds[1]"] = "minimum",
                    ["retryDelaySeconds[2]"] = "maximum",
                }
            );
    }

    [Fact]
    public async Task should_name_a_chain_step_without_a_function_by_its_path()
    {
        // given
        await using var app = await JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken);
        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var refused = await JobsDashboardHttpHost.PostAsync(
            client,
            JobsDashboardHttpHost.Api + "/time-jobs",
            new { function = JobsModuleNode.Charge, children = new[] { new { description = "no function" } } },
            cookie,
            AbortToken
        );

        // then
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JobsDashboardHttpHost.RulesAsync(refused, AbortToken))
            .Should()
            .Equal(new Dictionary<string, string>(StringComparer.Ordinal) { ["children[0].function"] = "required" });
    }

    [Fact]
    public async Task should_name_an_unknown_function_in_a_chain_step_by_its_path()
    {
        // given
        await using var app = await JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken);
        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var refused = await JobsDashboardHttpHost.PostAsync(
            client,
            JobsDashboardHttpHost.Api + "/time-jobs",
            new { function = JobsModuleNode.Charge, children = new[] { new { function = "no.such" } } },
            cookie,
            AbortToken
        );

        // then
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JobsDashboardHttpHost.RulesAsync(refused, AbortToken))
            .Should()
            .Equal(new Dictionary<string, string>(StringComparer.Ordinal) { ["children[0].function"] = "enum" });
    }

    [Fact]
    public async Task should_create_a_chain_from_every_field_the_create_form_sends()
    {
        // given: this host's functions take no arguments, so request is sent empty
        await using var app = await JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken);
        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var created = await JobsDashboardHttpHost.PostAsync(
            client,
            JobsDashboardHttpHost.Api + "/time-jobs",
            new
            {
                function = JobsModuleNode.Charge,
                request = (object?)null,
                scheduledAt = "2030-03-10T09:30",
                timeZoneId = "America/New_York",
                description = "monthly charge",
                retries = 1,
                retryDelaySeconds = new[] { 30 },
                children = new[]
                {
                    new
                    {
                        function = JobsModuleNode.Report,
                        request = (object?)null,
                        runCondition = "OnFailure",
                    },
                },
            },
            cookie,
            AbortToken
        );

        // then: New York is four hours behind UTC once its clocks moved that night
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await JobsDashboardHttpHost.ReadAsync(created, AbortToken)).GetProperty("id").GetGuid();
        var store = app.Services.GetRequiredService<IJobPersistenceProvider>();
        var job = await store.GetTimeJobByIdAsync(id, AbortToken);
        job!.ScheduledAt.Should().Be(new DateTimeOffset(2030, 3, 10, 13, 30, 0, TimeSpan.Zero));
        var step = job.Children.Should().ContainSingle().Subject;
        step.Function.Should().Be(JobsModuleNode.Report);
        step.RunCondition.Should().Be(RunCondition.OnFailure);
    }

    [Fact]
    public async Task should_refuse_a_time_job_field_it_does_not_know_and_store_nothing()
    {
        // given: a misspelled time would otherwise read as no time, and the job would run at once
        await using var app = await JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken);
        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var refused = await JobsDashboardHttpHost.PostAsync(
            client,
            JobsDashboardHttpHost.Api + "/time-jobs",
            new { function = JobsModuleNode.Charge, executionTime = "2030-01-01T00:00:00Z" },
            cookie,
            AbortToken
        );

        // then
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JobsDashboardHttpHost.RulesAsync(refused, AbortToken))
            .Should()
            .Equal(new Dictionary<string, string>(StringComparer.Ordinal) { ["executionTime"] = "invalid" });
        var store = app.Services.GetRequiredService<IJobPersistenceProvider>();
        (await store.GetTimeJobsAsync(static _ => true, AbortToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_refuse_a_field_it_does_not_know_in_a_chain_step_naming_that_step()
    {
        // given
        await using var app = await JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken);
        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var refused = await JobsDashboardHttpHost.PostAsync(
            client,
            JobsDashboardHttpHost.Api + "/time-jobs",
            new
            {
                function = JobsModuleNode.Charge,
                children = new object[]
                {
                    new
                    {
                        function = JobsModuleNode.Charge,
                        children = new object[]
                        {
                            new { function = JobsModuleNode.Charge },
                            new { function = JobsModuleNode.Charge, executionTime = "2030-01-01T00:00:00Z" },
                        },
                    },
                    new { function = JobsModuleNode.Charge, executionTime = (string?)null },
                },
            },
            cookie,
            AbortToken
        );

        // then
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JobsDashboardHttpHost.RulesAsync(refused, AbortToken))
            .Should()
            .Equal(
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["children[0].children[1].executionTime"] = "invalid",
                    ["children[1].executionTime"] = "invalid",
                }
            );
        var store = app.Services.GetRequiredService<IJobPersistenceProvider>();
        (await store.GetTimeJobsAsync(static _ => true, AbortToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_refuse_a_cron_job_field_it_does_not_know_and_store_nothing()
    {
        // given
        await using var app = await JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken);
        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);
        var store = app.Services.GetRequiredService<IJobPersistenceProvider>();
        var stored = (await store.GetCronJobsAsync(static _ => true, AbortToken)).Length;

        // when
        using var refused = await JobsDashboardHttpHost.PostAsync(
            client,
            JobsDashboardHttpHost.Api + "/cron-jobs",
            new
            {
                function = JobsModuleNode.Report,
                expression = "0 0 * * * *",
                timeZone = "Africa/Cairo",
            },
            cookie,
            AbortToken
        );

        // then
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JobsDashboardHttpHost.RulesAsync(refused, AbortToken))
            .Should()
            .Equal(new Dictionary<string, string>(StringComparer.Ordinal) { ["timeZone"] = "invalid" });
        (await store.GetCronJobsAsync(static _ => true, AbortToken)).Should().HaveCount(stored);
    }

    [Fact]
    public async Task should_refuse_a_chain_step_time_a_daylight_saving_gap_skips_naming_that_step()
    {
        // given: New York's clocks jump from 02:00 to 03:00 on 10 March 2030, so 02:30 never happens there
        await using var app = await JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken);
        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var refused = await JobsDashboardHttpHost.PostAsync(
            client,
            JobsDashboardHttpHost.Api + "/time-jobs",
            new
            {
                function = JobsModuleNode.Charge,
                scheduledAt = "2030-03-10T01:30:00",
                timeZoneId = "America/New_York",
                children = new[] { new { function = JobsModuleNode.Charge, scheduledAt = "2030-03-10T02:30:00" } },
            },
            cookie,
            AbortToken
        );

        // then: the refusal names the skipped time, not the request the conversion would otherwise have blamed
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JobsDashboardHttpHost.RulesAsync(refused, AbortToken))
            .Should()
            .Equal(new Dictionary<string, string>(StringComparer.Ordinal) { ["children[0].scheduledAt"] = "invalid" });
        (await JobsDashboardHttpHost.ReadAsync(refused, AbortToken))
            .GetProperty("detail")
            .GetString()
            .Should()
            .Be(
                "2030-03-10 02:30 does not exist in America/New_York: the clocks skip it for daylight saving. Choose a time outside the gap."
            );
    }

    [Fact]
    public async Task should_read_the_time_of_each_chain_step_in_its_own_zone_else_in_its_parents()
    {
        // given
        await using var app = await JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken);
        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        // when: New York is five hours behind UTC in January, Tokyo nine ahead
        using var created = await JobsDashboardHttpHost.PostAsync(
            client,
            JobsDashboardHttpHost.Api + "/time-jobs",
            new
            {
                function = JobsModuleNode.Charge,
                scheduledAt = "2030-01-10T09:00",
                timeZoneId = "America/New_York",
                children = new object[]
                {
                    new
                    {
                        function = JobsModuleNode.Report,
                        scheduledAt = "2030-01-11T09:00",
                        timeZoneId = "Asia/Tokyo",
                        description = "names Tokyo",
                        children = new[]
                        {
                            new
                            {
                                function = JobsModuleNode.Report,
                                scheduledAt = "2030-01-11T10:00",
                                description = "inherits Tokyo",
                            },
                        },
                    },
                    new
                    {
                        function = JobsModuleNode.Report,
                        scheduledAt = "2030-01-10T10:00",
                        description = "inherits New York",
                    },
                },
            },
            cookie,
            AbortToken
        );

        // then
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await JobsDashboardHttpHost.ReadAsync(created, AbortToken)).GetProperty("id").GetGuid();
        var store = app.Services.GetRequiredService<IJobPersistenceProvider>();
        var root = (await store.GetTimeJobByIdAsync(id, AbortToken))!;
        root.ScheduledAt.Should().Be(new DateTimeOffset(2030, 1, 10, 14, 0, 0, TimeSpan.Zero));
        var steps = root.Children.ToDictionary(step => step.Description!, StringComparer.Ordinal);
        steps.Keys.Should().BeEquivalentTo("names Tokyo", "inherits New York");
        steps["names Tokyo"].ScheduledAt.Should().Be(new DateTimeOffset(2030, 1, 11, 0, 0, 0, TimeSpan.Zero));
        steps["names Tokyo"]
            .Children.Should()
            .ContainSingle()
            .Which.ScheduledAt.Should()
            .Be(new DateTimeOffset(2030, 1, 11, 1, 0, 0, TimeSpan.Zero));
        steps["inherits New York"].ScheduledAt.Should().Be(new DateTimeOffset(2030, 1, 10, 15, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task should_refuse_an_unknown_zone_and_a_time_its_own_zone_skips_naming_each_chain_step()
    {
        // given: Berlin's clocks jump from 02:00 to 03:00 on 31 March 2030; New York's moved three weeks before
        await using var app = await JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken);
        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var refused = await JobsDashboardHttpHost.PostAsync(
            client,
            JobsDashboardHttpHost.Api + "/time-jobs",
            new
            {
                function = JobsModuleNode.Charge,
                timeZoneId = "America/New_York",
                children = new object[]
                {
                    new
                    {
                        function = JobsModuleNode.Report,
                        scheduledAt = "2030-03-10T02:30",
                        timeZoneId = "Mars/Olympus",
                        children = new[] { new { function = JobsModuleNode.Report, scheduledAt = "2030-03-10T02:30" } },
                    },
                    new
                    {
                        function = JobsModuleNode.Report,
                        scheduledAt = "2030-03-31T02:30",
                        timeZoneId = "Europe/Berlin",
                    },
                },
            },
            cookie,
            AbortToken
        );

        // then: no time under the unknown zone is judged, because the zone it would be read in is not known
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JobsDashboardHttpHost.RulesAsync(refused, AbortToken))
            .Should()
            .Equal(
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["children[0].timeZoneId"] = "enum",
                    ["children[1].scheduledAt"] = "invalid",
                }
            );
        (await JobsDashboardHttpHost.ReadAsync(refused, AbortToken))
            .GetProperty("errors")
            .GetProperty("children[1].scheduledAt")[0]
            .GetString()
            .Should()
            .StartWith("2030-03-31 02:30 does not exist in Europe/Berlin");
        var store = app.Services.GetRequiredService<IJobPersistenceProvider>();
        (await store.GetTimeJobsAsync(static _ => true, AbortToken)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("/time-jobs")]
    [InlineData("/cron-jobs")]
    public async Task should_refuse_a_create_body_that_is_not_json_as_the_body_breaking_the_json_rule(string route)
    {
        // given
        await using var app = await JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken);
        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        using var malformed = new StringContent("{ not json", Encoding.UTF8, "application/json");

        // when
        using var refused = await JobsDashboardHttpHost.PostAsync(
            client,
            JobsDashboardHttpHost.Api + route,
            malformed,
            cookie,
            AbortToken
        );

        // then: the same rule the shell's commands and a peer node name a malformed body by
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JobsDashboardHttpHost.RulesAsync(refused, AbortToken))
            .Should()
            .Equal(new Dictionary<string, string>(StringComparer.Ordinal) { ["body"] = "json" });
    }

    [Theory]
    [InlineData("""{ "function": "report.build" }""", "expression", "required")]
    [InlineData("""{ "function": "report.build", "expression": "not cron" }""", "expression", "format")]
    [InlineData(
        """{ "function": "report.build", "expression": "0 0 * * * *", "timeZoneId": "Mars/Olympus" }""",
        "timeZoneId",
        "enum"
    )]
    [InlineData("""{ "expression": "0 0 * * * *", "retries": -1 }""", "function", "required")]
    public async Task should_refuse_a_cron_job_body_naming_the_field_and_rule(string json, string field, string rule)
    {
        // given
        await using var app = await JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken);
        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var refused = await JobsDashboardHttpHost.PostAsync(
            client,
            JobsDashboardHttpHost.Api + "/cron-jobs",
            JsonElement.Parse(json),
            cookie,
            AbortToken
        );

        // then
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JobsDashboardHttpHost.RulesAsync(refused, AbortToken))
            .Should()
            .ContainKey(field)
            .WhoseValue.Should()
            .Be(rule);
    }

    [Theory]
    [InlineData("/time-jobs", """{ "function": "billing.charge" }""")]
    [InlineData("/cron-jobs", """{ "function": "report.build", "expression": "0 0 * * * *" }""")]
    public async Task should_refuse_create_with_400_on_body_when_schedule_middleware_throws_job_validation_exception(
        string route,
        string json
    )
    {
        // given: a schedule middleware that rejects creation with JobValidationException
        await using var app = await JobsDashboardHttpHost.StartAsync(
            _time,
            _log,
            AbortToken,
            addJobs: false,
            configure: services =>
            {
                services.AddSingleton<RefusingScheduleMiddleware>();
                services.AddHeadlessJobs(jobs =>
                    jobs.DisableBackgroundServices()
                        .AddModule<DashboardTestJobs>()
                        .Tune(JobsModuleNode.Charge, tune => tune.UseScheduleMiddleware<RefusingScheduleMiddleware>())
                        .Tune(JobsModuleNode.Report, tune => tune.UseScheduleMiddleware<RefusingScheduleMiddleware>())
                );
            }
        );
        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var refused = await JobsDashboardHttpHost.PostAsync(
            client,
            JobsDashboardHttpHost.Api + route,
            JsonElement.Parse(json),
            cookie,
            AbortToken
        );

        // then
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JobsDashboardHttpHost.RulesAsync(refused, AbortToken))
            .Should()
            .Equal(new Dictionary<string, string>(StringComparer.Ordinal) { ["body"] = "invalid" });
        (await JobsDashboardHttpHost.ReadAsync(refused, AbortToken))
            .GetProperty("detail")
            .GetString()
            .Should()
            .Be("Schedule refused by host policy.");
    }

    [Theory]
    [InlineData("/time-jobs", """{ "function": "billing.charge" }""")]
    [InlineData("/cron-jobs", """{ "function": "report.build", "expression": "0 0 * * * *" }""")]
    public async Task should_not_turn_an_unexpected_writer_argument_exception_into_400(string route, string json)
    {
        // given: a writer throwing an ArgumentException whose ParamName is neither 'function' nor 'json'
        var writer = Substitute.For<IJobsDashboardWriter>();
        writer
            .AddTimeJobAsync(Arg.Any<JobsDashboardTimeJobDraft>(), Arg.Any<CancellationToken>())
            .Returns<Task<Guid>>(_ => _ThrowUnexpectedStoreArgument("storeKey"));
        writer
            .AddCronJobAsync(Arg.Any<JobsDashboardCronJobDraft>(), Arg.Any<CancellationToken>())
            .Returns<Task<Guid>>(_ => _ThrowUnexpectedStoreArgument("storeKey"));

        await using var app = await JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken, configure: services =>
            services.Replace(ServiceDescriptor.Scoped<IJobsDashboardWriter>(_ => writer))
        );
        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        // when
        var act = async () =>
        {
            using var response = await JobsDashboardHttpHost.PostAsync(
                client,
                JobsDashboardHttpHost.Api + route,
                JsonElement.Parse(json),
                cookie,
                AbortToken
            );
        };

        // then: the unexpected store failure is not misreported as a 400 validation error
        (await act.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("storeKey");
    }

    private static Task<Guid> _ThrowUnexpectedStoreArgument(string storeKey) =>
        throw new ArgumentException("Unexpected store parameter failure.", nameof(storeKey));

    [Theory]
    [InlineData("0001-01-01T00:00:00", "Asia/Tokyo")]
    [InlineData("9999-12-31T23:59:59", "America/New_York")]
    public async Task should_refuse_a_time_job_whose_wall_clock_scheduled_at_overflows_utc_conversion(
        string scheduledAt,
        string timeZoneId
    )
    {
        // given
        await using var app = await JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken);
        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var rootRefused = await JobsDashboardHttpHost.PostAsync(
            client,
            JobsDashboardHttpHost.Api + "/time-jobs",
            new
            {
                function = JobsModuleNode.Charge,
                scheduledAt,
                timeZoneId,
            },
            cookie,
            AbortToken
        );
        using var childRefused = await JobsDashboardHttpHost.PostAsync(
            client,
            JobsDashboardHttpHost.Api + "/time-jobs",
            new
            {
                function = JobsModuleNode.Charge,
                children = new[]
                {
                    new
                    {
                        function = JobsModuleNode.Charge,
                        scheduledAt,
                        timeZoneId,
                    },
                },
            },
            cookie,
            AbortToken
        );

        // then
        rootRefused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JobsDashboardHttpHost.RulesAsync(rootRefused, AbortToken))
            .Should()
            .Equal(new Dictionary<string, string>(StringComparer.Ordinal) { ["scheduledAt"] = "invalid" });
        childRefused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JobsDashboardHttpHost.RulesAsync(childRefused, AbortToken))
            .Should()
            .Equal(new Dictionary<string, string>(StringComparer.Ordinal) { ["children[0].scheduledAt"] = "invalid" });
        var store = app.Services.GetRequiredService<IJobPersistenceProvider>();
        (await store.GetTimeJobsAsync(static _ => true, AbortToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_refuse_a_time_job_with_an_undefined_numeric_run_condition()
    {
        // given
        await using var app = await JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken);
        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var childRefused = await JobsDashboardHttpHost.PostAsync(
            client,
            JobsDashboardHttpHost.Api + "/time-jobs",
            new
            {
                function = JobsModuleNode.Charge,
                children = new[] { new { function = JobsModuleNode.Charge, runCondition = 999 } },
            },
            cookie,
            AbortToken
        );
        using var rootRefused = await JobsDashboardHttpHost.PostAsync(
            client,
            JobsDashboardHttpHost.Api + "/time-jobs",
            new { function = JobsModuleNode.Charge, runCondition = 999 },
            cookie,
            AbortToken
        );

        // then
        childRefused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JobsDashboardHttpHost.RulesAsync(childRefused, AbortToken))
            .Should()
            .Equal(new Dictionary<string, string>(StringComparer.Ordinal) { ["children[0].runCondition"] = "enum" });
        rootRefused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JobsDashboardHttpHost.RulesAsync(rootRefused, AbortToken))
            .Should()
            .Equal(new Dictionary<string, string>(StringComparer.Ordinal) { ["runCondition"] = "enum" });
        var store = app.Services.GetRequiredService<IJobPersistenceProvider>();
        (await store.GetTimeJobsAsync(static _ => true, AbortToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_fail_at_startup_naming_add_headless_jobs_when_jobs_is_not_registered()
    {
        // when
        var start = () => JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken, addJobs: false);

        // then
        (await start.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain("AddHeadlessJobs");
    }

    private sealed class RefusingScheduleMiddleware : IJobScheduleMiddleware
    {
        public Task InvokeAsync(
            JobScheduleContext context,
            JobScheduleNext next,
            CancellationToken cancellationToken = default
        ) => throw new JobValidationException("Schedule refused by host policy.");
    }
}
