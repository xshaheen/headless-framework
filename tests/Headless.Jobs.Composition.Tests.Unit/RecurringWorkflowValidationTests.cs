// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>What a recurring workflow refuses at registration, before anything is stored.</summary>
public sealed class RecurringWorkflowValidationTests : TestBase
{
    private static readonly DateTimeOffset _Instant = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("absolute-deadline", "*absolute deadline*")]
    [InlineData("absolute-step-time", "*absolute scheduled time*")]
    [InlineData("signal-wait", "*cannot wait for a signal*")]
    [InlineData("tenant", "*system scoped*")]
    [InlineData("options-retries", "*from each step's own options*")]
    [InlineData("then-culture", "*not a valid culture name*")]
    [InlineData("catch-ui-culture", "*not a valid culture name*")]
    public async Task should_refuse_a_workflow_that_cannot_repeat(string shape, string expected)
    {
        using var host = new HostBuilder()
            .UseEnvironment(EnvironmentNames.Test)
            .ConfigureServices(static services =>
                services.AddHeadlessJobs(static jobs =>
                {
                    jobs.AddModule<RecurringWorkflowTestModule>();
                    jobs.DisableBackgroundServices();
                })
            )
            .Build();
        await host.StartAsync(AbortToken);
        var scheduler = host.Services.GetRequiredService<IJobScheduler>();
        var options = string.Equals(shape, "options-retries", StringComparison.Ordinal)
            ? new RecurringJobOptions { Retries = 1 }
            : null;

        var act = () => scheduler.ScheduleRecurringAsync(_Workflow(shape), "0 0 0 1 1 *", options, AbortToken);

        await act.Should().ThrowAsync<JobValidationException>().WithMessage(expected);
        var store = host.Services.GetRequiredService<IJobPersistenceProvider>();
        (await store.GetCronJobsAsync(predicate: null, AbortToken)).Should().BeEmpty();
        await host.StopAsync(CancellationToken.None);
    }

    private static JobWorkflow _Workflow(string shape)
    {
        var args = new RecurringFirstArgs(shape);

        var builder = shape switch
        {
            "absolute-step-time" => JobWorkflow.Start(args, _Instant),
            "tenant" => JobWorkflow.Start(args, new JobOptions { TenantId = "tenant-a" }),
            _ => JobWorkflow.Start(args),
        };

        if (string.Equals(shape, "absolute-deadline", StringComparison.Ordinal))
        {
            builder.Deadline(_Instant);
        }
        else if (string.Equals(shape, "signal-wait", StringComparison.Ordinal))
        {
            builder.Root.WaitFor(JobsSignalScenarios.PaymentKeyV1, "order-1", TimeSpan.FromMinutes(1));
        }
        else if (string.Equals(shape, "then-culture", StringComparison.Ordinal))
        {
            builder.Root.Then(new RecurringSecondArgs(shape), new JobOptions { Culture = "not a culture" });
        }
        else if (string.Equals(shape, "catch-ui-culture", StringComparison.Ordinal))
        {
            builder
                .Root.Then(new RecurringSecondArgs(shape))
                .Catch(new RecurringSecondArgs(shape), new JobOptions { UICulture = "not a culture" });
        }

        return builder.Build();
    }
}
