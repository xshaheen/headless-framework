// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Tabular;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>The import jobs state their own failure policies, so a consumer's host starts without naming them.</summary>
public sealed class TabularImportJobPolicyTests : TestBase
{
    [Fact]
    public async Task should_start_a_host_that_sets_no_default_failure_policy()
    {
        // given
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddHeadlessJobs(jobs => jobs.DisableBackgroundServices());
                services.AddHeadlessTabularImports(tabular => tabular.UseInMemory().UseJobsConfirm());
            })
            .Build();

        // when
        await host.StartAsync(AbortToken);

        // then
        var scheduler = host.Services.GetRequiredService<IJobScheduler>();
        var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var confirm = await scheduler.EnqueueAsync(new TabularImportConfirmArgs("tenant-1", "import-1"), AbortToken);
        var sweep = await scheduler.EnqueueAsync<TabularImportSweepJob>(AbortToken);
        (await store.GetTimeJobByIdAsync(confirm, AbortToken))!.Retries.Should().Be(5);
        (await store.GetTimeJobByIdAsync(sweep, AbortToken))!.Retries.Should().Be(0);
        await host.StopAsync(AbortToken);
    }

    [Fact]
    public void should_keep_retrying_the_confirm_past_the_default_lease()
    {
        // given
        var policy = new TabularImportConfirmFailurePolicy().Build();

        // when
        var span = Enumerable
            .Range(1, policy.DelayedRetries)
            .Aggregate(TimeSpan.Zero, (sum, attempt) => sum + policy.GetDelayedRetryBaseDelay(attempt));

        // then
        span.Should().BeGreaterThan(new TabularImportsOptions().ConfirmLeaseDuration);
    }

    [Fact]
    public void should_retry_a_confirm_failure_that_leaves_the_run_confirming()
    {
        // given
        var policy = new TabularImportConfirmFailurePolicy().Build();

        // when / then
        policy.ShouldFail(new TimeoutException()).Should().BeFalse();
        policy
            .ShouldFail(new TabularException(TabularImportsErrors.TabularImportLeaseConflict("import-1")))
            .Should()
            .BeFalse();
        policy
            .ShouldFail(new TabularException(TabularImportsErrors.TabularImportHandlerNotFound("items")))
            .Should()
            .BeFalse();
    }

    [Fact]
    public void should_end_a_confirm_whose_run_is_settled()
    {
        // given
        var policy = new TabularImportConfirmFailurePolicy().Build();

        // when / then
        policy
            .ShouldFail(new TabularException(TabularImportsErrors.TabularImportBlobMissing("import-1")))
            .Should()
            .BeTrue();
        policy
            .ShouldFail(new TabularException(TabularImportsErrors.TabularImportNotFound("import-1")))
            .Should()
            .BeTrue();
    }
}
