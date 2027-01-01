// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics;
using Headless;
using Headless.Context;
using Headless.Fencing;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Instrumentation;
using Headless.Jobs.Managers;
using Headless.Jobs.Provider;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class JobExecutionTaskHandlerTests : TestBase
{
    private static readonly DateTimeOffset _BaseTime = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    public async Task unsupported_version_releases_before_delegate_and_preserves_descendants(
        int affected,
        bool cachedMismatch
    )
    {
        var registry = JobFunctionRegistryBuilder.Build(
            [],
            [],
            [
                new KeyValuePair<string, JobFunctionDescriptor>(
                    "stable",
                    new("stable", null, "", JobPriority.Normal, 0, "2")
                ),
            ]
        );
        var exhausted = false;
        await using var h = new HandlerHarness(
            registry: registry,
            retryOptions: new JobsRetryOptions
            {
                OnExhausted = (_, _) =>
                {
                    exhausted = true;
                    return Task.CompletedTask;
                },
            }
        );
        var manager = h.Manager;
        manager
            .UpdateTickerAsync(
                Arg.Is<JobExecutionState>(x => x.Status == JobStatus.Idle && x.ReleaseLock),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(affected));

        var ran = false;
        var childRan = false;
        var root = _Node("stable", () => ran = true);
        root.ContractVersion = "1";
        root.RetryCount = 3;
        root.Retries = 1;
        root.TimeJobChildren.Add(_Node("child", () => childRan = true, RunCondition.OnFailure));
        if (cachedMismatch)
        {
            JobsExecutionContext.CacheFunctionReferences(root, registry);
        }

        await h.ExecuteAsync(root);

        ran.Should().BeFalse("unsupported versions must be rejected before request deserialization in the delegate");
        root.ContractVersionError.Should().Contain("Unsupported stored Jobs contract");
        root.ExceptionDetails.Should().BeNull();
        root.ExecutedAt.Should().Be(default);
        root.ContractVersion.Should().Be("1");
        root.RetryCount.Should().Be(3);
        root.Status.Should().Be(JobStatus.Idle);
        root.ReleaseLock.Should().BeTrue();
        exhausted.Should().BeFalse("a node-local version gap must not exhaust the job's retry budget");
        root.LeaseLost.Should().Be(affected == 0);
        childRan.Should().BeFalse();
        await h
            .Manager.Received(1)
            .UpdateTickerAsync(
                Arg.Is<JobExecutionState>(x => x.Status == JobStatus.Idle && x.ReleaseLock),
                CancellationToken.None
            );
        await h.Manager.DidNotReceiveWithAnyArgs().ApplyParentTerminalRunConditionsAsync(default, AbortToken);
        await h.Manager.DidNotReceiveWithAnyArgs().UpdateSkipTimeJobsWithUnifiedContextAsync(default!, AbortToken);
    }

    [Theory]
    [InlineData("1", "2")]
    [InlineData("2", "1")]
    public async Task incompatible_registry_preserves_stored_job_until_compatible_registry_executes(
        string storedVersion,
        string incompatibleVersion
    )
    {
        var time = new FakeTimeProvider();
        var registrations = new ServiceCollection();
        registrations.AddSingleton<TimeProvider>(time);
        registrations.AddHeadlessGuidGenerator();
        await using var services = registrations.BuildServiceProvider();
        var store = new JobsInMemoryPersistenceProvider(services);
        var options = new SchedulerOptionsBuilder();
        var manager = new InternalJobsManager(
            store,
            time,
            Substitute.For<IJobsNotificationHubSender>(),
            new CronScheduleCache(TimeZoneInfo.Utc),
            NullLogger<InternalJobsManager>.Instance,
            JobsRequestSerializationOptions.Default,
            services.GetRequiredService<IGuidGenerator>(),
            services,
            options
        );
        var job = JobsKeyedSchedulingScenarios.Candidate();
        job.ContractVersion = storedVersion;
        job.Retries = 0;
        // Due now, so the immediate acquire below takes it; the shared candidate is scheduled years ahead.
        job.ScheduledAt = time.GetUtcNow();
        (await store.AddTimeJobsAsync([job], AbortToken)).Should().Be(1);
        var invocations = 0;
        var exhausted = false;
        var retryOptions = new JobsRetryOptions
        {
            OnExhausted = (_, _) =>
            {
                exhausted = true;
                return Task.CompletedTask;
            },
        };

        async Task executeOnVersion(string version)
        {
            var claimed = (await store.AcquireImmediateTimeJobsAsync([job.Id], AbortToken)).Single();
            var context = new JobExecutionState
            {
                JobId = claimed.Id,
                FunctionName = claimed.Function,
                ContractVersion = claimed.ContractVersion,
                Type = JobType.TimeJob,
                ScheduledAt = claimed.ScheduledAt!.Value,
                Status = claimed.Status,
                RetryCount = claimed.RetryCount,
                Retries = claimed.Retries,
                ClaimOwner = claimed.Lease.Holder,
                ClaimGeneration = claimed.Lease.Generation,
            };
            var registry = JobFunctionRegistryBuilder.Build(
                [
                    new KeyValuePair<string, JobFunctionRegistration>(
                        job.Function,
                        new()
                        {
                            CronExpression = "",
                            Priority = JobPriority.Normal,
                            MaxConcurrency = 0,
                            Delegate = (_, execution, _) =>
                            {
                                version.Should().Be(storedVersion);
                                execution.ContractVersion.Should().Be(storedVersion);
                                invocations++;
                                return Task.FromResult(Result.Success);
                            },
                        }
                    ),
                ],
                [],
                [
                    new KeyValuePair<string, JobFunctionDescriptor>(
                        job.Function,
                        new(job.Function, null, "", JobPriority.Normal, 0, version)
                    ),
                ]
            );
            JobsExecutionContext.CacheFunctionReferences(context, registry);
            var handler = _CreateHandler(
                services,
                manager,
                registry,
                options: options,
                retryOptions: retryOptions,
                time: time
            );
            await handler.ExecuteTaskAsync(context, isDue: false, cancellationToken: AbortToken);
            context.LeaseLost.Should().BeFalse();
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            await executeOnVersion(incompatibleVersion);
            var pending = (await store.GetTimeJobByIdAsync(job.Id, AbortToken))!;
            pending.Status.Should().Be(JobStatus.Idle);
            pending.Lease.State.Should().NotBe(RowLeaseState.Active);
            pending.ContractVersion.Should().Be(storedVersion);
            pending.Request.Should().Equal(job.Request!);
            pending.RetryCount.Should().Be(0);
            pending.ExecutedAt.Should().BeNull();
            pending.ExceptionMessage.Should().BeNull();
            invocations.Should().Be(0);
            exhausted.Should().BeFalse();
        }

        await executeOnVersion(storedVersion);
        var completed = (await store.GetTimeJobByIdAsync(job.Id, AbortToken))!;
        completed.Status.Should().Be(JobStatus.Succeeded);
        completed.ContractVersion.Should().Be(storedVersion);
        completed.Request.Should().Equal(job.Request!);
        completed.RetryCount.Should().Be(0);
        invocations.Should().Be(1);
        exhausted.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_preserve_parent_child_order_with_or_without_activity(bool activityEnabled)
    {
        var instrumentation = Substitute.For<IJobsInstrumentation>();
        var activityNames = new ConcurrentBag<string>();
        instrumentation
            .StartJobActivity(Arg.Do<string>(activityNames.Add), Arg.Any<JobExecutionState>())
            .Returns(_ => activityEnabled ? new Activity("job-test").Start() : null);

        await using var h = new HandlerHarness(instrumentation: instrumentation);

        var parentStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inProgressStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInProgress = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deferredStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parentCompleted = false;
        var deferredObservedParentCompletion = false;
        var parent = _Job("Parent", RunCondition.InProgress, async (_, _, _) =>
        {
            parentStarted.TrySetResult();
            await inProgressStarted.Task.ConfigureAwait(false);
            parentCompleted = true;

            return Result.Success;
        });
        parent.TimeJobChildren.Add(_Job("Concurrent", RunCondition.InProgress, async (_, _, _) =>
            {
                await parentStarted.Task.ConfigureAwait(false);
                inProgressStarted.TrySetResult();
                await releaseInProgress.Task.WaitAsync(AbortToken).ConfigureAwait(false);

                return Result.Success;
            }));
        parent.TimeJobChildren.Add(_Job("Deferred", RunCondition.OnSuccess, (_, _, _) =>
            {
                deferredObservedParentCompletion = parentCompleted;
                deferredStarted.TrySetResult();
                return Task.FromResult(Result.Success);
            }));

        var execution = h.ExecuteAsync(parent);
        try
        {
            await deferredStarted.Task.Bounded();
            parent.Status.Should().Be(JobStatus.Succeeded);
            execution.IsCompleted.Should().BeFalse("the alongside child is still running");
        }
        finally
        {
            releaseInProgress.TrySetResult();
            await execution.Bounded();
        }

        parentCompleted.Should().BeTrue();
        deferredObservedParentCompletion.Should().BeTrue();
        activityNames
            .Should()
            .OnlyContain(name => string.Equals(name, "job.execute.timejob", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("order-7")]
    [InlineData(null)]
    public async Task should_open_the_causal_scope_of_the_run_around_the_job_body(string? storedCorrelation)
    {
        await using var h = new HandlerHarness();
        CausalContext? observed = null;
        var job = _Node("publishes", () => observed = CausalScope.Current);
        job.CorrelationId = storedCorrelation;

        await h.ExecuteAsync(job);

        var runId = job.JobId.ToString("D");
        observed.Should().Be(new CausalContext(storedCorrelation ?? runId, runId));
        CausalScope.Current.Should().BeNull();
    }

    [Fact]
    public async Task should_keep_the_causal_scope_open_while_the_job_service_scope_disposes()
    {
        await using var h = new HandlerHarness(configureServices: s => s.AddScoped<DisposeTimeCausalProbe>());
        DisposeTimeCausalProbe? probe = null;
        var job = _Job("flushes-on-dispose", RunCondition.OnSuccess, (provider, _, _) =>
        {
            probe = provider.GetRequiredService<DisposeTimeCausalProbe>();
            return Task.FromResult(Result.Success);
        });
        job.CorrelationId = "order-7";

        await h.ExecuteAsync(job);

        // A unit of work that flushes on dispose writes there, so that write must still carry the job's correlation.
        probe!.ObservedOnDispose.Should().Be(new CausalContext("order-7", job.JobId.ToString("D")));
    }

    private sealed class DisposeTimeCausalProbe : IAsyncDisposable
    {
        public CausalContext? ObservedOnDispose { get; private set; }

        public ValueTask DisposeAsync()
        {
            ObservedOnDispose = CausalScope.Current;
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task executes_a_linear_five_deep_chain_in_order()
    {
        // In-memory executor half: the in-process recursion runs every descendant of a five-node chain in
        // parent-before-child order, past the old grandchild-level ceiling.
        await using var h = new HandlerHarness();
        var order = new List<string>();
        var root = _Node("root", () => order.Add("root"));
        var node = root;
        string[] names = ["c1", "c2", "c3", "c4"];
        foreach (var name in names)
        {
            var child = _Node(name, () => order.Add(name));
            node.TimeJobChildren.Add(child);
            node = child;
        }

        await h.ExecuteAsync(root);

        order.Should().Equal("root", "c1", "c2", "c3", "c4");
    }

    [Fact]
    public async Task executes_all_deferred_children_beyond_the_static_sibling_buffer()
    {
        // Persisted data can carry more than the old fixed five-slot sibling buffer; every deferred child must run.
        await using var h = new HandlerHarness();
        var ran = new ConcurrentBag<string>();
        var root = _Node("root", () => { });
        for (var i = 0; i < 8; i++)
        {
            var name = $"child-{i}";
            root.TimeJobChildren.Add(_Node(name, () => ran.Add(name)));
        }

        await h.ExecuteAsync(root);

        ran.Should().HaveCount(8);
    }

    [Theory]
    [InlineData("lease-lost")]
    [InlineData("completion-fenced")]
    [InlineData("terminate-fenced")]
    [InlineData("durable-cancel-fenced")]
    public async Task does_not_process_children_when_parent_lease_is_lost_or_terminal_write_is_fenced(string scenario)
    {
        // Whenever the parent loses its lease or its terminal write matches 0 rows (reclaimed/terminalized by a sweep),
        // its children must be left unprocessed for reclaim — never run or skipped from unpersisted state.
        var options = string.Equals(scenario, "durable-cancel-fenced", StringComparison.Ordinal)
            ? new SchedulerOptionsBuilder { CancellationObservationInterval = TimeSpan.FromMilliseconds(10) }
            : null;
        await using var h = new HandlerHarness(options: options);

        var manager = h.Manager;
        if (string.Equals(scenario, "lease-lost", StringComparison.Ordinal))
        {
            manager
                .RenewLeaseAsync(default!, AbortToken)
                .ReturnsForAnyArgs(Task.FromResult(JobLeaseRenewalResult.Lost));
        }
        else
        {
            manager.UpdateTickerAsync(default!, AbortToken).ReturnsForAnyArgs(Task.FromResult(0));
        }

        if (string.Equals(scenario, "durable-cancel-fenced", StringComparison.Ordinal))
        {
            manager
                .RenewLeaseAsync(default!, AbortToken)
                .ReturnsForAnyArgs(Task.FromResult(JobLeaseRenewalResult.Cancelled));
        }

        var childRan = false;
        var root = scenario switch
        {
            "terminate-fenced" => _Job("root", RunCondition.OnSuccess, (_, _, _) =>
                throw new TerminateExecutionException("terminate mid-run")
            ),
            "durable-cancel-fenced" => _Job("root", RunCondition.OnSuccess, async (_, _, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);

                return Result.Success;
            }),
            _ => _Node("root", () => { }),
        };
        root.TimeJobChildren.Add(_Node("child", () => childRan = true));

        await h.ExecuteAsync(root);

        childRan.Should().BeFalse();
        await h.Manager.DidNotReceiveWithAnyArgs().UpdateSkipTimeJobsWithUnifiedContextAsync(default!, AbortToken);

        if (string.Equals(scenario, "terminate-fenced", StringComparison.Ordinal))
        {
            root.LeaseLost.Should().BeTrue("a 0-row terminal write in the catch block flags lease loss");
            // The catch-block terminal write is attempted under CancellationToken.None (survives graceful stop).
            await h
                .Manager.Received()
                .UpdateTickerAsync(
                    Arg.Is<JobExecutionState>(x => x.Status == JobStatus.Skipped),
                    CancellationToken.None
                );
        }
        else if (string.Equals(scenario, "durable-cancel-fenced", StringComparison.Ordinal))
        {
            root.LeaseLost.Should()
                .BeTrue("a 0-row Cancelled write in the durable-cancellation catch block flags lease loss");
            root.Status.Should().Be(JobStatus.Cancelled);
        }
    }

    [Fact]
    public async Task skips_the_entire_subtree_when_a_child_condition_is_not_met()
    {
        // A non-matching child skips with its whole subtree, at any depth (the skip gather is recursive).
        await using var h = new HandlerHarness();
        var manager = h.Manager;
        JobExecutionState[]? skipped = null;
        manager
            .UpdateSkipTimeJobsWithUnifiedContextAsync(
                Arg.Do<JobExecutionState[]>(argument => skipped = argument),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.CompletedTask);

        // root succeeds; its OnFailure branch F -> G -> H must be skipped whole.
        var g = _Node("G", () => { });
        g.TimeJobChildren.Add(_Node("H", () => { }));
        var f = _Node("F", () => { }, RunCondition.OnFailure);
        f.TimeJobChildren.Add(g);
        var root = _Node("root", () => { });
        root.TimeJobChildren.Add(f);

        await h.ExecuteAsync(root);

        skipped.Should().NotBeNull();
        skipped!.Select(x => x.FunctionName).Should().BeEquivalentTo(["F", "G", "H"]);
    }

    [Fact]
    public async Task skips_non_matching_untimed_children_when_host_stop_cancels_after_parent_completes()
    {
        // Once the parent's terminal write has committed, host stop cancelling the execution token must not abort the
        // post-commit skip write for non-matching untimed children.
        await using var h = new HandlerHarness();
        using var hostStop = new CancellationTokenSource();
        var manager = h.Manager;
        JobExecutionState[]? skipped = null;

        manager
            .UpdateTickerAsync(
                Arg.Is<JobExecutionState>(x => x.Status == JobStatus.Succeeded),
                Arg.Any<CancellationToken>()
            )
            .Returns(async _ =>
            {
                await hostStop.CancelAsync();
                return 1;
            });

        manager
            .UpdateSkipTimeJobsWithUnifiedContextAsync(Arg.Any<JobExecutionState[]>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                callInfo.Arg<CancellationToken>().ThrowIfCancellationRequested();
                skipped = callInfo.Arg<JobExecutionState[]>();
                return Task.CompletedTask;
            });

        var g = _Node("G", () => { });
        var f = _Node("F", () => { }, RunCondition.OnFailure);
        f.TimeJobChildren.Add(g);
        var root = _Node("root", () => { });
        root.TimeJobChildren.Add(f);

        await h.Handler.ExecuteTaskAsync(root, isDue: false, cancellationToken: hostStop.Token);

        skipped.Should().NotBeNull("the skip write must run under CancellationToken.None even after host stop");
        skipped!.Select(x => x.FunctionName).Should().BeEquivalentTo(["F", "G"]);
    }

    [Fact]
    public async Task processes_deferred_children_even_when_the_timed_child_reconcile_fails()
    {
        // Finding 1: the post-completion timed-descendant reconcile is a recoverable side-effect. If it throws AFTER
        // the parent's terminal write committed, the already-claimed non-timed deferred children must still run.
        await using var h = new HandlerHarness();
        var manager = h.Manager;
        manager
            .ApplyParentTerminalRunConditionsAsync(default, AbortToken)
            .ReturnsForAnyArgs(Task.FromException(new InvalidOperationException("reconcile boom")));

        var childRan = false;
        var root = _Node("root", () => { });
        root.TimeJobChildren.Add(_Node("child", () => childRan = true));

        await h.ExecuteAsync(root);

        childRan.Should().BeTrue("a failing timed-descendant reconcile must not strand the deferred non-timed child");
    }

    [Fact]
    public async Task does_not_run_a_chain_child_whose_start_write_is_refused()
    {
        // given: the root completes, but the child's start matches no row, while its lease still renews
        await using var h = new HandlerHarness();
        var root = _Node("root", () => { });
        var childRan = false;
        var child = _Node("child", () => childRan = true);
        root.TimeJobChildren.Add(child);
        var manager = h.Manager;
        manager
            .UpdateTickerAsync(
                Arg.Is<JobExecutionState>(x => x.JobId == child.JobId && x.Status == JobStatus.InProgress),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(0));

        // when
        await h.ExecuteAsync(root);

        // then
        childRan.Should().BeFalse("a child whose start the store refused must not run");
        child.LeaseLost.Should().BeTrue();
        child.LeaseLossReason.Should().Be(JobsLeaseLossReason.StartRejected);
        root.LeaseLost.Should().BeFalse();
    }

    [Fact]
    public async Task should_treat_retry_deadline_renewal_store_fault_as_lease_loss_instead_of_burning_retry_budget()
    {
        await using var h = new HandlerHarness();
        var renewalCalls = 0;
        h.Manager.RenewLeaseAsync(default!, AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                var call = Interlocked.Increment(ref renewalCalls);
                return call == 1
                    ? Task.FromResult(JobLeaseRenewalResult.Active with { HasWorkflowDeadline = true })
                    : Task.FromException<JobLeaseRenewalResult>(new TimeoutException("store dropped"));
            });

        var runs = 0;
        var job = _Job("WfRetryStep", RunCondition.OnAnyCompletedStatus, (_, _, _) =>
        {
            Interlocked.Increment(ref runs);
            throw new InvalidOperationException("transient attempt 1 failure");
        });
        job.WorkflowId = Guid.NewGuid();
        job.Retries = 1;
        job.RetryDelays = [TimeSpan.Zero];

        await h.ExecuteAsync(job);

        runs.Should().Be(1);
        renewalCalls.Should().Be(2);
        job.LeaseLost.Should().BeTrue("a store fault on retry-time deadline renewal must stop as lease loss");
        job.LeaseLossReason.Should().Be(JobsLeaseLossReason.RenewalFailed);
        job.Status.Should().NotBe(JobStatus.Failed);
    }

    [Fact]
    public async Task should_treat_deadline_settle_store_fault_during_retry_as_lease_loss()
    {
        await using var h = new HandlerHarness();
        var renewalCalls = 0;
        h.Manager.RenewLeaseAsync(default!, AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                var call = Interlocked.Increment(ref renewalCalls);
                return call == 1
                    ? Task.FromResult(JobLeaseRenewalResult.Active with { HasWorkflowDeadline = true })
                    : Task.FromResult(JobLeaseRenewalResult.Expired);
            });
        h.Manager.SettleDeadlineExpiredMemberAsync(default!, AbortToken)
            .ReturnsForAnyArgs(_ => Task.FromException<Guid[]>(new TimeoutException("settle store dropped")));

        var runs = 0;
        var job = _Job("WfRetrySettleStep", RunCondition.OnAnyCompletedStatus, (_, _, _) =>
        {
            Interlocked.Increment(ref runs);
            throw new InvalidOperationException("transient attempt 1 failure");
        });
        job.WorkflowId = Guid.NewGuid();
        job.Retries = 1;
        job.RetryDelays = [TimeSpan.Zero];

        await h.ExecuteAsync(job);

        runs.Should().Be(1);
        job.LeaseLost.Should().BeTrue("a store fault settling a deadline-expired retry must stop as lease loss");
        job.LeaseLossReason.Should().Be(JobsLeaseLossReason.RenewalFailed);
        job.SettledWithWorkflow.Should().BeFalse();
        job.Status.Should().NotBe(JobStatus.Failed);
    }

    [Fact]
    public async Task should_skip_retry_deadline_renewal_for_workflow_without_deadline()
    {
        await using var h = new HandlerHarness();
        var renewalCalls = 0;
        h.Manager.RenewLeaseAsync(default!, AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                Interlocked.Increment(ref renewalCalls);
                return Task.FromResult(JobLeaseRenewalResult.Active);
            });

        var runs = 0;
        var job = _Job("WfNoDeadlineRetryStep", RunCondition.OnAnyCompletedStatus, (_, _, _) =>
        {
            if (Interlocked.Increment(ref runs) == 1)
            {
                throw new InvalidOperationException("transient attempt 1 failure");
            }

            return Task.FromResult(Result.Success);
        });
        job.WorkflowId = Guid.NewGuid();
        job.Retries = 1;
        job.RetryDelays = [TimeSpan.Zero];

        await h.ExecuteAsync(job);

        runs.Should().Be(2);
        job.Status.Should().Be(JobStatus.Succeeded);
        renewalCalls.Should().Be(1, "workflows without a deadline must pay zero extra renewal round trips on retry");
    }

    [Fact]
    public async Task should_clear_cancellation_registration_before_idle_release_writes()
    {
        // Case 1: join waiting for an incomplete branch releases back to Idle.
        await using var joinHarness = new HandlerHarness();
        var joinId = Guid.NewGuid();
        var join = _Job("orders.join", RunCondition.OnSuccess, (_, _, _) => Task.FromResult(Result.Success));
        join.JobId = joinId;
        join.JoinPolicy = JoinPolicy.AllSucceeded;
        join.WorkflowId = Guid.NewGuid();
        joinHarness
            .Manager.GetJoinBranchesAsync(joinId, Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult<JobJoinBranch[]>([
                    new JobJoinBranch(Guid.NewGuid(), "orders.branch", JobStatus.InProgress),
                ])
            );

        JobsExecutionCancellationRegistration? joinReclaim = null;
        using var joinReclaimCts = new CancellationTokenSource();
        joinHarness
            .Manager.UpdateTickerAsync(Arg.Any<JobExecutionState>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var updated = call.Arg<JobExecutionState>();
                if (updated.JobId == joinId && updated.Status == JobStatus.Idle)
                {
                    joinReclaim = joinHarness.CancellationRegistry.Register(
                        joinReclaimCts,
                        new JobExecutionState { JobId = joinId, FunctionName = join.FunctionName }
                    );
                }

                return Task.FromResult(1);
            });

        await joinHarness.ExecuteAsync(join);

        joinReclaim.Should().NotBeNull();
        joinReclaim!.Cause.Should().Be(JobsExecutionCancellationCause.None);
        joinHarness.CancellationRegistry.IsCurrent(joinReclaim).Should().BeTrue();
        joinHarness.CancellationRegistry.TryRemove(joinReclaim);

        // Case 2: unregistered function releases back to Idle.
        await using var unregisteredHarness = new HandlerHarness();
        var unregisteredId = Guid.NewGuid();
        var unregistered = _Job("orders.missing", RunCondition.OnSuccess, null!);
        unregistered.JobId = unregisteredId;

        JobsExecutionCancellationRegistration? unregisteredReclaim = null;
        using var unregisteredReclaimCts = new CancellationTokenSource();
        unregisteredHarness
            .Manager.UpdateTickerAsync(Arg.Any<JobExecutionState>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var updated = call.Arg<JobExecutionState>();
                if (updated.JobId == unregisteredId && updated.Status == JobStatus.Idle)
                {
                    unregisteredReclaim = unregisteredHarness.CancellationRegistry.Register(
                        unregisteredReclaimCts,
                        new JobExecutionState { JobId = unregisteredId, FunctionName = unregistered.FunctionName }
                    );
                }

                return Task.FromResult(1);
            });

        await unregisteredHarness.ExecuteAsync(unregistered);

        unregisteredReclaim.Should().NotBeNull();
        unregisteredReclaim!.Cause.Should().Be(JobsExecutionCancellationCause.None);
        unregisteredHarness.CancellationRegistry.IsCurrent(unregisteredReclaim).Should().BeTrue();
        unregisteredHarness.CancellationRegistry.TryRemove(unregisteredReclaim);
    }

    [Fact]
    public async Task should_clear_cancellation_registration_before_exhausted_and_cancellation_callbacks()
    {
        // Case 1: crash-recovery exhaustion callback sees no stale IsCompleting registration.
        JobsExecutionCancellationRegistration? exhaustedReclaim = null;
        using var exhaustedReclaimCts = new CancellationTokenSource();
        var exhaustedRegistry = new JobsExecutionCancellationRegistry();
        await using var exhaustedHarness = new HandlerHarness(
            cancellationRegistry: exhaustedRegistry,
            retryOptions: new JobsRetryOptions
            {
                OnExhausted = (ctx, _) =>
                {
                    exhaustedReclaim = exhaustedRegistry.Register(
                        exhaustedReclaimCts,
                        new JobExecutionState { JobId = ctx.JobId, FunctionName = ctx.FunctionName }
                    );
                    return Task.CompletedTask;
                },
            }
        );
        var exhaustedJob = _Job("orders.exhausted", RunCondition.OnSuccess, (_, _, _) =>
            Task.FromResult(Result.Success)
        );
        exhaustedJob.Retries = 1;
        exhaustedJob.RetryCount = 2;

        await exhaustedHarness.ExecuteAsync(exhaustedJob);

        exhaustedReclaim.Should().NotBeNull();
        exhaustedReclaim!.Cause.Should().Be(JobsExecutionCancellationCause.None);
        exhaustedRegistry.IsCurrent(exhaustedReclaim).Should().BeTrue();
        exhaustedRegistry.TryRemove(exhaustedReclaim);

        // Case 2: durable cancellation HandleCanceledExceptionAsync sees no stale IsCompleting registration.
        JobsExecutionCancellationRegistration? cancelReclaim = null;
        using var cancelReclaimCts = new CancellationTokenSource();
        var cancelRegistry = new JobsExecutionCancellationRegistry();
        var exceptionHandler = Substitute.For<IJobExceptionHandler>();
        exceptionHandler
            .HandleCanceledExceptionAsync(
                Arg.Any<Exception>(),
                Arg.Any<Guid>(),
                Arg.Any<JobType>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                cancelReclaim = cancelRegistry.Register(
                    cancelReclaimCts,
                    new JobExecutionState { JobId = call.Arg<Guid>(), FunctionName = "orders.cancelled" }
                );
                return Task.CompletedTask;
            });
        await using var cancelHarness = new HandlerHarness(cancellationRegistry: cancelRegistry, configureServices: s =>
            s.AddSingleton(exceptionHandler)
        );
        var cancelJob = _Job("orders.cancelled", RunCondition.OnSuccess, async (_, context, ct) =>
        {
            cancelRegistry.TrySignalDurableCancellation(_CurrentRegistration(cancelRegistry, context.Id));
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);

            return Result.Success;
        });

        await cancelHarness.ExecuteAsync(cancelJob);

        cancelReclaim.Should().NotBeNull();
        cancelReclaim!.Cause.Should().Be(JobsExecutionCancellationCause.None);
        cancelRegistry.IsCurrent(cancelReclaim).Should().BeTrue();
        cancelRegistry.TryRemove(cancelReclaim);
    }

    [Fact]
    public async Task should_invoke_handle_canceled_exception_for_all_running_cancelled_settlement_paths()
    {
        // Path 1: JobContext.Fail / fatal verdict while DurableCancellation is active.
        var handler1 = Substitute.For<IJobExceptionHandler>();
        var registry1 = new JobsExecutionCancellationRegistry();
        await using var h1 = new HandlerHarness(cancellationRegistry: registry1, configureServices: s =>
            s.AddSingleton(handler1)
        );
        var job1 = _Job("orders.fatal-cancel", RunCondition.OnSuccess, (_, context, _) =>
        {
            registry1.TrySignalDurableCancellation(_CurrentRegistration(registry1, context.Id));
            context.Fail("fatal during cancel");
            return Task.FromResult(Result.Success);
        });

        await h1.ExecuteAsync(job1);

        job1.Status.Should().Be(JobStatus.Cancelled);
        await handler1
            .Received(1)
            .HandleCanceledExceptionAsync(
                Arg.Any<OperationCanceledException>(),
                job1.JobId,
                JobType.TimeJob,
                Arg.Any<CancellationToken>()
            );

        // Path 2: Fatal failure write refused by RequireNotCancelRequested and settled Cancelled.
        var handler2 = Substitute.For<IJobExceptionHandler>();
        await using var h2 = new HandlerHarness(configureServices: s => s.AddSingleton(handler2));
        var job2 = _Job("orders.refused-fatal", RunCondition.OnSuccess, (_, context, _) =>
        {
            context.Fail("fatal refused by cancel");
            return Task.FromResult(Result.Success);
        });
        h2.Manager.UpdateTickerAsync(Arg.Any<JobExecutionState>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var updated = call.Arg<JobExecutionState>();
                return Task.FromResult(updated.Status == JobStatus.Failed && updated.RequireNotCancelRequested ? 0 : 1);
            });
        h2.Manager.IsTimeJobCancellationRequestedAsync(job2.JobId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<bool?>(true));

        await h2.ExecuteAsync(job2);

        job2.Status.Should().Be(JobStatus.Cancelled);
        await handler2
            .Received(1)
            .HandleCanceledExceptionAsync(
                Arg.Any<OperationCanceledException>(),
                job2.JobId,
                JobType.TimeJob,
                Arg.Any<CancellationToken>()
            );

        // Path 3: Deferred retry write returns JobStatus.Cancelled from the store.
        var handler3 = Substitute.For<IJobExceptionHandler>();
        await using var h3 = new HandlerHarness(configureServices: s => s.AddSingleton(handler3));
        var job3 = _Job("orders.deferred-cancel", RunCondition.OnSuccess, (_, _, _) =>
            throw new InvalidOperationException("transient")
        );
        job3.Retries = 1;
        job3.RetryDelays = [TimeSpan.FromSeconds(30)];
        h3.Manager.RescheduleRetryAsync(
                Arg.Any<JobExecutionState>(),
                Arg.Any<int>(),
                Arg.Any<TimeSpan>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult<JobStatus?>(JobStatus.Cancelled));

        await h3.ExecuteAsync(job3);

        job3.Status.Should().Be(JobStatus.Cancelled);
        await handler3
            .Received(1)
            .HandleCanceledExceptionAsync(
                Arg.Any<OperationCanceledException>(),
                job3.JobId,
                JobType.TimeJob,
                Arg.Any<CancellationToken>()
            );

        // Path 4: Workflow deadline expiration settled during retry backoff.
        var handler4 = Substitute.For<IJobExceptionHandler>();
        await using var h4 = new HandlerHarness(configureServices: s => s.AddSingleton(handler4));
        var job4 = _Job("orders.deadline-cancel", RunCondition.OnSuccess, (_, _, _) =>
            throw new InvalidOperationException("transient")
        );
        job4.WorkflowId = Guid.NewGuid();
        job4.Retries = 1;
        job4.RetryDelays = [TimeSpan.Zero];
        h4.Manager.RenewLeaseAsync(default!, AbortToken)
            .ReturnsForAnyArgs(
                Task.FromResult(
                    new JobLeaseRenewalResult(
                        Renewed: true,
                        CancellationRequested: false,
                        DeadlineExpired: false,
                        HasWorkflowDeadline: true
                    )
                ),
                Task.FromResult(
                    new JobLeaseRenewalResult(
                        Renewed: true,
                        CancellationRequested: false,
                        DeadlineExpired: true,
                        HasWorkflowDeadline: true
                    )
                )
            );
        h4.Manager.SettleDeadlineExpiredMemberAsync(default!, AbortToken)
            .ReturnsForAnyArgs(call => Task.FromResult(new[] { call.Arg<JobExecutionState>().JobId }));

        await h4.ExecuteAsync(job4);

        job4.Status.Should().Be(JobStatus.Cancelled);
        await handler4
            .Received(1)
            .HandleCanceledExceptionAsync(
                Arg.Any<OperationCanceledException>(),
                job4.JobId,
                JobType.TimeJob,
                Arg.Any<CancellationToken>()
            );
    }

    private static JobsExecutionCancellationRegistration _CurrentRegistration(
        JobsExecutionCancellationRegistry registry,
        Guid jobId
    )
    {
        var dict = (System.Collections.Concurrent.ConcurrentDictionary<Guid, JobsExecutionCancellationRegistration>)
            typeof(JobsExecutionCancellationRegistry)
                .GetField(
                    "_registrations",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance
                )!
                .GetValue(registry)!;
        return dict[jobId];
    }

    [Theory]
    [InlineData("settle-throws")]
    [InlineData("settle-and-release-throw")]
    [InlineData("settle-fenced")]
    public async Task does_not_run_a_late_job_whose_skip_cannot_be_written(string scenario)
    {
        await using var h = new HandlerHarness();
        h.Manager.RenewLeaseAsync(default!, AbortToken)
            .ReturnsForAnyArgs(Task.FromResult(JobLeaseRenewalResult.Active with { LatenessExpired = true }));
        h.Manager.SettleMaxLatenessExpiredJobAsync(default!, AbortToken)
            .ReturnsForAnyArgs(
                string.Equals(scenario, "settle-fenced", StringComparison.Ordinal)
                    ? Task.FromResult(false)
                    : Task.FromException<bool>(new TimeoutException("store dropped"))
            );

        if (string.Equals(scenario, "settle-and-release-throw", StringComparison.Ordinal))
        {
            h.Manager.ReleaseInProgressAsync(default!, AbortToken)
                .ReturnsForAnyArgs(Task.FromException<JobStatus?>(new TimeoutException("store dropped")));
        }

        var ran = false;
        var job = _Node("late", () => ran = true);

        await h.ExecuteAsync(job);

        ran.Should().BeFalse();
        job.LeaseLost.Should().BeTrue();
        // A failed settle hands the row back uncharged; a fenced one already belongs to someone else.
        await h
            .Manager.ReceivedWithAnyArgs(string.Equals(scenario, "settle-fenced", StringComparison.Ordinal) ? 0 : 1)
            .ReleaseInProgressAsync(default!, AbortToken);
    }

    private sealed class HandlerHarness : IAsyncDisposable
    {
        private readonly ServiceProvider _services;

        public IInternalJobManager Manager { get; }

        public JobsExecutionCancellationRegistry CancellationRegistry { get; }

        public JobsExecutionTaskHandler Handler { get; }

        public HandlerHarness(
            JobFunctionRegistry? registry = null,
            IJobsInstrumentation? instrumentation = null,
            SchedulerOptionsBuilder? options = null,
            JobsRetryOptions? retryOptions = null,
            Action<IServiceCollection>? configureServices = null,
            JobsExecutionCancellationRegistry? cancellationRegistry = null
        )
        {
            Manager = _HealthyManager();
            CancellationRegistry = cancellationRegistry ?? new JobsExecutionCancellationRegistry();
            var services = new ServiceCollection().AddSingleton(Manager);
            if (instrumentation is not null)
            {
                services.AddSingleton(instrumentation);
            }

            configureServices?.Invoke(services);
            _services = services.BuildServiceProvider();
            Handler = _CreateHandler(
                _services,
                Manager,
                registry,
                instrumentation,
                options,
                retryOptions,
                cancellationRegistry: CancellationRegistry
            );
        }

        public Task ExecuteAsync(JobExecutionState root) =>
            Handler.ExecuteTaskAsync(root, isDue: false, cancellationToken: AbortToken);

        public ValueTask DisposeAsync() => _services.DisposeAsync();
    }

    private static IInternalJobManager _HealthyManager()
    {
        var manager = Substitute.For<IInternalJobManager>();
        manager.RenewLeaseAsync(default!, AbortToken).ReturnsForAnyArgs(Task.FromResult(JobLeaseRenewalResult.Active));
        manager.UpdateTickerAsync(default!, AbortToken).ReturnsForAnyArgs(Task.FromResult(1));
        manager
            .IsTimeJobCancellationRequestedAsync(default, AbortToken)
            .ReturnsForAnyArgs(Task.FromResult<bool?>(false));
        return manager;
    }

    private static JobsExecutionTaskHandler _CreateHandler(
        IServiceProvider serviceProvider,
        IInternalJobManager manager,
        JobFunctionRegistry? registry = null,
        IJobsInstrumentation? instrumentation = null,
        SchedulerOptionsBuilder? options = null,
        JobsRetryOptions? retryOptions = null,
        TimeProvider? time = null,
        JobsExecutionCancellationRegistry? cancellationRegistry = null
    )
    {
        var effectiveRegistry = registry ?? JobFunctionRegistryBuilder.Build([], [], []);
        return new JobsExecutionTaskHandler(
            serviceProvider,
            time ?? TimeProvider.System,
            instrumentation ?? Substitute.For<IJobsInstrumentation>(),
            manager,
            effectiveRegistry,
            cancellationRegistry ?? new JobsExecutionCancellationRegistry(),
            options ?? new SchedulerOptionsBuilder(),
            NullLogger<JobsExecutionTaskHandler>.Instance,
            new JobsFunctionTagBound(effectiveRegistry),
            retryOptions
        );
    }

    private static JobExecutionState _Node(
        string functionName,
        Action onRun,
        RunCondition runCondition = RunCondition.OnSuccess
    ) => _Job(functionName, runCondition, (_, _, _) =>
        {
            onRun();
            return Task.FromResult(Result.Success);
        });

    private static JobExecutionState _Job(
        string functionName,
        RunCondition runCondition,
        JobFunctionDelegate function
    ) =>
        new()
        {
            JobId = Guid.NewGuid(),
            FunctionName = functionName,
            Type = JobType.TimeJob,
            ScheduledAt = _BaseTime,
            RetryDelays = [TimeSpan.Zero],
            Status = JobStatus.Queued,
            RunCondition = runCondition,
            CachedDelegate = function,
        };
}
