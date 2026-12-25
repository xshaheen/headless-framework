// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>
/// What one ordinary job, with no chain, workflow, or result, costs the store from enqueue to finished. Every job pays
/// this, so a statement or a pooled connection added to one of these steps shows here before it shows as database load.
/// </summary>
public abstract class JobsRunCostConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    /// <summary>Counts the round trips a store makes on the connections the Jobs context creates.</summary>
    protected abstract JobsRoundTripMeter CreateMeter();

    [Fact]
    public virtual async Task an_ordinary_job_runs_on_one_connection_per_step_and_reads_nothing_it_already_knows()
    {
        var ct = AbortToken;
        using var meter = CreateMeter();
        await using var host = await fixture.StartHostAsync("run-cost", interceptor: meter, cancellationToken: ct);

        // The first run builds the context model and the query plans, so the measured one counts only its own work.
        await _RunOneJobAsync(host, meter, ct);
        var (enqueue, claim, open, finish) = await _RunOneJobAsync(host, meter, ct);

        // The store clock that anchors the due time, then the insert.
        enqueue.Commands.Should().Be(2);
        enqueue.Opens.Should().Be(1);

        // The candidate read, the grant, and the descendant walk share a connection. The load of the granted row runs in
        // its own context, because it alone may be retried after the grant committed.
        claim.Commands.Should().Be(4);
        claim.Opens.Should().Be(2);

        // The fenced stamp of the run row, its last attempt number, and the insert.
        open.Commands.Should().Be(3);
        open.Opens.Should().Be(1);
        // Beyond its commands, only BEGIN and COMMIT: the insert takes no savepoint inside the attempt's transaction.
        (open.RoundTrips ?? (open.Commands + 2)).Should().Be(open.Commands + 2);

        // The fenced finish of the run row, the close of its attempt, and the removal of its checkpoints.
        finish.Commands.Should().Be(3);
        finish.Opens.Should().Be(1);
    }

    private static async Task<(
        JobsStoreCost<Guid> Enqueue,
        JobsStoreCost<TimeJobEntity[]> Claim,
        JobsStoreCost<bool> Open,
        JobsStoreCost<int> Finish
    )> _RunOneJobAsync(StartedJobsHost host, JobsRoundTripMeter meter, CancellationToken cancellationToken)
    {
        var store = host.Persistence;

        var enqueue = await meter.MeasureAsync(() => host.Scheduler.EnqueueAsync<CoordinatedJob>(cancellationToken));
        var claim = await meter.MeasureAsync(() =>
            store.AcquireImmediateTimeJobsAsync([enqueue.Result], cancellationToken)
        );
        var job = claim.Result.Should().ContainSingle().Subject;
        var owner = job.Lease.Holder!;
        var startedAt = FixedInstants.LongPastUtc;

        var row = JobsLeaseTables.TimeJob(job.Id, job.Lease.Generation);

        var open = await meter.MeasureAsync(() =>
            store.OpenTimeJobAttemptAsync(row, owner, startedAt, cancellationToken)
        );
        open.Result.Should().BeTrue();

        var succeeded = _State(job, owner)
            .SetProperty(x => x.Status, JobStatus.Succeeded)
            .SetProperty(
                x => x.AttemptEnd,
                new JobAttemptEnd
                {
                    Outcome = JobAttemptOutcome.Succeeded,
                    StartedAt = startedAt,
                    EndedAt = startedAt,
                }
            );
        var finish = await meter.MeasureAsync(() => store.UpdateTimeJobAsync(succeeded, cancellationToken));
        finish.Result.Should().Be(1);
        (await store.GetTimeJobAttemptsAsync(job.Id, cancellationToken))
            .Should()
            .ContainSingle()
            .Which.Outcome.Should()
            .Be(JobAttemptOutcome.Succeeded);

        _Report("Enqueue", enqueue);
        _Report("Claim", claim);
        _Report("Open attempt", open);
        _Report("Finish", finish);

        return (enqueue, claim, open, finish);
    }

    private static JobExecutionState _State(TimeJobEntity job, string owner) =>
        new()
        {
            FunctionName = job.Function,
            JobId = job.Id,
            ClaimOwner = owner,
            ClaimGeneration = job.Lease.Generation,
        };

    private static void _Report<TResult>(string step, JobsStoreCost<TResult> cost)
    {
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{step}: {cost.Commands} commands, {cost.RoundTrips?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "n/a"} round trips, {cost.Opens} opens"
        );
    }
}
