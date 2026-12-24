// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Text;
using Headless.Dashboard;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Dashboard;

/// <summary>
/// The module's payload policy under host authentication: a user who may view but not read payloads is refused a run's
/// stored request, and no other route, command answer, or stream change carries it.
/// </summary>
public sealed class JobsPayloadPolicyTests : TestBase
{
    private const string _Secret = "QZX-NATIONAL-ID";
    private const string _CorrelationId = "corr-7";

    // Holds a role no test user signs in with, so every user is refused the payloads.
    private const string _NobodyPolicy = "PrivacyOfficers";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero));
    private readonly RecordingOperatorLog _log = new();
    private readonly RecordingEventPublisher _published = new();

    [Fact]
    public async Task should_refuse_a_payload_read_from_a_user_without_the_payload_policy()
    {
        // given: payloads need the operators' policy, so the viewer may view but not read them
        await using var app = await _StartAsync(payloadPolicy: "JobsOperators");
        var job = await _StoreRunAsync(app);
        using var client = JobsDashboardHttpHost.Client(app);
        var viewer = await JobsDashboardHttpHost.SignInAsync(client, "viewer", AbortToken);
        var ops = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        // when
        using var refused = await JobsDashboardHttpHost.GetAsync(client, _PayloadPath(job.Id), viewer, AbortToken);
        using var served = await JobsDashboardHttpHost.GetAsync(client, _PayloadPath(job.Id), ops, AbortToken);

        // then
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await refused.Content.ReadAsStringAsync(AbortToken)).Should().NotContain(_Secret);
        served.StatusCode.Should().Be(HttpStatusCode.OK);
        (await served.Content.ReadAsStringAsync(AbortToken)).Should().Contain(_Secret);

        // then: the session tells each user's front end which of the two it gets
        (await _CanReadPayloadAsync(client, viewer)).Should().BeFalse();
        (await _CanReadPayloadAsync(client, ops)).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task should_serve_payloads_to_every_viewer_when_no_payload_policy_is_set(string? policy)
    {
        // given: no payload policy, so the view policy decides
        await using var app = await _StartAsync(policy);
        var job = await _StoreRunAsync(app);
        using var client = JobsDashboardHttpHost.Client(app);
        var viewer = await JobsDashboardHttpHost.SignInAsync(client, "viewer", AbortToken);

        // when
        using var served = await JobsDashboardHttpHost.GetAsync(client, _PayloadPath(job.Id), viewer, AbortToken);

        // then
        served.StatusCode.Should().Be(HttpStatusCode.OK);
        (await served.Content.ReadAsStringAsync(AbortToken)).Should().Contain(_Secret);
        (await _CanReadPayloadAsync(client, viewer)).Should().BeTrue();
    }

    [Fact]
    public async Task should_carry_the_stored_request_on_no_read_route()
    {
        // given
        await using var app = await _StartAsync(payloadPolicy: "JobsOperators");
        var job = await _StoreRunAsync(app);
        var cronJob = JobsModuleNode.CronJob();
        cronJob.Request = _Request();
        await _Store(app).InsertCronJobsAsync([cronJob], AbortToken);
        using var client = JobsDashboardHttpHost.Client(app);
        var viewer = await JobsDashboardHttpHost.SignInAsync(client, "viewer", AbortToken);
        const string api = JobsDashboardHttpHost.Api;

        // when
        var bodies = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (
            var path in new[]
            {
                $"{api}/runs",
                $"{api}/runs/{job.Id}",
                $"{api}/runs/{job.Id}/attempts",
                $"{api}/cron-jobs",
                $"{api}/cron-jobs/{cronJob.Id}",
                $"{api}/functions",
                $"{api}/nodes",
                $"{JobsDashboardHttpHost.Commands}/allowed?kind=run&id={job.Id}",
                $"/headless/api/related?module=jobs&kind=run&id={job.Id}",
                "/headless/api/needs-you",
                "/headless/api/overview",
                "/headless/api/counts?product=jobs",
            }
        )
        {
            using var response = await JobsDashboardHttpHost.GetAsync(client, path, viewer, AbortToken);
            bodies[path] = await _OkBodyAsync(response, path);
        }

        foreach (
            var (path, body) in new (string, object)[]
            {
                ($"{api}/runs/search", new { correlationId = _CorrelationId }),
                ("/headless/api/resolve", new { query = job.Id.ToString() }),
                ("/headless/api/trace", new { correlationId = _CorrelationId }),
            }
        )
        {
            using var response = await JobsDashboardHttpHost.PostAsync(client, path, body, viewer, AbortToken);
            bodies[path] = await _OkBodyAsync(response, path);
        }

        // then: the routes that name the run did find it, so an empty answer does not pass as a withheld one
        foreach (var path in new[] { $"{api}/runs", $"{api}/runs/search", "/headless/api/trace" })
        {
            bodies[path].Should().Contain(job.Id.ToString(), "{0} serves the run", path);
        }

        // then: a search for the stored text finds nothing, so a viewer cannot probe the arguments by guessing them
        using var probe = await JobsDashboardHttpHost.GetAsync(
            client,
            $"{api}/runs?search={Uri.EscapeDataString(_Secret)}",
            viewer,
            AbortToken
        );
        probe.StatusCode.Should().Be(HttpStatusCode.OK);
        (await JobsDashboardHttpHost.ReadAsync(probe, AbortToken)).GetProperty("items").GetArrayLength().Should().Be(0);

        bodies[$"{api}/cron-jobs"].Should().Contain(cronJob.Id.ToString());
        bodies
            .Should()
            .AllSatisfy(answer => answer.Value.Should().NotContain(_Secret, "{0} is no payload", answer.Key));
    }

    [Fact]
    public async Task should_carry_the_stored_request_on_no_command_answer_operator_log_entry_or_stream_change()
    {
        // given: nobody passes the payload policy, so the operator may operate but not read payloads
        await using var app = await _StartAsync(_NobodyPolicy);
        var job = await _StoreRunAsync(app);
        using var client = JobsDashboardHttpHost.Client(app);
        var ops = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        // when: a duplicate copies the stored request to a new run
        using var response = await JobsDashboardHttpHost.PostAsync(
            client,
            $"{JobsDashboardHttpHost.Commands}/jobs.duplicate",
            new
            {
                ids = new[] { job.Id.ToString() },
                reason = "retry with the fixed gateway",
                confirmed = true,
            },
            ops,
            AbortToken
        );

        // then: the copy holds the request, and its answer, log entry, and stream change do not
        var body = await _OkBodyAsync(response, "duplicate");
        using var answer = JsonDocument.Parse(body);
        var copyId = answer.RootElement.GetProperty("rows")[0].GetProperty("created").GetProperty("id").GetGuid();
        (await _Store(app).GetTimeJobByIdAsync(copyId, AbortToken))!.Request.Should().Equal(_Request());
        var change = await _published.WaitForAsync(copyId, AbortToken);
        body.Should().NotContain(_Secret);
        change.Projection!.Value.GetRawText().Should().Contain(copyId.ToString()).And.NotContain(_Secret);
        JsonSerializer.Serialize(_log.Entries.Should().ContainSingle().Subject).Should().NotContain(_Secret);
        using var refused = await JobsDashboardHttpHost.GetAsync(client, _PayloadPath(copyId), ops, AbortToken);
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task should_enforce_payload_policy_for_undo_jobs_and_withhold_payloads_on_all_workflow_routes()
    {
        await using var app = await _StartAsync(payloadPolicy: "JobsOperators");
        var now = _time.GetUtcNow();
        var workflowId = Guid.NewGuid();
        var completionId = Guid.NewGuid();
        var root = new TimeJobEntity
        {
            Id = workflowId,
            WorkflowId = workflowId,
            Function = "orders.reserve",
            Status = JobStatus.Idle,
            Request = _Request(),
            CreatedAt = now,
            UpdatedAt = now,
            ExecutionTime = now.UtcDateTime,
        };
        var completion = new TimeJobEntity
        {
            Id = completionId,
            WorkflowId = workflowId,
            Function = JobContract.WorkflowCompletionFunction,
            Status = JobStatus.Idle,
            OnNodeDeath = NodeDeathPolicy.Retry,
            CreatedAt = now,
            UpdatedAt = now,
            ExecutionTime = now.UtcDateTime,
        };
        var instance = new JobWorkflowInstanceEntity
        {
            Id = workflowId,
            Name = "saga-payload-check",
            RootFunction = "orders.reserve",
            Status = JobWorkflowStatus.Running,
            CreatedAt = now,
            ChangedAt = now.UtcDateTime,
        };
        var staticComp = new JobCompensationDescriptorEntity
        {
            Id = Guid.NewGuid(),
            WorkflowId = workflowId,
            StepId = workflowId,
            Ordinal = 1,
            IsStatic = true,
            IsArmed = false,
            Function = "orders.release",
            ContractVersion = JobContract.InitialVersion,
            Request = _Request(),
            Retries = 0,
            State = JobCompensationDescriptorState.Pending,
            CreatedAt = now,
        };
        var store = _Store(app);
        await store.AddWorkflowAsync(
            instance,
            root,
            completion,
            [staticComp],
            deadlineDuration: null,
            seeder: null,
            AbortToken
        );

        // Drive workflow through real arm -> root fail -> publish undo -> undo fail -> CompensationFailed.
        var rootClaim = (await store.AcquireImmediateTimeJobsAsync([workflowId], AbortToken)).Single();
        (
            await store.ArmStaticCompensationAsync(
                JobsLeaseTables.TimeJob(rootClaim.Id, rootClaim.Lease.Generation),
                workflowId,
                AbortToken
            )
        )
            .Should()
            .Be(JobCompensationArmOutcome.Armed);
        (
            await store.UpdateTimeJobAsync(
                new JobExecutionState
                {
                    JobId = rootClaim.Id,
                    FunctionName = rootClaim.Function,
                    ClaimOwner = rootClaim.Lease.Holder!,
                    ClaimGeneration = rootClaim.Lease.Generation,
                    Type = JobType.TimeJob,
                }.SetProperty(x => x.Status, JobStatus.Failed),
                AbortToken
            )
        )
            .Should()
            .Be(1);
        await store.ReleaseWorkflowCompletionAsync(workflowId, AbortToken);
        var compClaim1 = (await store.AcquireImmediateTimeJobsAsync([completionId], AbortToken)).Single();
        await store.CompleteWorkflowAsync(
            JobsLeaseTables.TimeJob(compClaim1.Id, compClaim1.Lease.Generation),
            workflowId,
            AbortToken
        );

        var undoId = (
            await store.GetWorkflowCompensationsAsync(
                workflowId,
                failedOnly: false,
                limit: 10,
                cancellationToken: AbortToken
            )
        )
            .Single()
            .UndoJobId!.Value;
        var undoClaim = (await store.AcquireImmediateTimeJobsAsync([undoId], AbortToken)).Single();
        (
            await store.UpdateTimeJobAsync(
                new JobExecutionState
                {
                    JobId = undoClaim.Id,
                    FunctionName = undoClaim.Function,
                    ClaimOwner = undoClaim.Lease.Holder!,
                    ClaimGeneration = undoClaim.Lease.Generation,
                    Type = JobType.TimeJob,
                }.SetProperty(x => x.Status, JobStatus.Failed),
                AbortToken
            )
        )
            .Should()
            .Be(1);
        await store.ReleaseWorkflowCompletionAsync(workflowId, AbortToken);
        var compClaim2 = (await store.AcquireImmediateTimeJobsAsync([completionId], AbortToken)).Single();
        await store.CompleteWorkflowAsync(
            JobsLeaseTables.TimeJob(compClaim2.Id, compClaim2.Lease.Generation),
            workflowId,
            AbortToken
        );

        var currentWorkflow = await store.GetWorkflowAsync(workflowId, AbortToken);
        currentWorkflow.Should().NotBeNull();
        currentWorkflow!.Status.Should().Be(JobWorkflowStatus.CompensationFailed);
        var failedRevision = currentWorkflow.Revision;

        using var client = JobsDashboardHttpHost.Client(app);
        var viewer = await JobsDashboardHttpHost.SignInAsync(client, "viewer", AbortToken);
        var ops = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        // Payload policy protects undo job arguments identically to forward jobs.
        using var viewerPayload = await JobsDashboardHttpHost.GetAsync(
            client,
            _PayloadPath(undoId),
            viewer,
            AbortToken
        );
        viewerPayload.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewerPayload.Content.ReadAsStringAsync(AbortToken)).Should().NotContain(_Secret);

        using var opsPayload = await JobsDashboardHttpHost.GetAsync(client, _PayloadPath(undoId), ops, AbortToken);
        opsPayload.StatusCode.Should().Be(HttpStatusCode.OK);
        (await opsPayload.Content.ReadAsStringAsync(AbortToken)).Should().Contain(_Secret);

        // Workflow read routes never leak undo or step payloads, even to operators.
        const string api = JobsDashboardHttpHost.Api;
        foreach (
            var path in new[]
            {
                $"{api}/workflows",
                $"{api}/workflows?status=CompensationFailed",
                $"{api}/workflows/{workflowId}",
                $"{api}/workflows/{workflowId}/compensations",
                $"{api}/workflows/{workflowId}/events",
                "/headless/api/needs-you",
            }
        )
        {
            using var response = await JobsDashboardHttpHost.GetAsync(client, path, ops, AbortToken);
            var text = await _OkBodyAsync(response, path);
            text.Should().NotContain(_Secret, "{0} must never carry payloads", path);
        }

        // Viewer is refused operator repair shell commands with 403 and zero operator log entries.
        using var viewerRepair = await JobsDashboardHttpHost.PostAsync(
            client,
            $"{JobsDashboardHttpHost.Commands}/jobs.resolve-workflow",
            new
            {
                ids = new[] { workflowId.ToString("D") },
                arguments = new { expectedRevision = failedRevision },
                reason = "viewer attempt",
                confirmed = true,
            },
            viewer,
            AbortToken
        );
        viewerRepair.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        _log.Entries.Should().BeEmpty();

        // Stale revision from operator returns 409 Conflict and writes zero operator log entries.
        using var staleResolve = await JobsDashboardHttpHost.PostAsync(
            client,
            $"{JobsDashboardHttpHost.Commands}/jobs.resolve-workflow",
            new
            {
                ids = new[] { workflowId.ToString("D") },
                arguments = new { expectedRevision = 1 },
                reason = "stale revision",
                confirmed = true,
            },
            ops,
            AbortToken
        );
        staleResolve.StatusCode.Should().Be(HttpStatusCode.Conflict);
        _log.Entries.Should().BeEmpty();

        // Valid revision from operator executes through the shell command, binds the signed-in principal as Actor,
        // transitions to Resolved, records one operator log entry, and emits the workflow change on the Revision scale.
        using var okResolve = await JobsDashboardHttpHost.PostAsync(
            client,
            $"{JobsDashboardHttpHost.Commands}/jobs.resolve-workflow",
            new
            {
                ids = new[] { workflowId.ToString("D") },
                arguments = new { expectedRevision = failedRevision },
                reason = "finance accepted risk",
                confirmed = true,
            },
            ops,
            AbortToken
        );
        var okBody = await _OkBodyAsync(okResolve, "resolve");
        okBody.Should().Contain("\"done\"");
        okBody.Should().NotContain(_Secret);

        var logEntry = _log.Entries.Should().ContainSingle().Subject;
        logEntry.Actor.Should().Be("ops");
        logEntry.CommandId.Should().Be("jobs.resolve-workflow");
        logEntry.Done.Should().Be(1);
        logEntry.Reason.Should().Be("finance accepted risk");

        var events = await _Store(app).GetWorkflowEventsAsync(workflowId, null, 20, null, false, AbortToken);
        events.Should().NotBeNull();
        events!.Should().Contain(e => e.Kind == JobWorkflowEventKind.WorkflowResolved && e.Actor == "ops");
    }

    [Fact]
    public async Task should_preserve_committed_repair_outcome_when_post_commit_readback_throws()
    {
        var workflowId = Guid.NewGuid();
        var reader = Substitute.For<IJobsDashboardReader>();
        var writer = Substitute.For<IJobsDashboardWriter>();
        var scheduler = Substitute.For<IJobsHostScheduler>();
        var eventPublisher = Substitute.For<IDashboardEventPublisher>();
        var logger = Microsoft.Extensions.Logging.Abstractions.NullLogger<JobsChangePublisher>.Instance;
        await using var changePublisher = new JobsChangePublisher(reader, eventPublisher, _time, logger);

        var readCalls = 0;
        reader
            .GetWorkflowAsync(workflowId, AbortToken)
            .Returns(_ =>
            {
                readCalls++;
                if (readCalls == 1)
                {
                    return Task.FromResult<JobWorkflowRun?>(
                        new JobWorkflowRun
                        {
                            Id = workflowId,
                            Name = "readback-timeout",
                            RootFunction = "orders.reserve",
                            Status = JobWorkflowStatus.CompensationFailed,
                            Revision = 3,
                            CreatedAt = _time.GetUtcNow(),
                            StepCounts = new Dictionary<JobStatus, int> { [JobStatus.Failed] = 1 },
                            CompensationStepCounts = new Dictionary<JobStatus, int> { [JobStatus.Failed] = 1 },
                            FailedCompensationJobIds = [Guid.NewGuid()],
                            TotalFailedCompensationCount = 1,
                            AvailableActions = JobWorkflowActions.Resolve,
                        }
                    );
                }

                throw new TimeoutException("Simulated post-commit readback timeout.");
            });

        writer
            .ResolveWorkflowAsync(workflowId, Arg.Any<JobWorkflowRepair>(), AbortToken)
            .Returns(Task.FromResult(true));

        var commands = new JobsCommands("jobs", reader, writer, scheduler, changePublisher, _time);
        var identity = new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, "ops")],
            authenticationType: "Test"
        );
        var request = new DashboardCommandRequest
        {
            CommandId = commands.ResolveWorkflowId,
            Ids = [workflowId.ToString("D")],
            Arguments = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                [JobsCommands.ExpectedRevisionArgument] = JsonDocument.Parse("3").RootElement.Clone(),
            },
            Reason = "accepted risk",
            Channel = DashboardChannels.Ui,
            User = new System.Security.Claims.ClaimsPrincipal(identity),
        };

        var result = await commands.ExecuteAsync(request, AbortToken);

        result.Refusal.Should().BeNull();
        result.Rows.Should().ContainSingle().Which.Outcome.Should().Be(DashboardRowOutcome.Done);
        readCalls.Should().Be(2);
    }

    [Fact]
    public async Task should_block_workflow_repair_when_disabled_in_dashboard_command_settings()
    {
        await using var app = await JobsDashboardHttpHost.StartAsync(
            _time,
            _log,
            AbortToken,
            configureDashboard: dashboard => dashboard.Contributions(c => c.Disable("jobs.resolve-workflow"))
        );

        var now = _time.GetUtcNow();
        var workflowId = Guid.NewGuid();
        var completionId = Guid.NewGuid();
        var store = _Store(app);
        await store.AddWorkflowAsync(
            new JobWorkflowInstanceEntity
            {
                Id = workflowId,
                Name = "disabled-cmd-wf",
                RootFunction = "orders.reserve",
                Status = JobWorkflowStatus.CompensationFailed,
                Revision = 2,
                CreatedAt = now,
                ChangedAt = now.UtcDateTime,
            },
            new TimeJobEntity
            {
                Id = workflowId,
                WorkflowId = workflowId,
                Function = "orders.reserve",
                Status = JobStatus.Failed,
                CreatedAt = now,
                UpdatedAt = now,
                ExecutionTime = now.UtcDateTime,
            },
            new TimeJobEntity
            {
                Id = completionId,
                WorkflowId = workflowId,
                Function = JobContract.WorkflowCompletionFunction,
                Status = JobStatus.Succeeded,
                CreatedAt = now,
                UpdatedAt = now,
                ExecutionTime = now.UtcDateTime,
            },
            [],
            deadlineDuration: null,
            seeder: null,
            AbortToken
        );

        using var client = JobsDashboardHttpHost.Client(app);
        var ops = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        using var disabled = await JobsDashboardHttpHost.PostAsync(
            client,
            $"{JobsDashboardHttpHost.Commands}/jobs.resolve-workflow",
            new
            {
                ids = new[] { workflowId.ToString("D") },
                arguments = new { expectedRevision = 2 },
                reason = "should be blocked",
                confirmed = true,
            },
            ops,
            AbortToken
        );

        disabled.StatusCode.Should().Be(HttpStatusCode.NotFound);
        _log.Entries.Should().BeEmpty();
        (await store.GetWorkflowStatusAsync(workflowId, AbortToken)).Should().Be(JobWorkflowStatus.CompensationFailed);
    }

    [Fact]
    public async Task should_retry_eligible_failed_workflow_via_shell_command_and_enforce_permissions_and_revision()
    {
        await using var app = await _StartAsync(payloadPolicy: null);
        var store = _Store(app);
        var now = _time.GetUtcNow();
        var workflowId = Guid.NewGuid();
        var completionId = Guid.NewGuid();

        await store.AddWorkflowAsync(
            new JobWorkflowInstanceEntity
            {
                Id = workflowId,
                Name = "dashboard-retry-wf",
                RootFunction = "orders.reserve",
                Status = JobWorkflowStatus.Failed,
                EndReason = JobWorkflowEndReason.Failure,
                Revision = 2,
                CreatedAt = now,
                CompletedAt = now,
                PurgeAfter = now.AddDays(7),
                ChangedAt = now.UtcDateTime,
            },
            new TimeJobEntity
            {
                Id = workflowId,
                WorkflowId = workflowId,
                Function = "orders.reserve",
                Status = JobStatus.Failed,
                Request = _Request(),
                CreatedAt = now,
                UpdatedAt = now,
                ExecutionTime = now.UtcDateTime,
                AuthoredExecutionTime = now.UtcDateTime,
            },
            new TimeJobEntity
            {
                Id = completionId,
                WorkflowId = workflowId,
                Function = JobContract.WorkflowCompletionFunction,
                Status = JobStatus.Succeeded,
                CreatedAt = now,
                UpdatedAt = now,
                ExecutionTime = now.UtcDateTime,
            },
            [],
            deadlineDuration: null,
            seeder: null,
            AbortToken
        );

        var seededRevision = (await store.GetWorkflowAsync(workflowId, AbortToken))!.Revision;

        using var client = JobsDashboardHttpHost.Client(app);
        var viewer = await JobsDashboardHttpHost.SignInAsync(client, "viewer", AbortToken);
        var ops = await JobsDashboardHttpHost.SignInAsync(client, "ops", AbortToken);

        // Detail endpoint advertises "retry" in availableActions and hides payloads.
        using var detailResp = await JobsDashboardHttpHost.GetAsync(
            client,
            $"{JobsDashboardHttpHost.Api}/workflows/{workflowId:D}",
            ops,
            AbortToken
        );
        var detailBody = await _OkBodyAsync(detailResp, "workflow detail");
        detailBody.Should().Contain("\"retry\"");
        detailBody.Should().NotContain(_Secret);

        // Viewer is refused with 403 and writes no operator log entry.
        using var viewerRetry = await JobsDashboardHttpHost.PostAsync(
            client,
            $"{JobsDashboardHttpHost.Commands}/jobs.retry-workflow",
            new
            {
                ids = new[] { workflowId.ToString("D") },
                arguments = new { expectedRevision = seededRevision },
                reason = "viewer attempt",
                confirmed = true,
            },
            viewer,
            AbortToken
        );
        viewerRetry.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        _log.Entries.Should().BeEmpty();

        // Stale revision returns 409 Conflict and writes no operator log entry.
        using var staleRetry = await JobsDashboardHttpHost.PostAsync(
            client,
            $"{JobsDashboardHttpHost.Commands}/jobs.retry-workflow",
            new
            {
                ids = new[] { workflowId.ToString("D") },
                arguments = new { expectedRevision = seededRevision + 99 },
                reason = "stale revision",
                confirmed = true,
            },
            ops,
            AbortToken
        );
        staleRetry.StatusCode.Should().Be(HttpStatusCode.Conflict);
        _log.Entries.Should().BeEmpty();

        // Valid revision executes retry, records operator log entry, emits WorkflowRetried event, returns Running.
        using var okRetry = await JobsDashboardHttpHost.PostAsync(
            client,
            $"{JobsDashboardHttpHost.Commands}/jobs.retry-workflow",
            new
            {
                ids = new[] { workflowId.ToString("D") },
                arguments = new { expectedRevision = seededRevision },
                reason = "gateway restored",
                confirmed = true,
            },
            ops,
            AbortToken
        );
        var okBody = await _OkBodyAsync(okRetry, "retry");
        okBody.Should().Contain("\"done\"");
        okBody.Should().NotContain(_Secret);

        var logEntry = _log.Entries.Should().ContainSingle().Subject;
        logEntry.Actor.Should().Be("ops");
        logEntry.CommandId.Should().Be("jobs.retry-workflow");
        logEntry.Done.Should().Be(1);
        logEntry.Reason.Should().Be("gateway restored");

        var after = await store.GetWorkflowAsync(workflowId, AbortToken);
        after!.Status.Should().Be(JobWorkflowStatus.Running);
        after.Revision.Should().Be(seededRevision + 1);
        after.EndReason.Should().BeNull();
        after.PurgeAfter.Should().BeNull();
        after.AvailableActions.HasFlag(JobWorkflowActions.Retry).Should().BeFalse();

        var events = await store.GetWorkflowEventsAsync(workflowId, null, 20, null, false, AbortToken);
        events.Should().NotBeNull();
        events!
            .Should()
            .Contain(e =>
                e.Kind == JobWorkflowEventKind.WorkflowRetried
                && string.Equals(e.Actor, "ops", StringComparison.Ordinal)
                && string.Equals(e.Reason, "gateway restored", StringComparison.Ordinal)
            );
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("PrivacyOfficers", true)]
    [InlineData("  ", false)]
    public void should_accept_an_empty_or_named_payload_policy_and_refuse_white_space(string? policy, bool valid)
    {
        // when
        var result = new JobsDashboardOptionsValidator().Validate(new JobsDashboardOptions { PayloadPolicy = policy });

        // then: white space names no host policy, so it fails at startup rather than on every request
        result
            .Errors.Exists(static e =>
                string.Equals(e.PropertyName, nameof(JobsDashboardOptions.PayloadPolicy), StringComparison.Ordinal)
            )
            .Should()
            .Be(!valid);
    }

    private Task<WebApplication> _StartAsync(string? payloadPolicy) =>
        JobsDashboardHttpHost.StartAsync(_time, _log, AbortToken, configure: services =>
        {
            services.AddAuthorizationBuilder().AddPolicy(_NobodyPolicy, policy => policy.RequireRole("privacy"));
            services.Configure<JobsDashboardOptions>(options => options.PayloadPolicy = payloadPolicy);
            services.AddSingleton<IDashboardEventPublisher>(_published);
        });

    private async Task<TimeJobEntity> _StoreRunAsync(WebApplication app)
    {
        var job = JobsModuleNode.FailedJob(_time.GetUtcNow());
        job.Request = _Request();
        job.CorrelationId = _CorrelationId;
        await _Store(app).AddTimeJobsAsync([job], AbortToken);

        return job;
    }

    private static byte[] _Request() => Encoding.UTF8.GetBytes($$"""{"nationalId":"{{_Secret}}"}""");

    private static IJobPersistenceProvider<TimeJobEntity, CronJobEntity> _Store(WebApplication app) =>
        app.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

    private static string _PayloadPath(Guid runId) => $"/headless/api/payload?module=jobs&kind=run&id={runId}";

    private static async Task<string> _OkBodyAsync(HttpResponseMessage response, string path)
    {
        var body = await response.Content.ReadAsStringAsync(AbortToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK, "{0} answered {1}", path, body);

        return body;
    }

    private static async Task<bool> _CanReadPayloadAsync(HttpClient client, string cookie)
    {
        using var response = await JobsDashboardHttpHost.GetAsync(
            client,
            "/headless/api/auth/info",
            cookie,
            AbortToken
        );
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var info = await JobsDashboardHttpHost.ReadAsync(response, AbortToken);

        return info.GetProperty("modules")
            .GetProperty(JobsDashboardOptions.ModuleId)
            .GetProperty("canReadPayload")
            .GetBoolean();
    }
}
