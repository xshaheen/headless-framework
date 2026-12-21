// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using Headless.Jobs;
using Headless.Jobs.Instrumentation;
using Headless.Jobs.Internal;
using Headless.Jobs.Provider;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Tests.Workflows;

public sealed class JobWorkflowInstanceUnitTests : TestBase
{
    private sealed class NoArgStepJob : IJob
    {
        public ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }

    [Fact]
    public void named_sets_workflow_name_and_validates_contract_name()
    {
        var at = new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero);

        var workflow = JobWorkflow.Named("order-fulfilment").Start(new OrderStep("a")).Build();
        workflow.Name.Should().Be("order-fulfilment");

        var timed = JobWorkflow.Named("timed-fulfilment").Start(new OrderStep("a"), at).Build();
        timed.Name.Should().Be("timed-fulfilment");
        timed.Root.ExecutionTime.Should().Be(at);

        var noArg = JobWorkflow.Named("no-arg-flow").Start<NoArgStepJob>().Build();
        noArg.Name.Should().Be("no-arg-flow");
        noArg.Root.JobType.Should().Be<NoArgStepJob>();

        var noArgTimed = JobWorkflow.Named("no-arg-timed").Start<NoArgStepJob>(at).Build();
        noArgTimed.Name.Should().Be("no-arg-timed");
        noArgTimed.Root.JobType.Should().Be<NoArgStepJob>();
        noArgTimed.Root.ExecutionTime.Should().Be(at);

        // String payloads never collide with workflow naming.
        var stringPayload = JobWorkflow.Named("str-flow").Start("raw-payload").Build();
        stringPayload.Name.Should().Be("str-flow");
        stringPayload.Root.Payload.Should().Be("raw-payload");

        var unnamed = JobWorkflow.Start(new OrderStep("a")).Build();
        unnamed.Name.Should().BeNull();

        var blank = () => JobWorkflow.Named("   ");
        blank.Should().Throw<ArgumentException>();

        var padded = () => JobWorkflow.Named(" padded");
        padded.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void set_workflow_retention_validates_bounds_and_stores_whole_seconds()
    {
        var services = new ServiceCollection();
        services.AddHeadlessJobs(jobs => jobs.SetWorkflowRetention(TimeSpan.FromDays(7)));
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<SchedulerOptionsBuilder>().WorkflowRetentionSeconds.Should().Be(7 * 86_400);

        var zero = () => new ServiceCollection().AddHeadlessJobs(jobs => jobs.SetWorkflowRetention(TimeSpan.Zero));
        zero.Should().Throw<ArgumentOutOfRangeException>();

        var negative = () =>
            new ServiceCollection().AddHeadlessJobs(jobs => jobs.SetWorkflowRetention(TimeSpan.FromSeconds(-1)));
        negative.Should().Throw<ArgumentOutOfRangeException>();

        var subSecond = () =>
            new ServiceCollection().AddHeadlessJobs(jobs => jobs.SetWorkflowRetention(TimeSpan.FromMilliseconds(500)));
        subSecond.Should().Throw<ArgumentException>();

        var tooLarge = () =>
            new ServiceCollection().AddHeadlessJobs(jobs =>
                jobs.SetWorkflowRetention(TimeSpan.FromSeconds((double)int.MaxValue + 10))
            );
        tooLarge.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task workflow_enqueue_rejects_mixed_tenants_before_writing()
    {
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<UnitWorkflowModule>();
                    jobs.DisableBackgroundServices();
                });
            })
            .Build();
        await host.StartAsync(AbortToken);

        try
        {
            var scheduler = host.Services.GetRequiredService<IJobScheduler>();
            var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

            // Root tenant-a, child tenant-b -> rejected
            var mixedTenants = JobWorkflow.Start(new OrderStep("r"), new JobOptions { TenantId = "tenant-a" });
            mixedTenants.Root.Then(new OrderStep("c"), new JobOptions { TenantId = "tenant-b" });

            var act1 = () => scheduler.EnqueueAsync(mixedTenants.Build(), AbortToken);
            await act1.Should().ThrowAsync<JobValidatorException>();

            // Root tenant-a, child system -> rejected
            var tenantAndSystem = JobWorkflow.Start(new OrderStep("r"), new JobOptions { TenantId = "tenant-a" });
            tenantAndSystem.Root.Then(new OrderStep("c"), new JobOptions { IsSystemJob = true });

            var act2 = () => scheduler.EnqueueAsync(tenantAndSystem.Build(), AbortToken);
            await act2.Should().ThrowAsync<JobValidatorException>();

            // Root system, child tenant-a -> rejected
            var systemAndTenant = JobWorkflow.Start(new OrderStep("r"), new JobOptions { IsSystemJob = true });
            systemAndTenant.Root.Then(new OrderStep("c"), new JobOptions { TenantId = "tenant-a" });

            var act3 = () => scheduler.EnqueueAsync(systemAndTenant.Build(), AbortToken);
            await act3.Should().ThrowAsync<JobValidatorException>();

            // Nothing persisted
            (await store.GetTimeJobsAsync(predicate: null, AbortToken)).Should().BeEmpty();

            // Root tenant-a, child inherits tenant-a -> accepted
            var uniform = JobWorkflow.Start(new OrderStep("r"), new JobOptions { TenantId = "tenant-a" });
            uniform.Root.Then(new OrderStep("c"));
            var workflowId = await scheduler.EnqueueAsync(uniform.Build(), AbortToken);

            var run = await scheduler.GetWorkflowAsync(workflowId, AbortToken);
            run.Should().NotBeNull();
            run!.TenantId.Should().Be("tenant-a");
            run.Name.Should().Be(UnitWorkflowModule.OrderFunction);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void workflow_completions_metric_records_bounded_root_function_and_outcome()
    {
        var recorded = new List<(long Value, Dictionary<string, object?> Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (
                string.Equals(instrument.Meter.Name, JobsDiagnostics.SourceName, StringComparison.Ordinal)
                && string.Equals(instrument.Name, "headless.jobs.workflow.completions", StringComparison.Ordinal)
            )
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>(
            (_, value, tags, _) =>
            {
                var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var pair in tags)
                {
                    copy[pair.Key] = pair.Value;
                }

                recorded.Add((value, copy));
            }
        );
        listener.Start();

        var catalog = new JobsCatalogBuilder();
        catalog.AddDescriptors(
            new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
            {
                ["orders.start"] = new("orders.start", null, string.Empty, JobPriority.Normal, 0),
            }
        );
        var bound = new JobsFunctionTagBound(catalog.Build([], [], null, null));
        var metrics = JobsMetrics.Default;

        metrics.WorkflowCompleted(bound, "orders.start", JobWorkflowStatus.Succeeded);
        metrics.WorkflowCompleted(bound, "orders.start", JobWorkflowStatus.Failed);
        metrics.WorkflowCompleted(bound, "orders.start", JobWorkflowStatus.Cancelled);
        metrics.WorkflowCompleted(bound, "unregistered.other", JobWorkflowStatus.Succeeded);

        recorded.Should().HaveCount(4);
        recorded[0]
            .Tags.Should()
            .Contain("headless.jobs.function", "orders.start")
            .And.Contain("headless.jobs.workflow.outcome", "succeeded");
        recorded[1]
            .Tags.Should()
            .Contain("headless.jobs.function", "orders.start")
            .And.Contain("headless.jobs.workflow.outcome", "failed");
        recorded[2]
            .Tags.Should()
            .Contain("headless.jobs.function", "orders.start")
            .And.Contain("headless.jobs.workflow.outcome", "cancelled");
        recorded[3]
            .Tags.Should()
            .Contain("headless.jobs.function", "_other")
            .And.Contain("headless.jobs.workflow.outcome", "succeeded");
    }

    [Fact]
    public async Task decorated_time_job_manager_still_persists_workflow_instances_and_enforces_scope()
    {
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<UnitWorkflowModule>();
                    jobs.DisableBackgroundServices();
                });

                // Replace the public ITimeJobManager registration with a plain forwarding wrapper that does NOT
                // implement the internal IWorkflowTimeJobManager interface.
                var existing = services.Last(d => d.ServiceType == typeof(ITimeJobManager<TimeJobEntity>));
                services.Remove(existing);
                services.AddSingleton<ITimeJobManager<TimeJobEntity>>(sp =>
                {
                    var inner = (ITimeJobManager<TimeJobEntity>)existing.ImplementationFactory!(sp);
                    var wrapper = Substitute.For<ITimeJobManager<TimeJobEntity>>();
                    wrapper
                        .AddAsync(Arg.Any<TimeJobEntity>(), Arg.Any<CancellationToken>())
                        .Returns(call => inner.AddAsync(call.Arg<TimeJobEntity>(), call.Arg<CancellationToken>()));
                    return wrapper;
                });
            })
            .Build();
        await host.StartAsync(AbortToken);

        try
        {
            var scheduler = host.Services.GetRequiredService<IJobScheduler>();

            // Whole-workflow tenant scope must still be enforced.
            var mixed = JobWorkflow.Start(new OrderStep("r"), new JobOptions { TenantId = "tenant-a" });
            mixed.Root.Then(new OrderStep("c"), new JobOptions { TenantId = "tenant-b" });
            var mixedAct = () => scheduler.EnqueueAsync(mixed.Build(), AbortToken);
            await mixedAct.Should().ThrowAsync<JobValidatorException>();

            // Workflow enqueue, read, and cancel must still persist and manage the workflow instance.
            var valid = JobWorkflow
                .Named("decorated-wf")
                .Start(new OrderStep("r"), new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero))
                .Build();
            var wfId = await scheduler.EnqueueAsync(valid, AbortToken);

            var run = await scheduler.GetWorkflowAsync(wfId, AbortToken);
            run.Should().NotBeNull();
            run!.Name.Should().Be("decorated-wf");
            run.Status.Should().Be(JobWorkflowStatus.Running);

            (await scheduler.CancelWorkflowAsync(wfId, AbortToken)).Should().BeTrue();
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task schedule_middleware_cannot_inject_reserved_workflow_completion_function_or_workflow_id()
    {
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddTransient<InjectCompletionFunctionMiddleware>();
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<UnitWorkflowModule>();
                    jobs.Tune(UnitWorkflowModule.OrderFunction, tune =>
                        tune.UseScheduleMiddleware<InjectCompletionFunctionMiddleware>()
                    );
                    jobs.DisableBackgroundServices();
                });
            })
            .Build();
        await host.StartAsync(AbortToken);

        try
        {
            var scheduler = host.Services.GetRequiredService<IJobScheduler>();
            var workflow = JobWorkflow.Start(new OrderStep("r"));
            workflow.Root.Then(new OrderStep("c"));

            var act = () => scheduler.EnqueueAsync(workflow.Build(), AbortToken);
            await act.Should().ThrowAsync<JobValidatorException>();
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task unregistered_handler_or_contract_version_mismatch_settles_cancelled_workflow_member(
        bool versionMismatch
    )
    {
        var observer = new RecordingStateObserver();
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddSingleton<IJobStateObserver>(observer);
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<UnitWorkflowModule>();
                    jobs.DisableBackgroundServices();
                });
            })
            .Build();
        await host.StartAsync(AbortToken);

        try
        {
            var scheduler = host.Services.GetRequiredService<IJobScheduler>();
            var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
            var internalManager = host.Services.GetRequiredService<IInternalJobManager>();

            var builder = JobWorkflow.Start(new OrderStep("r"));
            builder.Root.Then(new OrderStep("child"));
            var wfId = await scheduler.EnqueueAsync(builder.Build(), AbortToken);

            var claimed = (await store.AcquireImmediateTimeJobsAsync([wfId], AbortToken)).Single();
            (await scheduler.CancelWorkflowAsync(wfId, AbortToken)).Should().BeTrue();

            // Build a handler whose registry either omits the function or registers a different contract version.
            var nodeCatalog = new JobsCatalogBuilder();
            if (versionMismatch)
            {
                nodeCatalog.AddFunctions(
                    new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
                    {
                        [UnitWorkflowModule.OrderFunction] = new JobFunctionRegistration
                        {
                            CronExpression = string.Empty,
                            Priority = JobPriority.Normal,
                            Delegate = static (_, _, _) => Task.CompletedTask,
                            MaxConcurrency = 0,
                        },
                    }
                );
                nodeCatalog.AddDescriptors(
                    new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
                    {
                        [UnitWorkflowModule.OrderFunction] = new(
                            UnitWorkflowModule.OrderFunction,
                            typeof(OrderStep),
                            string.Empty,
                            JobPriority.Normal,
                            0,
                            contractVersion: "99"
                        ),
                    }
                );
            }

            var nodeRegistry = nodeCatalog.Build([], [], null, null);
            var handler = new JobsExecutionTaskHandler(
                host.Services,
                TimeProvider.System,
                Substitute.For<IJobsInstrumentation>(),
                internalManager,
                nodeRegistry,
                new JobsExecutionCancellationRegistry(),
                new SchedulerOptionsBuilder(),
                NullLogger<JobsExecutionTaskHandler>.Instance,
                new JobsFunctionTagBound(nodeRegistry)
            );

            var state = new JobExecutionState
            {
                JobId = claimed.Id,
                FunctionName = claimed.Function,
                ContractVersion = claimed.ContractVersion,
                ClaimOwner = claimed.Lease.Holder!,
                ClaimGeneration = claimed.Lease.Generation,
                Type = JobType.TimeJob,
                WorkflowId = wfId,
                Status = JobStatus.InProgress,
                CachedDelegate = versionMismatch ? static (_, _, _) => Task.CompletedTask : null!,
            };

            await handler.ExecuteTaskAsync(state, isDue: false, AbortToken);

            (await store.GetTimeJobByIdAsync(wfId, AbortToken))!.Status.Should().Be(JobStatus.Cancelled);
            observer.Transitions.Should().Contain(x => x.JobId == wfId && x.Status == JobStatus.Cancelled);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task synthetic_all_succeeded_join_failure_settles_cancelled_when_cancel_arrives_before_write()
    {
        var observer = new RecordingStateObserver();
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddSingleton<IJobStateObserver>(observer);
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<UnitWorkflowModule>();
                    jobs.DisableBackgroundServices();
                });
            })
            .Build();
        await host.StartAsync(AbortToken);

        try
        {
            var scheduler = host.Services.GetRequiredService<IJobScheduler>();
            var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
            var realInternal = host.Services.GetRequiredService<IInternalJobManager>();
            var registry = host.Services.GetRequiredService<JobFunctionRegistry>();

            var builder = JobWorkflow.Start(new OrderStep("start"));
            builder
                .Root.FanOut(branches => branches.Add(new OrderStep("b1")))
                .Join(new OrderStep("join"), JoinPolicy.AllSucceeded)
                .Then(new OrderStep("after-join"));
            var wfId = await scheduler.EnqueueAsync(builder.Build(), AbortToken);

            // Drive root -> Succeeded and branch -> Failed so the join is claimable and doomed to fail AllSucceeded.
            var root = (await store.GetTimeJobByIdAsync(wfId, AbortToken))!;
            var branch = root.Children.Single(x => x.JoinId is not null);
            var join = root.Children.Single(x => x.JoinPolicy == JoinPolicy.AllSucceeded);
            var afterJoin = join.Children.Single();

            var claimedRoot = (await store.AcquireImmediateTimeJobsAsync([root.Id], AbortToken)).Single();
            await store.UpdateTimeJobAsync(
                new JobExecutionState
                {
                    JobId = claimedRoot.Id,
                    FunctionName = claimedRoot.Function,
                    ClaimOwner = claimedRoot.Lease.Holder!,
                    ClaimGeneration = claimedRoot.Lease.Generation,
                    Type = JobType.TimeJob,
                }.SetProperty(x => x.Status, JobStatus.Succeeded),
                AbortToken
            );
            var claimedBranch = (await store.AcquireImmediateTimeJobsAsync([branch.Id], AbortToken)).Single();
            await store.UpdateTimeJobAsync(
                new JobExecutionState
                {
                    JobId = claimedBranch.Id,
                    FunctionName = claimedBranch.Function,
                    ClaimOwner = claimedBranch.Lease.Holder!,
                    ClaimGeneration = claimedBranch.Lease.Generation,
                    Type = JobType.TimeJob,
                }.SetProperty(x => x.Status, JobStatus.Failed),
                AbortToken
            );

            var claimedJoin = (await store.AcquireImmediateTimeJobsAsync([join.Id], AbortToken)).Single();

            // Intercept right before the join's synthetic Failed write (after the join's cancel poll already returned
            // false) and commit CancelWorkflowAsync deterministically.
            var cancelTriggered = false;
            var interceptingManager = _CreateInterceptingManager(realInternal, beforeUpdateAsync: async state =>
            {
                if (!cancelTriggered && state.JobId == join.Id && state.Status == JobStatus.Failed)
                {
                    cancelTriggered = true;
                    (await scheduler.CancelWorkflowAsync(wfId, AbortToken)).Should().BeTrue();
                }
            });

            var handler = new JobsExecutionTaskHandler(
                host.Services,
                TimeProvider.System,
                Substitute.For<IJobsInstrumentation>(),
                interceptingManager,
                registry,
                new JobsExecutionCancellationRegistry(),
                new SchedulerOptionsBuilder(),
                NullLogger<JobsExecutionTaskHandler>.Instance,
                new JobsFunctionTagBound(registry)
            );

            var joinState = new JobExecutionState
            {
                JobId = claimedJoin.Id,
                FunctionName = claimedJoin.Function,
                ContractVersion = claimedJoin.ContractVersion,
                ClaimOwner = claimedJoin.Lease.Holder!,
                ClaimGeneration = claimedJoin.Lease.Generation,
                Type = JobType.TimeJob,
                WorkflowId = wfId,
                JoinPolicy = JoinPolicy.AllSucceeded,
                Status = JobStatus.InProgress,
                CachedDelegate = static (_, _, _) => Task.CompletedTask,
            };
            joinState.TimeJobChildren.Add(
                new JobExecutionState
                {
                    JobId = afterJoin.Id,
                    FunctionName = afterJoin.Function,
                    Type = JobType.TimeJob,
                    WorkflowId = wfId,
                    RunCondition = RunCondition.OnSuccess,
                    Status = JobStatus.Idle,
                }
            );

            await handler.ExecuteTaskAsync(joinState, isDue: false, AbortToken);

            cancelTriggered.Should().BeTrue();
            (await store.GetTimeJobByIdAsync(join.Id, AbortToken))!.Status.Should().Be(JobStatus.Cancelled);
            (await store.GetTimeJobByIdAsync(afterJoin.Id, AbortToken))!.Status.Should().Be(JobStatus.Cancelled);
            observer.Transitions.Should().Contain(x => x.JobId == join.Id && x.Status == JobStatus.Cancelled);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task crash_recovery_exhaustion_settles_cancelled_when_cancel_arrives_before_write()
    {
        var observer = new RecordingStateObserver();
        var exhaustedCallbackInvoked = false;
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddSingleton<IJobStateObserver>(observer);
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<UnitWorkflowModule>();
                    jobs.DisableBackgroundServices();
                });
            })
            .Build();
        await host.StartAsync(AbortToken);

        try
        {
            var scheduler = host.Services.GetRequiredService<IJobScheduler>();
            var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
            var realInternal = host.Services.GetRequiredService<IInternalJobManager>();
            var registry = host.Services.GetRequiredService<JobFunctionRegistry>();

            var builder = JobWorkflow.Start(new OrderStep("r"), new JobOptions { Retries = 0 });
            builder.Root.Then(new OrderStep("child"));
            var wfId = await scheduler.EnqueueAsync(builder.Build(), AbortToken);

            var root = (await store.GetTimeJobByIdAsync(wfId, AbortToken))!;
            var child = root.Children.Single();
            var claimed = (await store.AcquireImmediateTimeJobsAsync([wfId], AbortToken)).Single();

            // Intercept right before the exhaustion gate writes Failed (after the pre-run cancel poll returned false)
            // and commit CancelWorkflowAsync deterministically.
            var cancelTriggered = false;
            var interceptingManager = _CreateInterceptingManager(realInternal, beforeUpdateAsync: async state =>
            {
                if (!cancelTriggered && state.JobId == wfId && state.Status == JobStatus.Failed)
                {
                    cancelTriggered = true;
                    (await scheduler.CancelWorkflowAsync(wfId, AbortToken)).Should().BeTrue();
                }
            });

            var retryOptions = new JobsRetryOptions
            {
                OnExhausted = (_, _) =>
                {
                    exhaustedCallbackInvoked = true;
                    return Task.CompletedTask;
                },
            };

            var handler = new JobsExecutionTaskHandler(
                host.Services,
                TimeProvider.System,
                Substitute.For<IJobsInstrumentation>(),
                interceptingManager,
                registry,
                new JobsExecutionCancellationRegistry(),
                new SchedulerOptionsBuilder(),
                NullLogger<JobsExecutionTaskHandler>.Instance,
                new JobsFunctionTagBound(registry),
                retryOptions
            );

            var state = new JobExecutionState
            {
                JobId = claimed.Id,
                FunctionName = claimed.Function,
                ContractVersion = claimed.ContractVersion,
                ClaimOwner = claimed.Lease.Holder!,
                ClaimGeneration = claimed.Lease.Generation,
                Type = JobType.TimeJob,
                WorkflowId = wfId,
                Retries = 0,
                RetryCount = 1,
                Status = JobStatus.InProgress,
                CachedDelegate = static (_, _, _) => Task.CompletedTask,
            };
            state.TimeJobChildren.Add(
                new JobExecutionState
                {
                    JobId = child.Id,
                    FunctionName = child.Function,
                    Type = JobType.TimeJob,
                    WorkflowId = wfId,
                    RunCondition = RunCondition.OnSuccess,
                    Status = JobStatus.Idle,
                }
            );

            await handler.ExecuteTaskAsync(state, isDue: false, AbortToken);

            cancelTriggered.Should().BeTrue();
            exhaustedCallbackInvoked.Should().BeFalse("cancelled member must not fire OnExhausted");
            (await store.GetTimeJobByIdAsync(wfId, AbortToken))!.Status.Should().Be(JobStatus.Cancelled);
            (await store.GetTimeJobByIdAsync(child.Id, AbortToken))!.Status.Should().Be(JobStatus.Cancelled);
            observer.Transitions.Should().Contain(x => x.JobId == wfId && x.Status == JobStatus.Cancelled);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    private static IInternalJobManager _CreateInterceptingManager(
        IInternalJobManager inner,
        Func<JobExecutionState, Task> beforeUpdateAsync
    )
    {
        var proxy = Substitute.For<IInternalJobManager>();
        proxy
            .UpdateTickerAsync(Arg.Any<JobExecutionState>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var state = call.Arg<JobExecutionState>();
                await beforeUpdateAsync(state).ConfigureAwait(false);
                return await inner.UpdateTickerAsync(state, call.Arg<CancellationToken>()).ConfigureAwait(false);
            });
        proxy
            .RenewLeaseAsync(Arg.Any<JobExecutionState>(), Arg.Any<CancellationToken>())
            .Returns(call => inner.RenewLeaseAsync(call.Arg<JobExecutionState>(), call.Arg<CancellationToken>()));
        proxy
            .IsTimeJobCancellationRequestedAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call =>
                inner.IsTimeJobCancellationRequestedAsync(call.Arg<Guid>(), call.Arg<CancellationToken>())
            );
        proxy
            .GetJoinBranchesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => inner.GetJoinBranchesAsync(call.Arg<Guid>(), call.Arg<CancellationToken>()));
        proxy
            .UpdateSkipTimeJobsWithUnifiedContextAsync(Arg.Any<JobExecutionState[]>(), Arg.Any<CancellationToken>())
            .Returns(call =>
                inner.UpdateSkipTimeJobsWithUnifiedContextAsync(
                    call.Arg<JobExecutionState[]>(),
                    call.Arg<CancellationToken>()
                )
            );
        proxy
            .ApplyParentTerminalRunConditionsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call =>
                inner.ApplyParentTerminalRunConditionsAsync(call.Arg<Guid>(), call.Arg<CancellationToken>())
            );
        proxy
            .ReleaseCompletedJoinAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => inner.ReleaseCompletedJoinAsync(call.Arg<Guid>(), call.Arg<CancellationToken>()));
        proxy
            .ReleaseWorkflowCompletionAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => inner.ReleaseWorkflowCompletionAsync(call.Arg<Guid>(), call.Arg<CancellationToken>()));
        proxy
            .ReleaseInProgressAsync(Arg.Any<JobExecutionState>(), Arg.Any<CancellationToken>())
            .Returns(call =>
                inner.ReleaseInProgressAsync(call.Arg<JobExecutionState>(), call.Arg<CancellationToken>())
            );
        return proxy;
    }

    private sealed class InjectCompletionFunctionMiddleware : IJobScheduleMiddleware
    {
        public Task InvokeAsync(
            JobScheduleContext context,
            JobScheduleNext next,
            CancellationToken cancellationToken = default
        )
        {
            if (context.Job is TimeJobEntity root && root.Children.Count > 0)
            {
                root.Children.First().Function = JobContract.WorkflowCompletionFunction;
            }

            return next(cancellationToken);
        }
    }

    private sealed class RecordingStateObserver : IJobStateObserver
    {
        public System.Collections.Concurrent.ConcurrentQueue<JobStateTransition> Transitions { get; } = [];

        public void OnStateChanged(JobStateTransition transition) => Transitions.Enqueue(transition);
    }

    private sealed record OrderStep(string Tag);

    private sealed class UnitWorkflowModule : IJobsModule
    {
        public const string OrderFunction = "unit.workflow.order";

        static void IJobsModule.Register(JobsCatalogBuilder catalog)
        {
            catalog.AddFunctions(
                new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
                {
                    [OrderFunction] = new JobFunctionRegistration
                    {
                        CronExpression = string.Empty,
                        Priority = JobPriority.Normal,
                        Delegate = static (_, _, _) => Task.CompletedTask,
                        MaxConcurrency = 0,
                        JobType = typeof(OrderJob),
                    },
                }
            );
            catalog.AddDescriptors(
                new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
                {
                    [OrderFunction] = new(OrderFunction, typeof(OrderStep), string.Empty, JobPriority.Normal, 0),
                }
            );
        }

        private sealed class OrderJob : IJob<OrderStep>
        {
            public ValueTask ExecuteAsync(JobContext<OrderStep> context, CancellationToken cancellationToken) =>
                ValueTask.CompletedTask;
        }
    }
}
