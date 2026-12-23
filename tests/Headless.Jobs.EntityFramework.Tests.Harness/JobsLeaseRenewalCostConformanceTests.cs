// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>
/// What one lease-renewal tick of a running job costs the store. Every running job renews on each
/// <c>LeaseRenewalInterval</c>, so a fleet's renewal load is this cost times its running jobs: the renewal of a running
/// row must be a single statement, not a probe plus a transaction around the fenced update.
/// </summary>
public abstract class JobsLeaseRenewalCostConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    /// <summary>Counts the round trips a store makes on the connections the Jobs context creates.</summary>
    protected abstract JobsRoundTripMeter CreateMeter();

    [Fact]
    public virtual async Task a_running_time_job_renews_its_lease_without_a_probe_or_a_transaction()
    {
        var ct = AbortToken;
        await fixture.ResetDatabaseAsync(ct);
        using var meter = CreateMeter();
        using var host = fixture.BuildHost("renewal-cost", interceptor: meter);
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync(host, ct);
        await host.StartAsync(ct);

        try
        {
            var owner = host.Services.GetRequiredService<INodeMembership>().GetOwnerTag()!;
            var id = Guid.NewGuid();
            await fixture.SeedTimeJobAsync(
                id,
                "Job",
                (int)JobStatus.InProgress,
                owner,
                ct,
                // wall-clock: the real host renews against the system clock, so the seeded lease must lie in its future.
                lockedUntil: DateTime.UtcNow.AddMinutes(5)
            );
            var store = _Store(host);

            // Warm the context model and the pool so the measured call counts only its own statements.
            (await store.RenewTimeJobLeaseAsync(JobsLeaseTables.TimeJob(id, 1), owner, slideDescendants: false, ct))
                .Should()
                .Be(JobLeaseRenewalResult.Active);

            // A tick of a running leaf time job renews the lease and reads durable cancellation in one statement.
            var leafTick = await meter.MeasureAsync(() =>
                store.RenewTimeJobLeaseAsync(JobsLeaseTables.TimeJob(id, 1), owner, slideDescendants: false, ct)
            );

            // A chain parent also slides waiting continuations under its claim.
            var chainTick = await meter.MeasureAsync(() =>
                store.RenewTimeJobLeaseAsync(JobsLeaseTables.TimeJob(id, 1), owner, slideDescendants: true, ct)
            );

            // Durable cancellation surfaces in the renewal result itself without a separate poll.
            (await store.RequestTimeJobCancellationAsync(id, ct)).Should().BeTrue();
            var cancelledTick = await meter.MeasureAsync(() =>
                store.RenewTimeJobLeaseAsync(JobsLeaseTables.TimeJob(id, 1), owner, slideDescendants: false, ct)
            );

            _Report("leaf time job tick", leafTick);
            _Report("chain time job tick", chainTick);
            _Report("cancelled leaf time job tick", cancelledTick);
            leafTick.Result.Should().Be(JobLeaseRenewalResult.Active);
            leafTick.Commands.Should().Be(1);
            // No transaction of its own: each statement is one round trip, with no BEGIN or COMMIT around it.
            (leafTick.RoundTrips ?? leafTick.Commands).Should().Be(1);
            chainTick.Result.Should().Be(JobLeaseRenewalResult.Active);
            chainTick.Commands.Should().Be(2);
            (chainTick.RoundTrips ?? chainTick.Commands).Should().Be(2);
            cancelledTick.Result.Should().Be(JobLeaseRenewalResult.Cancelled);
            cancelledTick.Commands.Should().Be(1);
            (cancelledTick.RoundTrips ?? cancelledTick.Commands).Should().Be(1);
        }
        finally
        {
            await host.StopAsync(ct);
        }
    }

    [Fact]
    public virtual async Task a_running_cron_occurrence_renews_its_lease_in_one_statement_without_a_transaction()
    {
        var ct = AbortToken;
        await fixture.ResetDatabaseAsync(ct);
        using var meter = CreateMeter();
        using var host = fixture.BuildHost("renewal-cost-cron", interceptor: meter);
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync(host, ct);
        await host.StartAsync(ct);

        try
        {
            var owner = host.Services.GetRequiredService<INodeMembership>().GetOwnerTag()!;
            var cronId = Guid.NewGuid();
            var occurrenceId = Guid.NewGuid();
            await fixture.SeedCronJobAsync(cronId, "Cron", "* * * * *", NodeDeathPolicy.Retry, ct);
            await fixture.SeedCronOccurrenceAsync(
                occurrenceId,
                cronId,
                (int)JobStatus.InProgress,
                owner,
                NodeDeathPolicy.Retry,
                // wall-clock: the real host renews against the system clock, so the seeded lease must lie in its future.
                DateTime.UtcNow.AddMinutes(5),
                DateTime.UtcNow.AddHours(-1), // wall-clock: an occurrence already due on the host's system clock.
                ct
            );
            var store = _Store(host);
            var row = JobsLeaseTables.CronOccurrence(occurrenceId, 1);

            (await store.RenewCronJobOccurrenceLeaseAsync(row, owner, ct)).Should().Be(JobLeaseRenewalResult.Active);

            var cost = await meter.MeasureAsync(() => store.RenewCronJobOccurrenceLeaseAsync(row, owner, ct));

            _Report("cron occurrence", cost);
            cost.Result.Should().Be(JobLeaseRenewalResult.Active);
            cost.Commands.Should().Be(1);
            // No transaction of its own: each statement is one round trip, with no BEGIN or COMMIT around it.
            (cost.RoundTrips ?? cost.Commands).Should().Be(cost.Commands);
        }
        finally
        {
            await host.StopAsync(ct);
        }
    }

    [Fact]
    public virtual async Task a_workflow_without_a_deadline_pays_no_extra_round_trip_on_renewal()
    {
        var ct = AbortToken;
        await fixture.ResetDatabaseAsync(ct);
        using var meter = CreateMeter();
        using var host = fixture.BuildHost(
            "renewal-cost-wf",
            configureJobs: static jobs => jobs.AddModule<CompensationTestModule>(),
            interceptor: meter
        );
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync(host, ct);
        await host.StartAsync(ct);

        try
        {
            var scheduler = host.Services.GetRequiredService<IJobScheduler>();
            var store = _Store(host);

            var noDeadlineWf = JobWorkflow
                .Named("wf-no-deadline-cost")
                .Start(new CompStepArgs(Guid.NewGuid().ToString("N"), "s1", "ok"), new JobOptions { Retries = 0 });
            var noDeadlineId = await scheduler.EnqueueAsync(noDeadlineWf.Build(), ct);

            var withDeadlineWf = JobWorkflow
                .Named("wf-with-deadline-cost")
                .Deadline(TimeSpan.FromMinutes(10))
                .Start(new CompStepArgs(Guid.NewGuid().ToString("N"), "s1", "ok"), new JobOptions { Retries = 0 });
            var withDeadlineId = await scheduler.EnqueueAsync(withDeadlineWf.Build(), ct);

            var claimed = await store.AcquireImmediateTimeJobsAsync([noDeadlineId, withDeadlineId], ct);
            var claimedNoDl = claimed.Single(j => j.Id == noDeadlineId);
            var claimedWithDl = claimed.Single(j => j.Id == withDeadlineId);

            var noDlToken = JobsLeaseTables.TimeJob(claimedNoDl.Id, claimedNoDl.Lease.Generation);
            var withDlToken = JobsLeaseTables.TimeJob(claimedWithDl.Id, claimedWithDl.Lease.Generation);

            // Warm pools and statement plans.
            (await store.RenewTimeJobLeaseAsync(noDlToken, claimedNoDl.Lease.Holder!, slideDescendants: false, ct))
                .Should()
                .Be(JobLeaseRenewalResult.Active);

            var noDeadlineCost = await meter.MeasureAsync(() =>
                store.RenewTimeJobLeaseAsync(noDlToken, claimedNoDl.Lease.Holder!, slideDescendants: false, ct)
            );
            var withDeadlineCost = await meter.MeasureAsync(() =>
                store.RenewTimeJobLeaseAsync(withDlToken, claimedWithDl.Lease.Holder!, slideDescendants: false, ct)
            );

            _Report("workflow step without deadline", noDeadlineCost);
            _Report("workflow step with deadline", withDeadlineCost);
            noDeadlineCost.Result.Should().Be(JobLeaseRenewalResult.Active);
            noDeadlineCost.Commands.Should().Be(1);
            (noDeadlineCost.RoundTrips ?? noDeadlineCost.Commands).Should().Be(1);
            withDeadlineCost.Result.Should().Be(JobLeaseRenewalResult.Active with { HasWorkflowDeadline = true });
            withDeadlineCost.Commands.Should().Be(1);
            (withDeadlineCost.RoundTrips ?? withDeadlineCost.Commands).Should().Be(1);
        }
        finally
        {
            await host.StopAsync(ct);
        }
    }

    private static void _Report(string kind, JobsStoreCost cost)
    {
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Renewing a {kind}: {cost.Commands} commands, {cost.RoundTrips?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "n/a"} round trips"
        );
    }

    private static IJobPersistenceProvider<TimeJobEntity, CronJobEntity> _Store(IHost host) =>
        host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
}

/// <summary>The store work one call cost, as a provider's client counts it.</summary>
/// <param name="Result">What the measured call returned.</param>
/// <param name="Commands">Statements (batches) the client sent.</param>
/// <param name="RoundTrips">Server round trips, where the client counts them; otherwise <see langword="null"/>.</param>
public sealed record JobsStoreCost(JobLeaseRenewalResult Result, long Commands, long? RoundTrips);

/// <summary>
/// Counts what a call costs on the connections the Jobs context creates. Jobs' lease transitions run raw commands off
/// the context's connection, past EF's command interception, so a meter counts at the ADO.NET client instead.
/// </summary>
public abstract class JobsRoundTripMeter : DbConnectionInterceptor, IDisposable
{
    /// <summary>Runs <paramref name="call"/> and reports what it cost.</summary>
    public abstract Task<JobsStoreCost> MeasureAsync(Func<Task<JobLeaseRenewalResult>> call);

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing) { }
}
