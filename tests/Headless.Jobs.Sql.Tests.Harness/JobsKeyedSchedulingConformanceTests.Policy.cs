// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;

namespace Tests;

public abstract partial class JobsKeyedSchedulingConformanceTests<TFixture>
{
    [Theory]
    [InlineData("host")]
    [InlineData("function")]
    [InlineData("call")]
    public virtual async Task independently_configured_schedulers_preserve_policy_across_restart(string source)
    {
        Task<StartedJobsHost> openHostAsync(string nodeId, int variant, bool resetAndCreate) =>
            Fixture.StartHostAsync(
                nodeId,
                resetDatabase: resetAndCreate,
                createSchema: resetAndCreate,
                start: false,
                configureJobs: options =>
                    JobsKeyedPolicyScenarios.Configure<CoordinatedFacadeRequest>(
                        options,
                        variant,
                        source,
                        JobsCoordinationFixtureExtensions.CoordinatedFacadeFunctionName
                    ),
                cancellationToken: AbortToken
            );

        var request = new CoordinatedFacadeRequest(Guid.NewGuid(), "invoice-42");
        await using (var first = await openHostAsync("policy-a", 0, resetAndCreate: true))
        await using (var second = await openHostAsync("policy-b", 1, resetAndCreate: false))
        {
            await JobsKeyedPolicyScenarios.RunAsync(
                first.Scheduler,
                second.Scheduler,
                first.Persistence,
                request,
                source,
                AbortToken
            );
        }

        await using var restarted = await openHostAsync("policy-restarted", 0, resetAndCreate: false);
        var result = await restarted.Scheduler.ScheduleKeyedAsync(
            new JobKey($"{source}-winner-0"),
            request,
            new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            source is "call" ? JobsKeyedPolicyScenarios.Policy(0) : null,
            AbortToken
        );
        result.Disposition.Should().Be(JobScheduleDisposition.Existing);
        result.Generation.Should().Be(2);
        var row = await restarted.Persistence.GetTimeJobByIdAsync(result.RunId!.Value, AbortToken);
        JobsKeyedPolicyScenarios.AssertPolicy(row!, JobsKeyedPolicyScenarios.Policy(1));
    }
}
