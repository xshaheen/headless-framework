// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using Headless.Jobs;
using Headless.Jobs.Instrumentation;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests.Workflows;

public sealed class JobWorkflowInstanceUnitTests : TestBase
{
    [Fact]
    public void named_sets_workflow_name_and_validates_contract_name()
    {
        var workflow = JobWorkflow.Start(new OrderStep("a")).Named("order-fulfilment").Build();
        workflow.Name.Should().Be("order-fulfilment");

        var unnamed = JobWorkflow.Start(new OrderStep("a")).Build();
        unnamed.Name.Should().BeNull();

        var blank = () => JobWorkflow.Start(new OrderStep("a")).Named("   ");
        blank.Should().Throw<ArgumentException>();

        var padded = () => JobWorkflow.Start(new OrderStep("a")).Named(" padded");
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
