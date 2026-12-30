// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using Headless.Dashboard;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Dashboard;

/// <summary>
/// The Jobs module's commands as the shell calls them: the allowed-actions answer and the execution decide from one
/// rule set, and a call on one object the rules refuse changes nothing and carries the refusal the shell answers
/// <c>409</c> with.
/// </summary>
public sealed class JobsModuleCommandsTests : TestBase
{
    private static readonly ClaimsPrincipal _User = new(new ClaimsIdentity("test"));
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task should_refuse_a_second_cancel_while_the_first_waits_for_the_job_to_stop()
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var job = JobsModuleNode.IdleJob(_time.GetUtcNow());
        await node.Store.AddTimeJobsAsync([job], AbortToken);
        (await node.Store.AcquireImmediateTimeJobsAsync([job.Id], AbortToken)).Should().ContainSingle();

        var first = await node.Module.ExecuteAsync(_Request("jobs.cancel", job.Id), AbortToken);
        first.Refusal.Should().BeNull();
        first.Rows.Should().ContainSingle().Which.Outcome.Should().Be(DashboardRowOutcome.Done);

        // when
        var allowed = await node.Module.GetAllowedCommandsAsync(_Allowed(JobsViews.RunKind, job.Id), AbortToken);
        var second = await node.Module.ExecuteAsync(_Request("jobs.cancel", job.Id), AbortToken);

        // then
        var cancel = allowed
            .Should()
            .ContainSingle(answer => string.Equals(answer.CommandId, "jobs.cancel", StringComparison.Ordinal))
            .Subject;
        cancel.Allowed.Should().BeFalse();
        cancel.DisabledReason.Should().Be("Cancel requested — waiting for the job to stop");
        second.Refusal.Should().Be("Cancel requested — waiting for the job to stop");
        var stored = await node.Store.GetJobRunAsync(job.Id, AbortToken);
        stored!.Status.Should().Be(JobStatus.InProgress, "a requested cancel keeps the run running until it stops");
        stored.CancelRequested.Should().BeTrue();
    }

    [Fact]
    public async Task should_refuse_run_now_on_a_paused_cron_job_with_resume_first()
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var cronJob = JobsModuleNode.CronJob(paused: true);
        await node.Store.InsertCronJobsAsync([cronJob], AbortToken);

        // when
        var allowed = await node.Module.GetAllowedCommandsAsync(
            _Allowed(JobsViews.CronJobKind, cronJob.Id),
            AbortToken
        );
        var result = await node.Module.ExecuteAsync(_Request("jobs.run-now", cronJob.Id), AbortToken);

        // then
        allowed
            .Single(answer => string.Equals(answer.CommandId, "jobs.run-now", StringComparison.Ordinal))
            .DisabledReason.Should()
            .Be("Paused — resume first");
        allowed
            .Single(answer => string.Equals(answer.CommandId, "jobs.resume", StringComparison.Ordinal))
            .Allowed.Should()
            .BeTrue();
        result.Refusal.Should().Be("Paused — resume first");
        (await node.Store.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cronJob.Id, AbortToken))
            .Should()
            .BeEmpty("a refused run-now adds no occurrence");
    }

    [Fact]
    public async Task should_run_an_active_cron_job_now_and_return_the_new_run()
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var cronJob = JobsModuleNode.CronJob();
        await node.Store.InsertCronJobsAsync([cronJob], AbortToken);

        // when
        var result = await node.Module.ExecuteAsync(_Request("jobs.run-now", cronJob.Id), AbortToken);

        // then
        var row = result.Rows.Should().ContainSingle().Subject;
        row.Outcome.Should().Be(DashboardRowOutcome.Done);
        var occurrence = (await node.Store.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cronJob.Id, AbortToken))
            .Should()
            .ContainSingle()
            .Subject;
        row.Reason.Should().Be(occurrence.Id.ToString());
    }

    [Fact]
    public async Task should_start_a_recurring_workflow_and_guard_what_would_start_or_orphan_it_twice()
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var cronJob = JobsModuleNode.CronJob();
        cronJob.OnOverlap = CronOverlapPolicy.Skip;
        cronJob.WorkflowTemplate = new RecurringWorkflowTemplate
        {
            Root = new RecurringWorkflowTemplateStep { Function = JobsModuleNode.Report, ContractVersion = "1" },
        }.Serialize();
        cronJob.WorkflowTemplateHash = "template";
        await node.Store.InsertCronJobsAsync([cronJob], AbortToken);

        // when
        var started = await node.Module.ExecuteAsync(_Request("jobs.run-now", cronJob.Id), AbortToken);
        var again = await node.Module.ExecuteAsync(_Request("jobs.run-now", cronJob.Id), AbortToken);
        var deleted = await node.Module.ExecuteAsync(_Request("jobs.delete-cron", cronJob.Id), AbortToken);
        var receipt = (await node.Store.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cronJob.Id, AbortToken))
            .Should()
            .ContainSingle()
            .Subject;
        var requeued = await node.Module.ExecuteAsync(_Request("jobs.requeue", receipt.Id), AbortToken);

        // then
        started.Rows.Should().ContainSingle().Which.Outcome.Should().Be(DashboardRowOutcome.Done);
        receipt.WorkflowInstanceId.Should().NotBeNull();
        again.Rows.Should().ContainSingle().Which.Reason.Should().Be(JobsRules.OverlapForbidden);
        deleted.Rows.Should().ContainSingle().Which.Reason.Should().Be(JobsRules.UnfinishedWorkflowCronDelete);
        requeued.Rows.Should().ContainSingle().Which.Reason.Should().Be(JobsRules.RecurringWorkflowRequeue);
        (await node.Store.GetCronJobByIdAsync(cronJob.Id, AbortToken)).Should().NotBeNull();
    }

    [Fact]
    public async Task should_refuse_editing_the_schedule_of_a_cron_job_defined_in_code()
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var cronJob = JobsModuleNode.CronJob();
        cronJob.InitIdentifier = "headless.jobs.seed:default:cron:" + JobsModuleNode.Report;
        await node.Store.InsertCronJobsAsync([cronJob], AbortToken);

        // when
        var allowed = await node.Module.GetAllowedCommandsAsync(
            _Allowed(JobsViews.CronJobKind, cronJob.Id),
            AbortToken
        );
        var result = await node.Module.ExecuteAsync(
            _Request(
                "jobs.edit-cron",
                cronJob.Id,
                new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    ["expression"] = JsonSerializer.SerializeToElement("0 */5 * * * *"),
                }
            ),
            AbortToken
        );

        // then
        allowed
            .Single(answer => string.Equals(answer.CommandId, "jobs.edit-cron", StringComparison.Ordinal))
            .DisabledReason.Should()
            .Be("Defined in code");
        result.Refusal.Should().Be("Defined in code");
        (await node.Store.GetCronJobByIdAsync(cronJob.Id, AbortToken))!.Expression.Should().Be("0 0 * * * *");
    }

    [Theory]
    [InlineData(JobStatus.Failed)]
    [InlineData(JobStatus.Cancelled)]
    [InlineData(JobStatus.Skipped)]
    public async Task should_requeue_a_finished_run_that_did_not_succeed_and_publish_its_new_marker(JobStatus status)
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var job = JobsModuleNode.FailedJob(_time.GetUtcNow());
        job.Status = status;
        await node.Store.AddTimeJobsAsync([job], AbortToken);

        // when
        var result = await node.Module.ExecuteAsync(_Request("jobs.requeue", job.Id), AbortToken);

        // then
        result.Rows.Should().ContainSingle().Which.Outcome.Should().Be(DashboardRowOutcome.Done);
        var stored = await node.Store.GetJobRunAsync(job.Id, AbortToken);
        stored!.Status.Should().Be(JobStatus.Idle);
        node.Published.For(job.Id)
            .Should()
            .ContainSingle()
            .Which.Version.Should()
            .Be(stored.ChangedAt.UtcTicks.ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task should_refuse_requeue_and_delete_of_a_running_run_and_allow_its_cancel()
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var job = JobsModuleNode.IdleJob(_time.GetUtcNow());
        await node.Store.AddTimeJobsAsync([job], AbortToken);
        await node.Store.AcquireImmediateTimeJobsAsync([job.Id], AbortToken);

        // when
        var allowed = await node.Module.GetAllowedCommandsAsync(_Allowed(JobsViews.RunKind, job.Id), AbortToken);

        // then
        allowed
            .Single(answer => string.Equals(answer.CommandId, "jobs.requeue", StringComparison.Ordinal))
            .DisabledReason.Should()
            .Be("Running — cancel instead");
        allowed
            .Single(answer => string.Equals(answer.CommandId, "jobs.delete", StringComparison.Ordinal))
            .DisabledReason.Should()
            .Be("Running — cancel it first");
        allowed
            .Single(answer => string.Equals(answer.CommandId, "jobs.cancel", StringComparison.Ordinal))
            .Allowed.Should()
            .BeTrue();
    }

    [Fact]
    public async Task should_answer_that_a_deleted_run_no_longer_exists()
    {
        await using var node = JobsModuleNode.Create(_time);
        var gone = Guid.NewGuid();

        var allowed = await node.Module.GetAllowedCommandsAsync(_Allowed(JobsViews.RunKind, gone), AbortToken);

        allowed.Should().HaveCount(6).And.OnlyContain(answer => answer.DisabledReason == "This run no longer exists");
    }

    [Fact]
    public async Task should_report_a_requeue_done_when_the_read_back_after_the_write_fails()
    {
        // given
        var requeued = false;
        await using var node = JobsModuleNode.Create(_time, backend: inner =>
            InterceptedJobsDashboardBackend.Wrap(inner, (method, _, proceed) =>
            {
                if (string.Equals(method, nameof(IJobsDashboardWriter.RequeueAsync), StringComparison.Ordinal))
                {
                    requeued = true;
                }
                else if (
                    requeued
                    && string.Equals(method, nameof(IJobsDashboardReader.GetRunAsync), StringComparison.Ordinal)
                )
                {
                    return Task.FromException<JobRunSummary?>(new InvalidOperationException("Store unreachable"));
                }

                return proceed();
            })
        );
        var job = JobsModuleNode.FailedJob(_time.GetUtcNow());
        await node.Store.AddTimeJobsAsync([job], AbortToken);

        // when
        var result = await node.Module.ExecuteAsync(_Request("jobs.requeue", job.Id), AbortToken);

        // then
        result.Refusal.Should().BeNull();
        result.Rows.Should().ContainSingle().Which.Outcome.Should().Be(DashboardRowOutcome.Done);
        (await node.Store.GetJobRunAsync(job.Id, AbortToken))!.Status.Should().Be(JobStatus.Idle);
    }

    [Fact]
    public async Task should_report_a_pause_done_when_the_read_back_after_the_write_fails()
    {
        // given
        var paused = false;
        await using var node = JobsModuleNode.Create(_time, backend: inner =>
            InterceptedJobsDashboardBackend.Wrap(inner, (method, _, proceed) =>
            {
                if (string.Equals(method, nameof(IJobsDashboardWriter.PauseCronJobAsync), StringComparison.Ordinal))
                {
                    paused = true;
                }
                else if (
                    paused
                    && string.Equals(method, nameof(IJobsDashboardReader.GetCronJobAsync), StringComparison.Ordinal)
                )
                {
                    return Task.FromException<CronJobEntity?>(new InvalidOperationException("Store unreachable"));
                }

                return proceed();
            })
        );
        var cronJob = JobsModuleNode.CronJob();
        await node.Store.InsertCronJobsAsync([cronJob], AbortToken);

        // when
        var result = await node.Module.ExecuteAsync(_Request("jobs.pause", cronJob.Id), AbortToken);

        // then
        result.Refusal.Should().BeNull();
        result.Rows.Should().ContainSingle().Which.Outcome.Should().Be(DashboardRowOutcome.Done);
        (await node.Store.GetCronJobByIdAsync(cronJob.Id, AbortToken))!.IsPaused.Should().BeTrue();
    }

    [Fact]
    public async Task should_pause_an_active_cron_job_and_publish_it()
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var cronJob = JobsModuleNode.CronJob();
        await node.Store.InsertCronJobsAsync([cronJob], AbortToken);

        // when
        var result = await node.Module.ExecuteAsync(_Request("jobs.pause", cronJob.Id), AbortToken);

        // then
        result.Rows.Should().ContainSingle().Which.Outcome.Should().Be(DashboardRowOutcome.Done);
        (await node.Store.GetCronJobByIdAsync(cronJob.Id, AbortToken))!.IsPaused.Should().BeTrue();
        // The command publishes the row it wrote before it answers; the cron job manager may notify it again.
        node.Published.For(cronJob.Id)
            .Should()
            .Contain(change => change.Projection!.Value.GetProperty("isPaused").GetBoolean());
    }

    [Fact]
    public async Task should_resume_a_paused_cron_job_and_publish_it()
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var cronJob = JobsModuleNode.CronJob(paused: true);
        await node.Store.InsertCronJobsAsync([cronJob], AbortToken);

        // when
        var result = await node.Module.ExecuteAsync(_Request("jobs.resume", cronJob.Id), AbortToken);

        // then
        result.Rows.Should().ContainSingle().Which.Outcome.Should().Be(DashboardRowOutcome.Done);
        (await node.Store.GetCronJobByIdAsync(cronJob.Id, AbortToken))!.IsPaused.Should().BeFalse();
        node.Published.For(cronJob.Id)
            .Should()
            .Contain(change => !change.Projection!.Value.GetProperty("isPaused").GetBoolean());
    }

    [Theory]
    [InlineData("jobs.pause", false, nameof(IJobsDashboardWriter.PauseCronJobAsync), "Already paused")]
    [InlineData("jobs.resume", true, nameof(IJobsDashboardWriter.ResumeCronJobAsync), "Not paused")]
    public async Task should_refuse_a_pause_or_resume_that_lost_the_race_to_another_writer(
        string command,
        bool paused,
        string write,
        string refusal
    )
    {
        // given: the rule check reads the cron job as allowed, and another writer changes it before this write lands
        await using var node = JobsModuleNode.Create(_time, backend: inner =>
            InterceptedJobsDashboardBackend.Wrap(inner, (method, _, proceed) =>
                string.Equals(method, write, StringComparison.Ordinal) ? Task.FromResult(false) : proceed()
            )
        );
        var cronJob = JobsModuleNode.CronJob(paused: paused);
        await node.Store.InsertCronJobsAsync([cronJob], AbortToken);

        // when
        var result = await node.Module.ExecuteAsync(_Request(command, cronJob.Id), AbortToken);

        // then
        result.Refusal.Should().Be(refusal);
        result.Rows.Should().ContainSingle().Which.Outcome.Should().Be(DashboardRowOutcome.Skipped);
        node.Published.For(cronJob.Id).Should().BeEmpty("nothing changed");
    }

    [Fact]
    public async Task should_edit_the_schedule_of_a_cron_job_and_publish_it()
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var cronJob = JobsModuleNode.CronJob();
        await node.Store.InsertCronJobsAsync([cronJob], AbortToken);

        // when
        var result = await node.Module.ExecuteAsync(_EditCron(cronJob.Id, "0 */5 * * * *"), AbortToken);

        // then
        result.Refusal.Should().BeNull();
        result.Rows.Should().ContainSingle().Which.Outcome.Should().Be(DashboardRowOutcome.Done);
        (await node.Store.GetCronJobByIdAsync(cronJob.Id, AbortToken))!.Expression.Should().Be("0 */5 * * * *");
        node.Published.For(cronJob.Id)
            .Should()
            .Contain(change => change.Projection!.Value.GetProperty("expression").GetString() == "0 */5 * * * *");
    }

    [Fact]
    public async Task should_clear_the_time_zone_when_editing_a_cron_job_with_a_blank_zone()
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var cronJob = JobsModuleNode.CronJob();
        cronJob.TimeZoneId = "Europe/Berlin";
        await node.Store.InsertCronJobsAsync([cronJob], AbortToken);

        // when
        var result = await node.Module.ExecuteAsync(_EditCron(cronJob.Id, "0 */5 * * * *", " "), AbortToken);

        // then
        result.Refusal.Should().BeNull();
        result.Rows.Should().ContainSingle().Which.Outcome.Should().Be(DashboardRowOutcome.Done);
        (await node.Store.GetCronJobByIdAsync(cronJob.Id, AbortToken))!.TimeZoneId.Should().BeNull();
    }

    [Fact]
    public async Task should_fail_an_edit_with_an_invalid_expression_and_keep_the_schedule()
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var cronJob = JobsModuleNode.CronJob();
        await node.Store.InsertCronJobsAsync([cronJob], AbortToken);

        // when
        var result = await node.Module.ExecuteAsync(_EditCron(cronJob.Id, "not a cron expression"), AbortToken);

        // then
        var row = result.Rows.Should().ContainSingle().Subject;
        row.Outcome.Should().Be(DashboardRowOutcome.Failed);
        row.Reason.Should().NotBeNullOrWhiteSpace();
        result.Refusal.Should().Be(row.Reason);
        (await node.Store.GetCronJobByIdAsync(cronJob.Id, AbortToken))!.Expression.Should().Be("0 0 * * * *");
        node.Published.For(cronJob.Id).Should().BeEmpty();
    }

    [Fact]
    public async Task should_fail_a_command_the_module_does_not_know()
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var cronJob = JobsModuleNode.CronJob();
        await node.Store.InsertCronJobsAsync([cronJob], AbortToken);

        // when
        var result = await node.Module.ExecuteAsync(_Request("jobs.archive", cronJob.Id), AbortToken);

        // then
        var row = result.Rows.Should().ContainSingle().Subject;
        row.Outcome.Should().Be(DashboardRowOutcome.Failed);
        row.Reason.Should().Be("Unknown command 'jobs.archive'");
        (await node.Store.GetCronJobByIdAsync(cronJob.Id, AbortToken))!.IsPaused.Should().BeFalse();
    }

    [Theory]
    [InlineData(JobRequeueOutcome.ChainMember, "Part of a chain — chain steps are not requeued one by one")]
    [InlineData(JobRequeueOutcome.SupersededGeneration, "A newer run of this key replaced it")]
    [InlineData(JobRequeueOutcome.Overlap, "Running — this cron job does not allow overlapping runs")]
    [InlineData(JobRequeueOutcome.Conflict, "Changed since it was read — not requeued again")]
    public async Task should_refuse_a_requeue_the_store_refuses_with_the_reason_for_its_outcome(
        JobRequeueOutcome outcome,
        string reason
    )
    {
        // given: the rule check allows the requeue, and the store's own rule refuses it
        await using var node = JobsModuleNode.Create(_time, backend: inner =>
            InterceptedJobsDashboardBackend.Wrap(inner, (method, _, proceed) =>
                string.Equals(method, nameof(IJobsDashboardWriter.RequeueAsync), StringComparison.Ordinal)
                    ? Task.FromResult(outcome)
                    : proceed()
            )
        );
        var job = JobsModuleNode.FailedJob(_time.GetUtcNow());
        await node.Store.AddTimeJobsAsync([job], AbortToken);

        // when
        var result = await node.Module.ExecuteAsync(_Request("jobs.requeue", job.Id), AbortToken);

        // then
        result.Refusal.Should().Be(reason);
        result.Rows.Should().ContainSingle().Which.Outcome.Should().Be(DashboardRowOutcome.Skipped);
        (await node.Store.GetJobRunAsync(job.Id, AbortToken))!.Status.Should().Be(JobStatus.Failed);
        node.Published.For(job.Id).Should().BeEmpty();
    }

    [Fact]
    public async Task should_refuse_a_delete_when_the_run_changed_while_deleting()
    {
        // given: the run changes after it was read, so the store's guarded delete removes nothing
        await using var node = JobsModuleNode.Create(_time, backend: inner =>
            InterceptedJobsDashboardBackend.Wrap(inner, (method, _, proceed) =>
                string.Equals(method, nameof(IJobsDashboardWriter.DeleteAsync), StringComparison.Ordinal)
                    ? Task.FromResult(false)
                    : proceed()
            )
        );
        var job = JobsModuleNode.FailedJob(_time.GetUtcNow());
        await node.Store.AddTimeJobsAsync([job], AbortToken);

        // when
        var result = await node.Module.ExecuteAsync(_Request("jobs.delete", job.Id), AbortToken);

        // then
        result.Refusal.Should().Be("Changed while deleting — try again");
        (await node.Store.GetJobRunAsync(job.Id, AbortToken)).Should().NotBeNull();
        node.Published.For(job.Id).Should().BeEmpty();
    }

    [Fact]
    public async Task should_fail_only_the_row_whose_write_throws_when_a_batch_deletes_several_runs()
    {
        // given: the store fails the second delete with a message that holds a secret
        var jobs = Enumerable.Range(0, 3).Select(_ => JobsModuleNode.FailedJob(_time.GetUtcNow())).ToArray();
        var masker = Substitute.For<ILogTextMasker>();
        masker.Mask("Store unreachable: key=abc123").Returns("Store unreachable: key=***");
        await using var node = JobsModuleNode.Create(
            _time,
            backend: inner =>
                InterceptedJobsDashboardBackend.FailDelete(inner, jobs[1].Id, () =>
                    new InvalidOperationException("Store unreachable: key=abc123")
                ),
            configure: services => services.AddSingleton(masker)
        );
        await node.Store.AddTimeJobsAsync(jobs, AbortToken);
        var ids = jobs.Select(job => job.Id.ToString()).ToArray();
        var batch = _Request("jobs.delete", jobs[0].Id) with { Ids = ids };

        // when
        var result = await node.Module.ExecuteAsync(batch, AbortToken);
        var single = await node.Module.ExecuteAsync(_Request("jobs.delete", jobs[1].Id), AbortToken);

        // then
        result.Refusal.Should().BeNull();
        result
            .Rows.Select(row => (row.Id, row.Outcome, row.Reason))
            .Should()
            .Equal(
                (ids[0], DashboardRowOutcome.Done, null),
                (ids[1], DashboardRowOutcome.Failed, "Store unreachable: key=***"),
                (ids[2], DashboardRowOutcome.Done, null)
            );
        (await node.Store.GetJobRunAsync(jobs[2].Id, AbortToken)).Should().BeNull();

        // then: a failure is not a refusal, because the store may have written part of the change
        single.Refusal.Should().BeNull();
        single.Rows.Should().ContainSingle().Which.Outcome.Should().Be(DashboardRowOutcome.Failed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_cancel_the_call_and_reach_no_later_row_when_the_request_is_cancelled(bool asCancellation)
    {
        // given: the caller leaves during the first delete; a store may report that as its own exception
        using var request = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var jobs = Enumerable.Range(0, 2).Select(_ => JobsModuleNode.FailedJob(_time.GetUtcNow())).ToArray();
        await using var node = JobsModuleNode.Create(_time, backend: inner =>
            InterceptedJobsDashboardBackend.FailDelete(inner, jobs[0].Id, () =>
            {
                request.Cancel();

                return asCancellation
                    ? new OperationCanceledException(request.Token)
                    : new InvalidOperationException("The command was cancelled by the user.");
            })
        );
        await node.Store.AddTimeJobsAsync(jobs, AbortToken);
        var batch = _Request("jobs.delete", jobs[0].Id) with { Ids = [.. jobs.Select(job => job.Id.ToString())] };

        // when
        var act = () => node.Module.ExecuteAsync(batch, request.Token);

        // then
        if (asCancellation)
        {
            await act.Should().ThrowAsync<OperationCanceledException>();
        }
        else
        {
            await act.Should().ThrowAsync<InvalidOperationException>();
        }

        (await node.Store.GetJobRunAsync(jobs[1].Id, AbortToken)).Should().NotBeNull();
    }

    [Fact]
    public async Task should_refuse_to_delete_a_referenced_schedule_policy_and_delete_it_once_free()
    {
        // given
        await using var node = JobsModuleNode.Create(_time);
        var scheduler = node.Services.GetRequiredService<IJobScheduler>();
        await scheduler.UpsertSchedulePolicyAsync(
            new SchedulePolicyBuilder("holidays").AllowWeekdays(DayOfWeek.Saturday).Build(),
            AbortToken
        );
        await scheduler.UpsertSchedulePolicyAsync(
            new SchedulePolicyBuilder("office").ExceptWhen("holidays").Build(),
            AbortToken
        );
        var holidays = _PolicyRequest("holidays");

        // when
        var refused = await node.Module.ExecuteAsync(holidays, AbortToken);
        var office = await node.Module.ExecuteAsync(_PolicyRequest("office"), AbortToken);
        var deleted = await node.Module.ExecuteAsync(holidays, AbortToken);
        var again = await node.Module.ExecuteAsync(holidays, AbortToken);

        // then
        refused.Rows.Should().ContainSingle().Which.Reason.Should().Contain("office");
        office.Rows.Should().ContainSingle().Which.Outcome.Should().Be(DashboardRowOutcome.Done);
        deleted.Rows.Should().ContainSingle().Which.Outcome.Should().Be(DashboardRowOutcome.Done);
        again.Rows.Should().ContainSingle().Which.Reason.Should().Be(JobsRules.SchedulePolicyGone);
        (await node.Store.GetSchedulePoliciesAsync(AbortToken)).Policies.Should().BeEmpty();
    }

    private static DashboardCommandRequest _PolicyRequest(string name) =>
        _Request("jobs.delete-schedule-policy", Guid.Empty) with
        {
            Ids = [name],
        };

    private static DashboardCommandRequest _EditCron(Guid id, string expression, string? timeZoneId = null)
    {
        var arguments = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["expression"] = JsonSerializer.SerializeToElement(expression),
        };

        if (timeZoneId is not null)
        {
            arguments["timeZoneId"] = JsonSerializer.SerializeToElement(timeZoneId);
        }

        return _Request("jobs.edit-cron", id, arguments);
    }

    private static DashboardAllowedCommandsRequest _Allowed(string kind, Guid id) =>
        new()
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
        };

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
