// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Security.Claims;
using Headless;
using Headless.Dashboard;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Dashboard;

/// <summary>
/// Edit, Duplicate, and Force delete on a time job and Delete on a cron job, as the shell calls them: each answers from
/// one rule set, applies through a write the store checks again in the same commit, and refuses with the store's
/// outcome when the row moved after the allowed-actions read.
/// </summary>
public sealed class JobsModuleTimeJobCommandsTests : TestBase
{
    private static readonly ClaimsPrincipal _User = new(new ClaimsIdentity("test"));
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero));
    private readonly RecordingOperatorLog _log = new();

    [Fact]
    public async Task should_force_delete_a_running_job_with_cancel_requested_and_log_the_reason()
    {
        // given
        await using var app = await JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken);
        var store = app.Services.GetRequiredService<IJobPersistenceProvider>();
        var (job, _) = await _StartAsync(store, cancel: true);
        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var response = await JobsDashboardHttpHost.PostAsync(
            client,
            JobsDashboardHttpHost.Commands + "/jobs.force-delete",
            new
            {
                ids = new[] { job.ToString() },
                reason = "worker hung on a dead socket",
                confirmed = true,
            },
            cookie,
            AbortToken
        );

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await store.GetJobRunAsync(job, AbortToken)).Should().BeNull();
        _log.Entries.Should()
            .Contain(entry =>
                entry.CommandId == "jobs.force-delete"
                && entry.Reason == "worker hung on a dead socket"
                && entry.Ids.Contains(job.ToString())
            );
    }

    [Theory]
    [InlineData("jobs.force-delete", null, "Cancel first")]
    [InlineData("jobs.edit", "2026-11-05T15:00:00Z", "Running — it can no longer be edited")]
    public async Task should_refuse_disallowed_commands_on_a_running_job_without_cancel(
        string commandId,
        string? scheduledAt,
        string expectedRefusal
    )
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var (job, _) = await _StartAsync(node.Store, cancel: false);
        var request = scheduledAt is not null
            ? _Request(commandId, job, "scheduledAt", scheduledAt)
            : _Request(commandId, job);

        // when
        var allowed = await _AllowedAsync(node, JobsViews.RunKind, job);
        var result = await node.Module.ExecuteAsync(request, AbortToken);

        // then
        _Reason(allowed, commandId).Should().Be(expectedRefusal);
        result.Refusal.Should().Be(expectedRefusal);
        (await node.Store.GetJobRunAsync(job, AbortToken))!.Status.Should().Be(JobStatus.InProgress);
    }

    [Fact]
    public async Task should_refuse_a_force_delete_with_the_stores_outcome_when_the_job_finished_after_the_read()
    {
        // given: the job is running with cancel requested when the rules read it, and finishes before the delete lands
        IJobPersistenceProvider? store = null;
        RowLeaseSnapshot lease = default;
        Guid job = default;
        await using var node = _CreateInterceptedNode(nameof(IJobsDashboardWriter.ForceDeleteTimeJobAsync), () =>
            _CompleteAsync(store!, job, lease).GetAwaiter().GetResult()
        );
        store = node.Store;
        (job, lease) = await _StartAsync(store, cancel: true);
        _Answer(await _AllowedAsync(node, JobsViews.RunKind, job), "jobs.force-delete").Allowed.Should().BeTrue();

        // when
        var result = await node.Module.ExecuteAsync(_Request("jobs.force-delete", job), AbortToken);

        // then
        result.Refusal.Should().Be("Not running — delete it instead");
        (await store.GetJobRunAsync(job, AbortToken))!.Status.Should().Be(JobStatus.Succeeded);
        node.Published.For(job).Should().BeEmpty("nothing was removed");
    }

    [Fact]
    public async Task should_refuse_a_cron_delete_in_place_while_an_occurrence_is_running()
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var cronJob = JobsModuleNode.CronJob();
        await node.Store.InsertCronJobsAsync([cronJob], AbortToken);
        await _AddOccurrencesAsync(node.Store, cronJob.Id, JobStatus.InProgress, 1);

        // when
        var allowed = await _AllowedAsync(node, JobsViews.CronJobKind, cronJob.Id);
        var result = await node.Module.ExecuteAsync(_Request("jobs.delete-cron", cronJob.Id), AbortToken);

        // then
        _Reason(allowed, "jobs.delete-cron").Should().Be("Running — wait or cancel the occurrence");
        result.Refusal.Should().Be("Running — wait or cancel the occurrence");
        (await node.Store.GetCronJobByIdAsync(cronJob.Id, AbortToken)).Should().NotBeNull();
    }

    [Fact]
    public async Task should_delete_a_cron_job_with_its_twelve_stored_occurrences_and_report_twelve()
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var cronJob = JobsModuleNode.CronJob();
        await node.Store.InsertCronJobsAsync([cronJob], AbortToken);
        await _AddOccurrencesAsync(node.Store, cronJob.Id, JobStatus.Succeeded, 8);
        await _AddOccurrencesAsync(node.Store, cronJob.Id, JobStatus.Failed, 4);

        // when
        var result = await node.Module.ExecuteAsync(_Request("jobs.delete-cron", cronJob.Id), AbortToken);

        // then
        var row = result.Rows.Should().ContainSingle().Subject;
        row.Outcome.Should().Be(DashboardRowOutcome.Done);
        row.Reason.Should().Be("12 stored occurrences removed");
        (await node.Store.GetCronJobByIdAsync(cronJob.Id, AbortToken)).Should().BeNull();
        (await node.Store.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cronJob.Id, AbortToken)).Should().BeEmpty();
        node.Published.For(cronJob.Id).Should().ContainSingle(change => change.Target.Kind == JobsViews.CronJobKind);
    }

    [Fact]
    public async Task should_refuse_a_cron_delete_when_an_occurrence_started_after_the_read_and_keep_everything()
    {
        // given: no occurrence runs when the rules read the job, and one starts before the delete lands
        IJobPersistenceProvider? store = null;
        var cronJob = JobsModuleNode.CronJob();
        await using var node = _CreateInterceptedNode(nameof(IJobsDashboardWriter.DeleteCronJobAsync), () =>
            _AddOccurrencesAsync(store!, cronJob.Id, JobStatus.InProgress, 1).GetAwaiter().GetResult()
        );
        store = node.Store;
        await store.InsertCronJobsAsync([cronJob], AbortToken);
        await _AddOccurrencesAsync(store, cronJob.Id, JobStatus.Succeeded, 3);
        _Answer(await _AllowedAsync(node, JobsViews.CronJobKind, cronJob.Id), "jobs.delete-cron")
            .Allowed.Should()
            .BeTrue();

        // when
        var result = await node.Module.ExecuteAsync(_Request("jobs.delete-cron", cronJob.Id), AbortToken);

        // then
        result.Refusal.Should().Be("Running — wait or cancel the occurrence");
        (await store.GetCronJobByIdAsync(cronJob.Id, AbortToken)).Should().NotBeNull();
        (await store.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cronJob.Id, AbortToken)).Should().HaveCount(4);
    }

    [Fact]
    public async Task should_refuse_deleting_a_cron_job_defined_in_code_and_allow_a_retired_one()
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var seeded = JobsModuleNode.CronJob();
        seeded.InitIdentifier = "headless.jobs.seed:default:cron:" + JobsModuleNode.Report;
        var retired = JobsModuleNode.CronJob();
        retired.InitIdentifier = "headless.jobs.seed:default:retired:cron:old.report";
        await node.Store.InsertCronJobsAsync([seeded, retired], AbortToken);

        // when
        var seededAnswer = await _AllowedAsync(node, JobsViews.CronJobKind, seeded.Id);
        var retiredAnswer = await _AllowedAsync(node, JobsViews.CronJobKind, retired.Id);

        // then
        _Reason(seededAnswer, "jobs.delete-cron").Should().Be("Defined in code");
        _Answer(retiredAnswer, "jobs.delete-cron").Allowed.Should().BeTrue();
    }

    [Fact]
    public async Task should_duplicate_a_finished_standalone_job_with_its_request_and_retries_and_no_business_key()
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var source = JobsModuleNode.FailedJob(_time.GetUtcNow());
        source.Request = [7, 8, 9];
        source.Retries = 3;
        source.RetryDelays = [TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(300)];
        source.Description = "Monthly charge";
        source.Culture = "fr-FR";
        source.UICulture = "ar-EG";
        await node.Store.AddTimeJobsAsync([source], AbortToken);

        // when
        DashboardCommandResult result;
        using (CultureHelper.Use("de-DE", "ja-JP"))
        {
            result = await node.Module.ExecuteAsync(
                _Request("jobs.duplicate", source.Id, "scheduledAt", "2026-11-05T13:00:00Z"),
                AbortToken
            );
        }

        // then
        result.Refusal.Should().BeNull();
        var row = result.Rows.Should().ContainSingle().Subject;
        row.Outcome.Should().Be(DashboardRowOutcome.Done);
        row.Created.Should().NotBeNull();
        row.Created!.Kind.Should().Be(JobsViews.RunKind);
        var copyId = Guid.Parse(row.Created.Id);
        copyId.Should().NotBe(source.Id);
        var copy = (await node.Store.GetTimeJobByIdAsync(copyId, AbortToken))!;
        copy.Function.Should().Be(source.Function);
        copy.Request.Should().Equal(7, 8, 9);
        copy.Retries.Should().Be(3);
        copy.RetryDelays.Should().Equal(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(300));
        copy.Description.Should().Be("Monthly charge");
        copy.Culture.Should().Be("fr-FR");
        copy.UICulture.Should().Be("ar-EG");
        copy.BusinessKey.Should().BeNull();
        copy.ParentId.Should().BeNull();
        copy.Status.Should().Be(JobStatus.Idle);
        copy.ScheduledAt.Should().Be(new DateTimeOffset(2026, 11, 5, 13, 0, 0, TimeSpan.Zero));
        (await node.Store.GetJobRunAsync(source.Id, AbortToken))!.Status.Should().Be(JobStatus.Failed);
        node.Published.For(copyId).Should().NotBeEmpty();
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(null, "ar-EG")]
    [InlineData("fr-FR", null)]
    [InlineData("fr-FR", "ar-EG")]
    public async Task should_preserve_absent_and_partial_culture_pairs_when_duplicating_under_ambient_culture(
        string? sourceCulture,
        string? sourceUICulture
    )
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var source = JobsModuleNode.FailedJob(_time.GetUtcNow());
        source.Culture = sourceCulture;
        source.UICulture = sourceUICulture;
        await node.Store.AddTimeJobsAsync([source], AbortToken);

        // when
        DashboardCommandResult result;
        using (CultureHelper.Use("de-DE", "ja-JP"))
        {
            result = await node.Module.ExecuteAsync(
                _Request("jobs.duplicate", source.Id, "scheduledAt", "2026-11-05T13:00:00Z"),
                AbortToken
            );
        }

        // then
        result.Refusal.Should().BeNull();
        var copyId = Guid.Parse(result.Rows.Should().ContainSingle().Subject.Created!.Id);
        var copy = (await node.Store.GetTimeJobByIdAsync(copyId, AbortToken))!;
        copy.Culture.Should().Be(sourceCulture);
        copy.UICulture.Should().Be(sourceUICulture);
    }

    [Fact]
    public async Task should_duplicate_a_job_to_run_now_when_no_scheduled_time_is_given()
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var source = JobsModuleNode.FailedJob(_time.GetUtcNow());
        await node.Store.AddTimeJobsAsync([source], AbortToken);

        // when
        var result = await node.Module.ExecuteAsync(_Request("jobs.duplicate", source.Id), AbortToken);

        // then
        var created = result.Rows.Should().ContainSingle().Subject.Created;
        created.Should().NotBeNull();
        var copy = (await node.Store.GetTimeJobByIdAsync(Guid.Parse(created!.Id), AbortToken))!;
        copy.ScheduledAt.Should().NotBeNull("a run with no due time is never claimed");
        copy.ScheduledAt!.Value.Should().BeOnOrBefore(_time.GetUtcNow());
    }

    [Theory]
    [InlineData("closed")]
    [InlineData("deleted")]
    public async Task should_refuse_duplicating_a_job_its_schedule_policy_does_not_admit(string policyName)
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var today = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);
        await node
            .Services.GetRequiredService<IJobScheduler>()
            .UpsertSchedulePolicyAsync(new SchedulePolicyBuilder("closed").ExcludeDate(today).Build(), AbortToken);
        var source = JobsModuleNode.FailedJob(_time.GetUtcNow());
        source.SchedulePolicyName = policyName;
        await node.Store.AddTimeJobsAsync([source], AbortToken);

        // when
        var result = await node.Module.ExecuteAsync(_Request("jobs.duplicate", source.Id), AbortToken);

        // then
        result.Refusal.Should().Contain(policyName);
        result.Rows.Should().ContainSingle().Which.Created.Should().BeNull();
    }

    [Fact]
    public async Task should_refuse_duplicating_a_chain_step()
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var stepId = await _AddChainStepAsync(node.Store, failed: true);

        // when
        var allowed = await _AllowedAsync(node, JobsViews.RunKind, stepId);
        var result = await node.Module.ExecuteAsync(_Request("jobs.duplicate", stepId), AbortToken);

        // then
        _Reason(allowed, "jobs.duplicate").Should().Be("Part of a chain — chains are not duplicated");
        result.Refusal.Should().Be("Part of a chain — chains are not duplicated");
        (
            await node.Store.CountJobRunsAsync(
                new JobRunQuery { Kind = JobRunKind.TimeJob },
                cancellationToken: AbortToken
            )
        )
            .Count.Should()
            .Be(2, "a refused duplicate adds no run");
    }

    [Fact]
    public async Task should_edit_the_scheduled_time_of_a_queued_job_and_keep_its_other_fields()
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var job = JobsModuleNode.IdleJob(_time.GetUtcNow());
        job.Status = JobStatus.Queued;
        job.ScheduledAt = _time.GetUtcNow().AddHours(1);
        job.Request = [1, 2, 3];
        job.Retries = 2;
        await node.Store.AddTimeJobsAsync([job], AbortToken);

        // when
        var allowed = await _AllowedAsync(node, JobsViews.RunKind, job.Id);
        var result = await node.Module.ExecuteAsync(
            _Request("jobs.edit", job.Id, "scheduledAt", "2026-11-05T15:30:00+02:00"),
            AbortToken
        );

        // then
        _Answer(allowed, "jobs.edit").Allowed.Should().BeTrue();
        result.Refusal.Should().BeNull();
        result.Rows.Should().ContainSingle().Which.Outcome.Should().Be(DashboardRowOutcome.Done);
        var stored = (await node.Store.GetTimeJobByIdAsync(job.Id, AbortToken))!;
        stored.ScheduledAt.Should().Be(new DateTimeOffset(2026, 11, 5, 13, 30, 0, TimeSpan.Zero));
        stored.Request.Should().Equal(1, 2, 3);
        stored.Retries.Should().Be(2);
        node.Published.For(job.Id).Should().NotBeEmpty();
    }

    [Fact]
    public async Task should_store_the_retry_delays_an_edit_gives_in_seconds()
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var job = JobsModuleNode.IdleJob(_time.GetUtcNow());
        await node.Store.AddTimeJobsAsync([job], AbortToken);

        // when
        await node.Module.ExecuteAsync(_Request("jobs.edit", job.Id, "retryDelaySeconds", "[0.25, 30]"), AbortToken);

        // then
        var stored = await node.Store.GetTimeJobByIdAsync(job.Id, AbortToken);
        stored!.RetryDelays.Should().Equal(TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(30));
    }

    [Theory]
    [InlineData("[30, -5]")]
    [InlineData("[1e300]")]
    [InlineData("[\"00:00:30\"]")]
    [InlineData("30")]
    public async Task should_fail_an_edit_whose_retry_delays_are_not_seconds(string delays)
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var job = JobsModuleNode.IdleJob(_time.GetUtcNow());
        await node.Store.AddTimeJobsAsync([job], AbortToken);

        // when
        var result = await node.Module.ExecuteAsync(
            _Request("jobs.edit", job.Id, "retryDelaySeconds", delays),
            AbortToken
        );

        // then
        result.Rows.Should().ContainSingle().Which.Outcome.Should().Be(DashboardRowOutcome.Failed);
        result.Refusal.Should().StartWith("Retry delays must be a JSON array of seconds");
    }

    [Theory]
    [InlineData("keyed", "jobs.edit", "Keyed runs change through their key")]
    [InlineData("keyed", "jobs.force-delete", "Keyed runs are kept — cancel the key instead")]
    [InlineData("chain-step", "jobs.edit", "A chain step runs after its parent — edit the chain's first step")]
    [InlineData("chain-step", "jobs.force-delete", "Part of a chain — chain steps are not deleted one by one")]
    [InlineData("claimed-idle", "jobs.edit", "Claimed with its chain — it can no longer be edited")]
    [InlineData("occurrence", "jobs.edit", "An occurrence follows its cron job — edit the schedule instead")]
    [InlineData("occurrence", "jobs.duplicate", "Only a time job can be duplicated — run its cron job now instead")]
    [InlineData(
        "occurrence",
        "jobs.force-delete",
        "An occurrence cannot be force deleted — pause its cron job instead"
    )]
    [InlineData("idle", "jobs.duplicate", "Not finished yet")]
    [InlineData("queued", "jobs.duplicate", "Not finished yet")]
    [InlineData("running", "jobs.duplicate", "Not finished yet")]
    [InlineData(
        "foreign-contract",
        "jobs.duplicate",
        "Stored under another contract version — this host cannot run a copy"
    )]
    public async Task should_refuse_a_command_a_run_does_not_allow_with_its_reason(
        string shape,
        string commandId,
        string refusal
    )
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var run = await _SeedAsync(node.Store, shape);

        // when
        var allowed = await _AllowedAsync(node, JobsViews.RunKind, run);

        // then
        var answer = _Answer(allowed, commandId);
        answer.Allowed.Should().BeFalse();
        answer.DisabledReason.Should().Be(refusal);
    }

    [Fact]
    public async Task should_fail_an_edit_that_rewrites_a_request_stored_under_another_contract_version()
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var job = JobsModuleNode.IdleJob(_time.GetUtcNow());
        job.ScheduledAt = _time.GetUtcNow().AddHours(1);
        job.ContractVersion = "0";
        job.Request = [1, 2, 3];
        await node.Store.AddTimeJobsAsync([job], AbortToken);

        // when
        var result = await node.Module.ExecuteAsync(_Request("jobs.edit", job.Id, "request", "{}"), AbortToken);

        // then
        result.Rows.Should().ContainSingle().Which.Outcome.Should().Be(DashboardRowOutcome.Failed);
        result.Refusal.Should().Be("Stored under another contract version — its request cannot be rewritten");
        (await node.Store.GetTimeJobByIdAsync(job.Id, AbortToken))!.Request.Should().Equal(1, 2, 3);
    }

    [Theory]
    [InlineData("5.0", 0, 5, true)]
    [InlineData("null", 2, 2, false)]
    public async Task should_handle_fractional_and_null_retries_in_edit(
        string retriesJson,
        int initialRetries,
        int expectedRetries,
        bool assertDone
    )
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var job = JobsModuleNode.IdleJob(_time.GetUtcNow());
        job.ScheduledAt = _time.GetUtcNow().AddHours(1);
        job.Retries = initialRetries;
        await node.Store.AddTimeJobsAsync([job], AbortToken);

        // when
        var result = await node.Module.ExecuteAsync(
            _Request("jobs.edit", job.Id, "retries", _RawJson(retriesJson)),
            AbortToken
        );

        // then
        result.Refusal.Should().BeNull();
        if (assertDone)
        {
            result.Rows.Should().ContainSingle().Which.Outcome.Should().Be(DashboardRowOutcome.Done);
        }

        (await node.Store.GetTimeJobByIdAsync(job.Id, AbortToken))!.Retries.Should().Be(expectedRetries);
    }

    [Fact]
    public async Task should_show_a_viewer_all_four_actions_disabled_with_needs_operate_permission()
    {
        // given
        await using var app = await JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken);
        var store = app.Services.GetRequiredService<IJobPersistenceProvider>();
        var job = JobsModuleNode.FailedJob(_time.GetUtcNow());
        await store.AddTimeJobsAsync([job], AbortToken);
        var cronJob = JobsModuleNode.CronJob();
        await store.InsertCronJobsAsync([cronJob], AbortToken);
        using var client = JobsDashboardHttpHost.Client(app);
        var cookie = await JobsDashboardHttpHost.SignInAsync(client, "viewer", AbortToken);

        // when
        var run = await _AllowedOverHttpAsync(client, cookie, JobsViews.RunKind, job.Id);
        var cron = await _AllowedOverHttpAsync(client, cookie, JobsViews.CronJobKind, cronJob.Id);

        // then
        var commands = run.Concat(cron)
            .Where(command =>
                command.GetProperty("id").GetString()
                    is "jobs.edit"
                        or "jobs.duplicate"
                        or "jobs.force-delete"
                        or "jobs.delete-cron"
            )
            .ToArray();
        commands.Should().HaveCount(4);
        commands.Should().OnlyContain(command => !command.GetProperty("allowed").GetBoolean());
        commands
            .Select(command => command.GetProperty("disabledReason").GetString())
            .Should()
            .AllBe("Needs operate permission");
    }

    private JobsModuleNode _CreateInterceptedNode(string interceptedMethod, Action beforeProceed) =>
        JobsModuleNode.Create(_time, backend: inner =>
            InterceptedJobsDashboardBackend.Wrap(inner, (method, _, proceed) =>
            {
                if (string.Equals(method, interceptedMethod, StringComparison.Ordinal))
                {
                    beforeProceed();
                }

                return proceed();
            })
        );

    private async Task<Guid> _AddChainStepAsync(IJobPersistenceProvider store, bool failed)
    {
        var now = _time.GetUtcNow();
        var root = failed ? JobsModuleNode.FailedJob(now) : JobsModuleNode.IdleJob(now);
        var step = failed ? JobsModuleNode.FailedJob(now) : JobsModuleNode.IdleJob(now);
        step.ScheduledAt = null;
        step.RunCondition = RunCondition.OnSuccess;
        root.Children.Add(step);
        await store.AddTimeJobsAsync([root], AbortToken);
        return step.Id;
    }

    private static async Task<JsonElement[]> _AllowedOverHttpAsync(
        HttpClient client,
        string cookie,
        string kind,
        Guid id
    )
    {
        using var response = await JobsDashboardHttpHost.GetAsync(
            client,
            $"{JobsDashboardHttpHost.Commands}/allowed?kind={kind}&id={id}",
            cookie,
            AbortToken
        );
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        return
        [
            .. (await JobsDashboardHttpHost.ReadAsync(response, AbortToken))
                .GetProperty("objects")[0]
                .GetProperty("commands")
                .EnumerateArray(),
        ];
    }

    private async Task<(Guid Job, RowLeaseSnapshot Lease)> _StartAsync(IJobPersistenceProvider store, bool cancel)
    {
        var job = JobsModuleNode.IdleJob(_time.GetUtcNow());
        await store.AddTimeJobsAsync([job], AbortToken);
        var claimed = (await store.AcquireImmediateTimeJobsAsync([job.Id], AbortToken))
            .Should()
            .ContainSingle()
            .Subject;

        if (cancel)
        {
            (await store.RequestTimeJobCancellationAsync(job.Id, AbortToken)).Should().BeTrue();
        }

        (await store.GetJobRunAsync(job.Id, AbortToken))!.Status.Should().Be(JobStatus.InProgress);

        return (job.Id, claimed.Lease);
    }

    private async Task<Guid> _SeedAsync(IJobPersistenceProvider store, string shape)
    {
        var now = _time.GetUtcNow();

        switch (shape)
        {
            case "keyed":
                return (
                    await store.ScheduleKeyedTimeJobAsync(
                        new JobKey("invoice-42"),
                        JobsModuleNode.IdleJob(now),
                        cancellationToken: AbortToken
                    )
                )
                    .RunId!
                    .Value;
            case "chain-step":
                return await _AddChainStepAsync(store, failed: false);
            case "claimed-idle":
            {
                var job = JobsModuleNode.IdleJob(now);
                job.Lease = TestLeases.Held("node-b@1", now.AddMinutes(5));
                await store.AddTimeJobsAsync([job], AbortToken);
                var read = (await store.GetJobRunAsync(job.Id, AbortToken))!;
                read.Status.Should().Be(JobStatus.Idle);
                read.IsLeased.Should().BeTrue();
                return job.Id;
            }
            case "occurrence":
            {
                var cronJob = JobsModuleNode.CronJob();
                await store.InsertCronJobsAsync([cronJob], AbortToken);
                await _AddOccurrencesAsync(store, cronJob.Id, JobStatus.Failed, 1);
                return (await store.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cronJob.Id, AbortToken))
                    .Single()
                    .Id;
            }
            case "idle":
            case "queued":
            {
                var job = JobsModuleNode.IdleJob(now);
                job.Status = string.Equals(shape, "queued", StringComparison.Ordinal)
                    ? JobStatus.Queued
                    : JobStatus.Idle;
                await store.AddTimeJobsAsync([job], AbortToken);
                return job.Id;
            }
            case "running":
                return (await _StartAsync(store, cancel: false)).Job;
            case "foreign-contract":
            {
                var job = JobsModuleNode.FailedJob(now);
                job.ContractVersion = "0";
                await store.AddTimeJobsAsync([job], AbortToken);
                return job.Id;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(shape), shape, "Unknown run shape.");
        }
    }

    private static async Task _CompleteAsync(IJobPersistenceProvider store, Guid job, RowLeaseSnapshot lease)
    {
        var completion = new JobExecutionState
        {
            FunctionName = JobsModuleNode.Charge,
            JobId = job,
            ClaimOwner = lease.Holder,
            ClaimGeneration = lease.Generation,
        }.SetProperty(x => x.Status, JobStatus.Succeeded);

        (await store.UpdateTimeJobAsync(completion, AbortToken)).Should().Be(1);
    }

    private async Task _AddOccurrencesAsync(IJobPersistenceProvider store, Guid cronJobId, JobStatus status, int count)
    {
        var now = _time.GetUtcNow();
        var occurrences = Enumerable
            .Range(0, count)
            .Select(index => new CronJobOccurrenceEntity
            {
                Id = Guid.NewGuid(),
                CronJobId = cronJobId,
                Status = status,
                ScheduledAt = now.AddHours(-index - 1),
                ExecutedAt = status is JobStatus.Succeeded or JobStatus.Failed ? now.AddHours(-index - 1) : null,
                CreatedAt = now.AddDays(-1),
                UpdatedAt = now.AddDays(-1),
            })
            .ToArray();

        (await store.InsertCronJobOccurrencesAsync(occurrences, AbortToken)).Should().Be(count);
    }

    private static Task<IReadOnlyList<DashboardCommandAvailability>> _AllowedAsync(
        JobsModuleNode node,
        string kind,
        Guid id
    ) =>
        node.Module.GetAllowedCommandsAsync(
            new DashboardAllowedCommandsRequest
            {
                Targets =
                [
                    new ObjectRef
                    {
                        Module = "jobs",
                        Kind = kind,
                        Id = id.ToString(),
                    },
                ],
                User = _User,
            },
            AbortToken
        );

    private static DashboardCommandAvailability _Answer(
        IReadOnlyList<DashboardCommandAvailability> answers,
        string commandId
    ) => answers.Single(answer => string.Equals(answer.CommandId, commandId, StringComparison.Ordinal));

    private static string? _Reason(IReadOnlyList<DashboardCommandAvailability> answers, string commandId) =>
        _Answer(answers, commandId).DisabledReason;

    private static JsonElement _RawJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static DashboardCommandRequest _Request(string commandId, Guid id, string argKey, string argValue) =>
        _Request(commandId, id, argKey, JsonSerializer.SerializeToElement(argValue));

    private static DashboardCommandRequest _Request(string commandId, Guid id, string argKey, JsonElement argValue) =>
        _Request(commandId, id, new Dictionary<string, JsonElement>(StringComparer.Ordinal) { [argKey] = argValue });

    private static DashboardCommandRequest _Request(
        string commandId,
        Guid id,
        IReadOnlyDictionary<string, JsonElement>? arguments = null
    ) =>
        new()
        {
            CommandId = commandId,
            Ids = [id.ToString()],
            Arguments = arguments ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal),
            Channel = DashboardChannels.Ui,
            User = _User,
            Reason = "test",
        };
}
