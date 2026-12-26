// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Reliability;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Workflows;

public sealed class JobDecisionTests : TestBase
{
    private sealed record DecideArgs(string OrderId);

    private sealed record StepArgs(string Name);

    private sealed record FallbackArgs(string OrderId);

    private sealed class NoArgJob : IJob
    {
        public ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }

    private static readonly JobDecisionPath _Approve = new("approve");
    private static readonly JobDecisionPath _Reject = new("reject");
    private static readonly JobDecisionPath _Done = new("done");
    private static readonly JobStepKey<string> _OutputKey = new("decision.out", "v1");

    [Fact]
    public void decision_path_validates_name_uses_ordinal_equality_and_has_no_implicit_string_conversion()
    {
        var lower = new JobDecisionPath("approve");
        var lowerCopy = new JobDecisionPath("approve");
        var upper = new JobDecisionPath("Approve");

        lower.Name.Should().Be("approve");
        lower.ToString().Should().Be("approve");
        lower.Should().Be(lowerCopy);
        lower.GetHashCode().Should().Be(lowerCopy.GetHashCode());
        lower.Should().NotBe(upper);
        typeof(JobDecisionPath).IsEnum.Should().BeFalse();

        // No implicit conversion between JobDecisionPath and string in either direction.
        var implicitOps = typeof(JobDecisionPath)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(static m => string.Equals(m.Name, "op_Implicit", StringComparison.Ordinal))
            .ToArray();
        implicitOps.Should().BeEmpty();

        var invalidNames = new[]
        {
            "",
            "   ",
            " approve",
            "approve ",
            "bad\nname",
            "bad\0name",
            new string('a', JobContract.NameMaxLength + 1),
            "bad\uD800surrogate",
        };

        foreach (var invalid in invalidNames)
        {
            var act = () => new JobDecisionPath(invalid);
            act.Should().Throw<ArgumentException>($"name '{invalid}' must be rejected");
        }
    }

    [Fact]
    public void decide_returns_decider_node_supports_catch_all_then_overloads_and_empty_paths()
    {
        var dueAt = new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);
        var builder = JobWorkflow.Named("risk-decision").Start(new DecideArgs("ord-1"));

        var decider = builder.Root;
        var returned = decider.Decide(paths =>
        {
            paths
                .Path(_Approve, p => p.Then(new StepArgs("charge")).Then(new StepArgs("ship"), dueAt))
                .Path(_Reject, p => p.Then<NoArgJob>(dueAt).Then<NoArgJob>())
                .Path(_Done);
        });

        returned.Should().BeSameAs(decider);
        returned.Catch(new FallbackArgs("ord-1"));

        var workflow = builder.Build();
        workflow.Root.OnFailure.Should().NotBeNull();
        workflow.Root.DecisionPaths.Should().HaveCount(3);
        workflow.Root.DecisionPaths[0].Path.Should().Be(_Approve);
        workflow.Root.DecisionPaths[0].Root.Should().NotBeNull();
        workflow.Root.DecisionPaths[0].Root!.DecisionPath.Should().Be("approve");
        workflow.Root.DecisionPaths[0].Root!.OnSuccess.Should().NotBeNull();
        workflow.Root.DecisionPaths[0].Root!.OnSuccess!.DecisionPath.Should().BeNull();
        workflow.Root.DecisionPaths[0].Root!.OnSuccess!.ScheduledAt.Should().Be(dueAt);

        workflow.Root.DecisionPaths[1].Path.Should().Be(_Reject);
        workflow.Root.DecisionPaths[1].Root!.JobType.Should().Be<NoArgJob>();
        workflow.Root.DecisionPaths[1].Root!.ScheduledAt.Should().Be(dueAt);
        workflow.Root.DecisionPaths[1].Root!.OnSuccess!.JobType.Should().Be<NoArgJob>();

        workflow.Root.DecisionPaths[2].Path.Should().Be(_Done);
        workflow.Root.DecisionPaths[2].Root.Should().BeNull();
        workflow.Depth.Should().Be(3);
    }

    [Fact]
    public void builder_rejects_duplicate_empty_mixed_and_post_close_decision_declarations()
    {
        // Duplicate path name (including empty path duplicate) rejected immediately.
        var dup = JobWorkflow.Start(new DecideArgs("1"));
        var dupAct = () =>
            dup.Root.Decide(paths =>
            {
                paths.Path(_Approve, p => p.Then(new StepArgs("a"))).Path(_Approve);
            });
        dupAct.Should().Throw<InvalidOperationException>();

        // Ordinal case distinction is allowed ("Approve" vs "approve").
        var caseDistinct = JobWorkflow.Start(new DecideArgs("1"));
        caseDistinct.Root.Decide(paths =>
        {
            paths
                .Path(new JobDecisionPath("approve"), p => p.Then(new StepArgs("lower")))
                .Path(new JobDecisionPath("Approve"), p => p.Then(new StepArgs("upper")));
        });
        caseDistinct.Build().Root.DecisionPaths.Should().HaveCount(2);

        // Empty Decide block rejected.
        var emptyDecide = JobWorkflow.Start(new DecideArgs("1"));
        var emptyDecideAct = () => emptyDecide.Root.Decide(_ => { });
        emptyDecideAct.Should().Throw<InvalidOperationException>();

        // Path callback that adds no step rejected.
        var emptyCallback = JobWorkflow.Start(new DecideArgs("1"));
        var emptyCallbackAct = () => emptyCallback.Root.Decide(paths => paths.Path(_Approve, _ => { }));
        emptyCallbackAct.Should().Throw<InvalidOperationException>();

        // Combining Then with Decide rejected.
        var thenThenDecide = JobWorkflow.Start(new DecideArgs("1"));
        thenThenDecide.Root.Then(new StepArgs("next"));
        var thenDecideAct = () => thenThenDecide.Root.Decide(paths => paths.Path(_Done));
        thenDecideAct.Should().Throw<InvalidOperationException>();

        // Combining Decide with Then rejected.
        var decideThenThen = JobWorkflow.Start(new DecideArgs("1"));
        decideThenThen.Root.Decide(paths => paths.Path(_Done));
        var decideThenAct = () => decideThenThen.Root.Then(new StepArgs("next"));
        decideThenAct.Should().Throw<InvalidOperationException>();

        // Combining Decide with FanOut rejected.
        var decideThenFanOut = JobWorkflow.Start(new DecideArgs("1"));
        decideThenFanOut.Root.Decide(paths => paths.Path(_Done));
        var decideFanOutAct = () => decideThenFanOut.Root.FanOut(b => b.Add(new StepArgs("b1")));
        decideFanOutAct.Should().Throw<InvalidOperationException>();

        // Captured JobDecisionPathsBuilder and JobDecisionPathBuilder reject mutation after close.
        JobDecisionPathsBuilder? capturedPaths = null;
        JobDecisionPathBuilder? capturedPath = null;
        var closedBuilder = JobWorkflow.Start(new DecideArgs("1"));
        closedBuilder.Root.Decide(paths =>
        {
            capturedPaths = paths;
            paths.Path(_Approve, p =>
            {
                capturedPath = p;
                p.Then(new StepArgs("a"));
            });
        });

        var mutatePathsAct = () => capturedPaths!.Path(_Done);
        mutatePathsAct.Should().Throw<InvalidOperationException>();
        var mutatePathAct = () => capturedPath!.Then(new StepArgs("b"));
        mutatePathAct.Should().Throw<InvalidOperationException>();

        // Unjoined FanOut inside a decision path fails Build().
        var unjoinedFanOut = JobWorkflow.Start(new DecideArgs("1"));
        unjoinedFanOut.Root.Decide(paths =>
        {
            paths.Path(_Approve, p =>
            {
                p.Then(new StepArgs("prep")).FanOut(b => b.Add(new StepArgs("b1")));
            });
        });
        var buildUnjoined = () => unjoinedFanOut.Build();
        buildUnjoined.Should().Throw<InvalidOperationException>();

        // Duplicate output key across two decision paths fails Build().
        var dupOutput = JobWorkflow.Start(new DecideArgs("1"));
        dupOutput.Root.Decide(paths =>
        {
            paths
                .Path(_Approve, p => p.Then(new StepArgs("a")).Named(_OutputKey))
                .Path(_Reject, p => p.Then(new StepArgs("b")).Named(_OutputKey));
        });
        var buildDupOutput = () => dupOutput.Build();
        buildDupOutput.Should().Throw<InvalidOperationException>();

        // Obsolete DateTime overloads exist with [Obsolete(..., error: true)] and throw NotSupportedException at runtime.
        var dtMethods = typeof(JobDecisionPathBuilder)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(static m =>
                string.Equals(m.Name, nameof(JobDecisionPathBuilder.Then), StringComparison.Ordinal)
                && m.GetParameters().Any(static p => p.ParameterType == typeof(DateTime))
            )
            .ToArray();
        dtMethods.Should().HaveCount(2);
        foreach (var method in dtMethods)
        {
            var obsolete = method.GetCustomAttribute<ObsoleteAttribute>();
            obsolete.Should().NotBeNull();
            obsolete!.IsError.Should().BeTrue();
        }
    }

    [Fact]
    public void context_guards_require_forward_workflow_step_for_set_result_and_decider_node_for_decide()
    {
        // Standalone time job (workflowId: null): SetResult and Decide both throw InvalidOperationException.
        using (
            var standaloneSetAttempt = new JobAttemptState(
                Guid.NewGuid(),
                JobType.TimeJob,
                workflowId: null,
                claimGeneration: 1,
                resultName: null,
                resultVersion: null,
                maxValueBytes: 1024,
                (value, type) =>
                    JobsValueSerialization.Serialize(value, type, JobsRequestSerializationOptions.Default, 1024)
            )
        )
        {
            var ctx = new JobContext { FunctionName = "standalone.fn", AttemptState = standaloneSetAttempt };
            var act = () => ctx.SetResult(_OutputKey, "val");
            act.Should().Throw<InvalidOperationException>().WithMessage("*workflow step*");
        }

        using (
            var standaloneDecideAttempt = new JobAttemptState(
                Guid.NewGuid(),
                JobType.TimeJob,
                workflowId: null,
                claimGeneration: 1,
                resultName: null,
                resultVersion: null,
                maxValueBytes: 1024,
                (value, type) =>
                    JobsValueSerialization.Serialize(value, type, JobsRequestSerializationOptions.Default, 1024)
            )
        )
        {
            var ctx = new JobContext { FunctionName = "standalone.fn", AttemptState = standaloneDecideAttempt };
            var act = () => ctx.Decide(_Approve);
            act.Should().Throw<InvalidOperationException>().WithMessage("*forward workflow*");
        }

        // Cron occurrence: SetResult and Decide both throw InvalidOperationException.
        using (
            var cronSetAttempt = new JobAttemptState(
                Guid.NewGuid(),
                JobType.CronJobOccurrence,
                workflowId: null,
                claimGeneration: 1,
                resultName: null,
                resultVersion: null,
                maxValueBytes: 1024,
                (value, type) =>
                    JobsValueSerialization.Serialize(value, type, JobsRequestSerializationOptions.Default, 1024)
            )
        )
        {
            var ctx = new JobContext
            {
                FunctionName = "cron.fn",
                Type = JobType.CronJobOccurrence,
                AttemptState = cronSetAttempt,
            };
            var act = () => ctx.SetResult(_OutputKey, "val");
            act.Should().Throw<InvalidOperationException>().WithMessage("*workflow step*");
        }

        using (
            var cronDecideAttempt = new JobAttemptState(
                Guid.NewGuid(),
                JobType.CronJobOccurrence,
                workflowId: null,
                claimGeneration: 1,
                resultName: null,
                resultVersion: null,
                maxValueBytes: 1024,
                (value, type) =>
                    JobsValueSerialization.Serialize(value, type, JobsRequestSerializationOptions.Default, 1024)
            )
        )
        {
            var ctx = new JobContext
            {
                FunctionName = "cron.fn",
                Type = JobType.CronJobOccurrence,
                AttemptState = cronDecideAttempt,
            };
            var act = () => ctx.Decide(_Approve);
            act.Should().Throw<InvalidOperationException>().WithMessage("*forward workflow*");
        }

        // Non-decider workflow step: Decide throws InvalidOperationException and records fatal verdict.
        using var nonDeciderAttempt = new JobAttemptState(
            Guid.NewGuid(),
            JobType.TimeJob,
            workflowId: Guid.NewGuid(),
            claimGeneration: 1,
            resultName: null,
            resultVersion: null,
            maxValueBytes: 1024,
            (value, type) =>
                JobsValueSerialization.Serialize(value, type, JobsRequestSerializationOptions.Default, 1024),
            declaredDecisionPaths: null
        );
        var nonDeciderContext = new JobContext
        {
            FunctionName = "wf.step",
            WorkflowId = nonDeciderAttempt.WorkflowId,
            AttemptState = nonDeciderAttempt,
        };

        var nonDeciderAct = () => nonDeciderContext.Decide(_Approve);
        nonDeciderAct.Should().Throw<InvalidOperationException>().WithMessage("*not a decider*");
        nonDeciderAttempt.FatalVerdict.Should().NotBeNull();
        nonDeciderAttempt.FatalVerdict!.FailureFingerprint.Should().Be(JobFailureFingerprints.InvalidDecision);

        // Decider workflow step: JobContext<TArgs> copy constructor shares AttemptState and DecisionPath.
        using var deciderAttempt = new JobAttemptState(
            Guid.NewGuid(),
            JobType.TimeJob,
            workflowId: Guid.NewGuid(),
            claimGeneration: 1,
            resultName: null,
            resultVersion: null,
            maxValueBytes: 1024,
            (value, type) =>
                JobsValueSerialization.Serialize(value, type, JobsRequestSerializationOptions.Default, 1024),
            declaredDecisionPaths: ["approve", "reject"]
        );
        var baseContext = new JobContext
        {
            FunctionName = "wf.decider",
            WorkflowId = deciderAttempt.WorkflowId,
            DecisionPath = "outer-path",
            AttemptState = deciderAttempt,
        };
        var typedContext = new JobContext<DecideArgs>(baseContext, new DecideArgs("ord-1"));
        typedContext.DecisionPath.Should().Be("outer-path");
        typedContext.Decide(_Approve);
        deciderAttempt.SelectedDecisionPath.Should().Be("approve");
        // Idempotent repeat of the same path succeeds.
        typedContext.Decide(new JobDecisionPath("approve"));
        deciderAttempt.SelectedDecisionPath.Should().Be("approve");
        // Conflicting second choice fails fatally.
        var conflictAct = () => typedContext.Decide(_Reject);
        conflictAct.Should().Throw<InvalidOperationException>();
        deciderAttempt.FatalVerdict!.FailureFingerprint.Should().Be(JobFailureFingerprints.InvalidDecision);
    }

    [Fact]
    public async Task enqueue_enforces_max_decision_paths_and_rejects_caller_supplied_decision_metadata()
    {
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<DecisionUnitTestModule>();
                    jobs.ConfigureScheduler(scheduler => scheduler.MaxDecisionPaths = 2);
                    jobs.DisableBackgroundServices();
                });
            })
            .Build();
        await host.StartAsync(AbortToken);

        try
        {
            var scheduler = host.Services.GetRequiredService<IJobScheduler>();
            var manager = host.Services.GetRequiredService<ITimeJobManager<TimeJobEntity>>();

            var tooManyPaths = JobWorkflow.Named("too-many").Start(new DecideArgs("1"));
            tooManyPaths.Root.Decide(paths =>
            {
                paths.Path(_Approve).Path(_Reject).Path(_Done);
            });

            var enqueueAct = () => scheduler.EnqueueAsync(tooManyPaths.Build(), AbortToken);
            await enqueueAct.Should().ThrowAsync<InvalidOperationException>().WithMessage("*decision paths*");

            // Ordinary non-workflow writes reject DecisionPath, DeclaredDecisionPaths, and SelectedDecisionPath.
            var withDecisionPath = () =>
                manager.AddAsync(
                    new TimeJobEntity { Function = "unit.decision.step", DecisionPath = "approve" },
                    AbortToken
                );
            await withDecisionPath.Should().ThrowAsync<InvalidOperationException>();

            var withDeclaredPaths = () =>
                manager.AddAsync(
                    new TimeJobEntity { Function = "unit.decision.step", DeclaredDecisionPaths = ["approve"] },
                    AbortToken
                );
            await withDeclaredPaths.Should().ThrowAsync<InvalidOperationException>();

            var withSelectedPath = () =>
                manager.AddAsync(
                    new TimeJobEntity { Function = "unit.decision.step", SelectedDecisionPath = "approve" },
                    AbortToken
                );
            await withSelectedPath.Should().ThrowAsync<InvalidOperationException>();

            // Ordinary edits also reject caller-supplied DecisionPath and DeclaredDecisionPaths.
            var ordinary = await manager.AddAsync(
                new TimeJobEntity
                {
                    Function = "unit.decision.step",
                    ScheduledAt = host.Services.GetRequiredService<TimeProvider>().GetUtcNow().AddHours(1),
                },
                AbortToken
            );
            ordinary.DecisionPath = "approve";
            var editDecisionPath = await manager.UpdateAsync(ordinary, AbortToken);
            editDecisionPath.IsSucceeded.Should().BeFalse();
            editDecisionPath.Exception.Should().BeOfType<InvalidOperationException>();

            ordinary.DecisionPath = null;
            ordinary.DeclaredDecisionPaths = ["approve"];
            var editDeclaredPaths = await manager.UpdateAsync(ordinary, AbortToken);
            editDeclaredPaths.IsSucceeded.Should().BeFalse();
            editDeclaredPaths.Exception.Should().BeOfType<InvalidOperationException>();

            ordinary.DeclaredDecisionPaths = null;
            ordinary.RunCondition = RunCondition.OnDecision;
            var editOnDecision = await manager.UpdateAsync(ordinary, AbortToken);
            editOnDecision.IsSucceeded.Should().BeFalse();
            editOnDecision.Exception.Should().BeOfType<InvalidOperationException>();

            var addOnDecision = () =>
                manager.AddAsync(
                    new TimeJobEntity
                    {
                        Function = "unit.decision.step",
                        RunCondition = RunCondition.OnDecision,
                        ScheduledAt = host.Services.GetRequiredService<TimeProvider>().GetUtcNow().AddHours(1),
                    },
                    AbortToken
                );
            await addOnDecision.Should().ThrowAsync<InvalidOperationException>();
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void built_decision_paths_are_immutable_and_mixed_then_handles_extend_the_tail()
    {
        var approve = new JobDecisionPath("approve");
        var reject = new JobDecisionPath("reject");

        var builder = JobWorkflow.Named("mixed-then").Start(new DecideArgs("o1"));
        builder.Root.Decide(paths =>
        {
            paths
                .Path(approve, p =>
                {
                    var first = p.Then(new StepArgs("a1")).Named("a1");
                    first.Then(new StepArgs("a2")).Named("a2");
                    p.Then(new StepArgs("a3")).Named("a3");
                })
                .Path(reject);
        });

        var workflow = builder.Build();
        var approveRoot = workflow.Root.DecisionPaths[0].Root!;
        approveRoot.StepName.Should().Be("a1");
        approveRoot.OnSuccess!.StepName.Should().Be("a2");
        approveRoot.OnSuccess!.OnSuccess!.StepName.Should().Be("a3");

        // Built DecisionPaths refuses mutation even when cast to IList<JobWorkflowDecisionPath>.
        var asList = (IList<JobWorkflowDecisionPath>)workflow.Root.DecisionPaths;
        var mutate = () => asList[0] = workflow.Root.DecisionPaths[1];
        mutate.Should().Throw<NotSupportedException>();

        // Mixing handles still rejects extending a tail that already declared a nested Decide.
        var nestedBad = JobWorkflow.Named("nested-bad").Start(new DecideArgs("o2"));
        var act = () =>
            nestedBad.Root.Decide(paths =>
            {
                paths.Path(approve, p =>
                {
                    var first = p.Then(new StepArgs("a1"));
                    first.Decide(inner => inner.Path(reject));
                    p.Then(new StepArgs("after-decide"));
                });
            });
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task metadata_only_fenced_write_does_not_persist_selected_decision_path()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        await using var sp = new ServiceCollection()
            .AddSingleton<TimeProvider>(clock)
            .AddHeadlessJobs(static options =>
            {
                options.DisableBackgroundServices();
                options.DisableStartupInitialization();
            })
            .BuildServiceProvider();
        var provider = sp.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var now = clock.GetUtcNow();
        var wfId = Guid.NewGuid();
        var job = new TimeJobEntity
        {
            Id = wfId,
            WorkflowId = wfId,
            Function = "unit.decision.decide",
            Status = JobStatus.Idle,
            ScheduledAt = now.AddSeconds(-1),
            DeclaredDecisionPaths = ["approve"],
        };
        await provider.AddWorkflowAsync(
            new JobWorkflowInstanceEntity
            {
                Id = wfId,
                Name = "meta-only-write",
                RootFunction = "unit.decision.decide",
                Status = JobWorkflowStatus.Running,
            },
            job,
            new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                WorkflowId = wfId,
                Function = JobContract.WorkflowCompletionFunction,
                Status = JobStatus.Idle,
            },
            [],
            deadlineDuration: null,
            seeder: null,
            AbortToken
        );

        var claimed = (await provider.AcquireImmediateTimeJobsAsync([job.Id], AbortToken)).Single();
        var state = new JobExecutionState
        {
            JobId = claimed.Id,
            FunctionName = claimed.Function,
            Type = JobType.TimeJob,
            ClaimGeneration = claimed.Lease.Generation,
            ClaimOwner = claimed.Lease.Holder,
            Status = JobStatus.Succeeded,
        };
        // Only SelectedDecisionPath is in PropertiesToUpdate — Status is NOT updated.
        state.SetProperty(static x => x.SelectedDecisionPath, "approve");

        (await provider.UpdateTimeJobAsync(state, AbortToken)).Should().Be(1);
        var stored = await provider.GetTimeJobByIdAsync(job.Id, AbortToken);
        stored!.Status.Should().Be(JobStatus.InProgress);
        stored.SelectedDecisionPath.Should().BeNull();
    }

    [Fact]
    public async Task in_memory_interrupted_cascade_honors_cancellation_and_preserves_reparented_children()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        await using var sp = new ServiceCollection()
            .AddSingleton<TimeProvider>(clock)
            .AddHeadlessJobs(static options =>
            {
                options.DisableBackgroundServices();
                options.DisableStartupInitialization();
            })
            .BuildServiceProvider();
        var provider = sp.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var now = clock.GetUtcNow();
        var skippedParentId = Guid.NewGuid();
        var activeParentId = Guid.NewGuid();
        var childId = Guid.NewGuid();

        await provider.AddTimeJobsAsync(
            [
                new TimeJobEntity
                {
                    Id = skippedParentId,
                    Function = "unit.decision.decide",
                    Status = JobStatus.Skipped,
                    ExecutedAt = now,
                },
                new TimeJobEntity
                {
                    Id = activeParentId,
                    Function = "unit.decision.decide",
                    Status = JobStatus.Idle,
                    ScheduledAt = now.AddHours(1),
                },
            ],
            AbortToken
        );
        await provider.AddTimeJobsAsync(
            [
                new TimeJobEntity
                {
                    Id = childId,
                    ParentId = skippedParentId,
                    Function = "unit.decision.step",
                    Status = JobStatus.Idle,
                    RunCondition = RunCondition.OnSuccess,
                },
            ],
            AbortToken
        );

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var act = () => provider.FinishInterruptedSkipCascadesAsync(maxBatchSize: 10, cancelled.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();

        // Reparent child to activeParentId before sweep: sweep must leave it Idle.
        var edited = (await provider.GetTimeJobByIdAsync(childId, AbortToken))!;
        edited.ParentId = activeParentId;
        await provider.UpdateTimeJobsAsync([edited], AbortToken);

        (await provider.FinishInterruptedSkipCascadesAsync(maxBatchSize: 10, AbortToken)).Should().Be(0);
        (await provider.GetTimeJobByIdAsync(childId, AbortToken))!.Status.Should().Be(JobStatus.Idle);
    }

    [Fact]
    public void timed_child_gate_sql_avoids_derived_alias_shadowing_on_mapped_decision_columns()
    {
        var mapping = new Headless.Jobs.Infrastructure.TimeJobRelationalMapping(
            Table: "\"time_jobs\"",
            Id: "\"id\"",
            IdIndex: null,
            ClaimableIndex: null,
            Status: "\"status\"",
            Lease: new Headless.Jobs.Infrastructure.JobsLeaseColumns(
                "\"lease_generation\"",
                "\"lease_state\"",
                "\"lease_holder\"",
                "\"lease_expires_at\"",
                "\"lease_takeover_count\""
            ),
            OnNodeDeath: "\"on_node_death\"",
            UpdatedAt: "\"updated_at\"",
            ScheduledAt: "\"scheduled_at\"",
            ParentId: "\"gate_id\"",
            ParentIdIndex: null,
            RunCondition: "\"run_condition\"",
            DecisionPath: "\"gate_selected_decision_path\"",
            SelectedDecisionPath: "\"selected_decision_path\"",
            Function: "\"function\"",
            ChangedAt: "\"changed_at\"",
            JoinId: "\"join_id\"",
            JoinPolicy: "\"join_policy\"",
            JoinIdIndex: null,
            WorkflowId: "\"workflow_id\"",
            WorkflowIdIndex: null,
            CancelRequested: "\"cancel_requested\"",
            CancelRequestedAt: "\"cancel_requested_at\"",
            EligibleAt: "\"eligible_at\"",
            IncompatibleBackoffUntil: "\"incompatible_backoff_until\"",
            AttemptStartedAt: "\"attempt_started_at\"",
            CompensationForStepId: "\"compensation_for_step_id\"",
            CompensationAttemptTimeoutTicks: "\"compensation_attempt_timeout_ticks\"",
            RetryCount: "\"retry_count\"",
            AuthoredScheduledAt: "\"authored_scheduled_at\"",
            SkippedReason: "\"skipped_reason\"",
            FailureFingerprint: "\"failure_fingerprint\"",
            WaitArmedAt: "\"wait_armed_at\""
        );

        var sql = Headless.Jobs.Infrastructure.TimedChildGateSql.Build(mapping, "");

        sql.Should().Contain("AS gate_id_1");
        sql.Should().Contain("AS gate_selected_decision_path_1");
        sql.Should().Contain("gate_parent.gate_id_1 = \"gate_id\"");
        sql.Should().Contain("gate_parent.gate_selected_decision_path_1 = \"gate_selected_decision_path\"");
    }

    private sealed class DecisionUnitTestModule : IJobsModule
    {
        public static void Register(JobsCatalogBuilder catalog)
        {
            catalog.AddFunctions(
                new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
                {
                    ["unit.decision.decide"] = new()
                    {
                        CronExpression = string.Empty,
                        FailurePolicy = static () => new NoRetryFailurePolicy(),
                        Priority = JobPriority.Normal,
                        Delegate = static (_, _, _) => Task.CompletedTask,
                        MaxConcurrency = 0,
                    },
                    ["unit.decision.step"] = new()
                    {
                        CronExpression = string.Empty,
                        FailurePolicy = static () => new NoRetryFailurePolicy(),
                        Priority = JobPriority.Normal,
                        Delegate = static (_, _, _) => Task.CompletedTask,
                        MaxConcurrency = 0,
                    },
                    ["unit.decision.fallback"] = new()
                    {
                        CronExpression = string.Empty,
                        FailurePolicy = static () => new NoRetryFailurePolicy(),
                        Priority = JobPriority.Normal,
                        Delegate = static (_, _, _) => Task.CompletedTask,
                        MaxConcurrency = 0,
                    },
                }
            );

            catalog.AddDescriptors(
                new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
                {
                    ["unit.decision.decide"] = new(
                        "unit.decision.decide",
                        typeof(DecideArgs),
                        string.Empty,
                        JobPriority.Normal,
                        0
                    ),
                    ["unit.decision.step"] = new(
                        "unit.decision.step",
                        typeof(StepArgs),
                        string.Empty,
                        JobPriority.Normal,
                        0
                    ),
                    ["unit.decision.fallback"] = new(
                        "unit.decision.fallback",
                        typeof(FallbackArgs),
                        string.Empty,
                        JobPriority.Normal,
                        0
                    ),
                }
            );
        }
    }
}
