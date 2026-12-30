// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Jobs.Infrastructure;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>Runs the schedule policy scenarios on a relational job store.</summary>
public abstract class JobsSchedulePolicyConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    [Fact]
    public async Task policy_lifecycle()
    {
        await using var host = await _StartHostAsync("policy-lifecycle");

        await JobsSchedulePolicyScenarios.PolicyLifecycleScenarioAsync(host.Services, AbortToken);
    }

    [Fact]
    public async Task time_job_admission()
    {
        await using var host = await _StartHostAsync("policy-admission");

        await JobsSchedulePolicyScenarios.TimeJobAdmissionScenarioAsync(host.Services, AbortToken);
    }

    [Fact]
    public virtual async Task idempotent_replay()
    {
        await using var host = await _StartHostAsync("policy-replay");

        await JobsSchedulePolicyScenarios.IdempotentReplayScenarioAsync(host.Services, AbortToken);
    }

    [Fact]
    public async Task workflow_admission()
    {
        await using var host = await _StartHostAsync("policy-workflow");

        await JobsSchedulePolicyScenarios.WorkflowAdmissionScenarioAsync(host.Services, AbortToken);
    }

    [Fact]
    public virtual async Task cron_projection()
    {
        await using var host = await _StartHostAsync("policy-cron");

        await JobsSchedulePolicyScenarios.CronProjectionScenarioAsync(host.Services, AbortToken);
    }

    [Fact]
    public virtual async Task unit_of_work_admission()
    {
        var ct = AbortToken;
        await fixture.ResetDatabaseAsync(ct);
        await using var host = new StartedJobsHost(
            fixture.BuildCoordinatedEnqueueHost("policy-unit"),
            started: false
        );
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync(host.Host, ct);
        await host.Host.StartAsync(ct);
        host.MarkStarted();
        var scheduler = host.Services.GetRequiredService<IJobScheduler>();
        var name = $"unit-{Guid.NewGuid():N}";
        await scheduler.UpsertSchedulePolicyAsync(new SchedulePolicyBuilder(name).Build(), ct);
        // wall-clock: the store judges admission by its real clock.
        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var asked = now.AddHours(1);
        var accepted = new JobOptions
        {
            SchedulePolicyName = name,
            IdempotencyKey = "accepted",
            IdempotencyTtl = TimeSpan.FromHours(1),
        };
        var request = new CoordinatedFacadeRequest(Guid.NewGuid(), "policy");
        var acceptedId = await scheduler.ScheduleAsync(request, asked, accepted, ct);
        var closed = new SchedulePolicyBuilder(name);

        for (var day = -1; day < 3; day++)
        {
            closed.ExcludeDate(today.AddDays(day));
        }

        await scheduler.UpsertSchedulePolicyAsync(closed.Build(), ct);

        await fixture.RunCoordinatedTransactionAsync(
            host.Services,
            async (_, unit, _, _, innerCt) =>
            {
                (await unit.Jobs.ScheduleAsync(request, asked, accepted, innerCt)).Should().Be(acceptedId);

                var refused = () =>
                    unit.Jobs.ScheduleAsync(request, asked, accepted with { IdempotencyKey = "refused" }, innerCt);
                await refused.Should().ThrowAsync<JobSchedulePolicyRejectedException>();

                // The refusal leaves the unit usable.
                await unit.Jobs.ScheduleAsync(request, asked.AddDays(5), innerCt);
            },
            ct
        );
    }

    private Task<StartedJobsHost> _StartHostAsync(string nodeId) =>
        fixture.StartHostAsync(
            nodeId,
            configureJobs: JobsSchedulePolicyScenarios.Configure,
            runBackgroundServices: true,
            cancellationToken: AbortToken
        );
}
