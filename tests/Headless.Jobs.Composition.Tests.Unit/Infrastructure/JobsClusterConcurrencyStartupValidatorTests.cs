// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Tests.Registration;

namespace Tests.Infrastructure;

/// <summary>
/// A job with a cluster-wide limit fails startup, not the first claim, when the store's engine cannot honor the limit.
/// </summary>
public sealed class JobsClusterConcurrencyStartupValidatorTests : TestBase
{
    [Fact]
    public async Task should_fail_startup_when_a_cluster_limited_job_runs_on_sqlite()
    {
        // when
        var act = () => _ValidateAsync(_UseSqlite);

        // then
        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{TestJobs.BillingCloseDay}*ClusterMaxConcurrency*SQLite*PostgreSQL or SQL Server*");
    }

    [Fact]
    public async Task should_pass_when_the_engine_enforces_cluster_limits()
    {
        // when
        var onPostgreSql = () => _ValidateAsync(jobs => jobs.UsePostgreSql("Host=localhost;Database=model_only"));
        var onSqlServer = () => _ValidateAsync(jobs => jobs.UseSqlServer("Server=localhost;Database=model_only"));

        // then
        await onPostgreSql.Should().NotThrowAsync();
        await onSqlServer.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_pass_when_no_job_has_a_cluster_limit()
    {
        // when
        var act = () => _ValidateAsync(_UseSqlite, clusterLimit: false);

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_pass_on_a_host_that_never_claims()
    {
        // when
        var act = () => _ValidateAsync(_UseSqlite, runBackgroundServices: false);

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_pass_on_sqlite_when_a_retention_target_enables_the_builtin_retention_job()
    {
        // given: default JobsRetentionOptions.EnableRetentionJob = true with a registered IRetentionTarget
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<INodeMembership>());
        services.AddRetentionTarget<NoOpRetentionTarget>();
        services.AddHeadlessJobs(jobs =>
        {
            jobs.AddModule<BillingJobsModule>();
            _UseSqlite(jobs);
        });
        await using var provider = services.BuildServiceProvider();

        // when
        var act = () =>
            provider
                .GetServices<IHeadlessStartupValidator>()
                .OfType<JobsClusterConcurrencyStartupValidator>()
                .Single()
                .ValidateAsync(AbortToken);

        // then
        await act.Should().NotThrowAsync();
    }

    private sealed class NoOpRetentionTarget : IRetentionTarget
    {
        public string Name => "noop.target";
        public bool IsEnabled => true;

        public ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(
                new RetentionTargetResult
                {
                    DeletedCount = 0,
                    BatchesExecuted = 0,
                    HasMore = false,
                }
            );
    }

    private static void _UseSqlite(JobsOptionsBuilder jobs) => jobs.UseSqlite("Data Source=jobs.db");

    private static async Task _ValidateAsync(
        Action<JobsOptionsBuilder> useStore,
        bool clusterLimit = true,
        bool runBackgroundServices = true
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<INodeMembership>());
        services.AddHeadlessJobs(jobs =>
        {
            if (!runBackgroundServices)
            {
                jobs.DisableBackgroundServices();
            }

            jobs.AddModule<BillingJobsModule>();

            if (clusterLimit)
            {
                jobs.Tune(TestJobs.BillingCloseDay, job => job.ClusterConcurrency(2));
            }

            useStore(jobs);
        });
        await using var provider = services.BuildServiceProvider();

        await provider
            .GetServices<IHeadlessStartupValidator>()
            .OfType<JobsClusterConcurrencyStartupValidator>()
            .Single()
            .ValidateAsync(AbortToken);
    }
}
