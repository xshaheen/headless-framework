// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>
/// The failure fingerprint on a relational store: a failure or retry write stores the fingerprint the executor
/// carries, a failure the store writes itself stores the fixed fingerprint of its cause in the same conditional
/// update, only the winning write stores one when two writers race to end a run, and a requeue clears it.
/// </summary>
public abstract class JobsFailureFingerprintConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    private const string _Function = "fingerprint-job";
    private const string _Carried = "v1:0123456789abcdef";
    private const string _RetryCarried = "v1:fedcba9876543210";

    [Fact]
    public virtual async Task failure_and_retry_writes_store_the_carried_fingerprint()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("fingerprint-carried", ct);
        var job = await _SeedRunningTimeJobAsync(host.OwnerTag, lapsed: false, ct, NodeDeathPolicy.Retry);
        var occurrence = await _SeedRunningOccurrenceAsync(host.OwnerTag, NodeDeathPolicy.Retry, lapsed: false, ct);

        var retry = _State(job, host.OwnerTag)
            .SetProperty(x => x.RetryCount, 1)
            .SetProperty(x => x.FailureFingerprint, _RetryCarried);
        (await host.Persistence.UpdateTimeJobAsync(retry, ct)).Should().Be(1);
        (await _FingerprintAsync(fixture.QualifiedTimeJobsTable, job, ct)).Should().Be(_RetryCarried);

        var failure = _State(job, host.OwnerTag)
            .SetProperty(x => x.Status, JobStatus.Failed)
            .SetProperty(x => x.ExceptionDetails, "boom")
            .SetProperty(x => x.FailureFingerprint, _Carried);
        (await host.Persistence.UpdateTimeJobAsync(failure, ct)).Should().Be(1);
        (await _FingerprintAsync(fixture.QualifiedTimeJobsTable, job, ct)).Should().Be(_Carried);

        var occurrenceFailure = _State(occurrence, host.OwnerTag)
            .SetProperty(x => x.Status, JobStatus.Failed)
            .SetProperty(x => x.ExceptionDetails, "boom")
            .SetProperty(x => x.FailureFingerprint, _Carried);
        (await host.Persistence.UpdateCronJobOccurrenceAsync(occurrenceFailure, ct)).Should().Be(1);
        (await _FingerprintAsync(fixture.QualifiedCronJobOccurrencesTable, occurrence, ct)).Should().Be(_Carried);
    }

    [Theory]
    [InlineData("lease-lapsed", true, JobFailureFingerprints.LeaseLapsed)]
    [InlineData("dead-node", true, JobFailureFingerprints.NodeNotAlive)]
    [InlineData("shutdown", false, JobFailureFingerprints.InterruptedByShutdown)]
    public virtual async Task store_written_failure_stores_its_cause_fingerprint(
        string cause,
        bool lapsed,
        string expectedFingerprint
    )
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync($"fingerprint-{cause}", ct);
        var owner = cause is "dead-node" ? "fingerprint-dead@1" : host.OwnerTag;
        var job = await _SeedRunningTimeJobAsync(owner, lapsed, ct);
        var occurrence = await _SeedRunningOccurrenceAsync(owner, NodeDeathPolicy.MarkFailed, lapsed, ct);

        switch (cause)
        {
            case "lease-lapsed":
                (await host.Persistence.ReclaimStalledTimeJobsAsync(ct)).Total.Should().Be(1);
                (await host.Persistence.ReclaimStalledCronJobOccurrencesAsync(ct)).Total.Should().Be(1);
                break;
            case "dead-node":
                (await host.Persistence.ReleaseDeadNodeTimeJobResourcesAsync(owner, ct)).Total.Should().Be(1);
                (await host.Persistence.ReleaseDeadNodeOccurrenceResourcesAsync(owner, ct)).Total.Should().Be(1);
                break;
            case "shutdown":
                (
                    await host.Persistence.SettleInterruptedTimeJobAsync(
                        JobsLeaseTables.TimeJob(job, 1),
                        "host stopped",
                        null,
                        ct
                    )
                )
                    .Should()
                    .Be(JobStatus.Failed);
                (
                    await host.Persistence.SettleInterruptedCronJobOccurrenceAsync(
                        JobsLeaseTables.CronOccurrence(occurrence, 1),
                        "host stopped",
                        ct
                    )
                )
                    .Should()
                    .Be(1);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(cause));
        }

        (await _FingerprintAsync(fixture.QualifiedTimeJobsTable, job, ct)).Should().Be(expectedFingerprint);
        (await _FingerprintAsync(fixture.QualifiedCronJobOccurrencesTable, occurrence, ct))
            .Should()
            .Be(expectedFingerprint);
    }

    [Fact]
    public virtual async Task only_the_winning_write_stores_a_fingerprint_when_two_writers_race_to_fail_a_run()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("fingerprint-race", ct);
        // Repeated so both orders of the race are exercised; each round asserts whichever order happened.
        for (var round = 0; round < 10; round++)
        {
            var job = await _SeedRunningTimeJobAsync(host.OwnerTag, lapsed: true, ct);
            var failure = _State(job, host.OwnerTag)
                .SetProperty(x => x.Status, JobStatus.Failed)
                .SetProperty(x => x.ExceptionDetails, "boom")
                .SetProperty(x => x.FailureFingerprint, _Carried);

            var executor = Task.Run(() => host.Persistence.UpdateTimeJobAsync(failure, ct), ct);
            var sweep = Task.Run(() => host.Persistence.ReclaimStalledTimeJobsAsync(ct), ct);
            var executorWrote = await executor;
            var sweepWrote = (await sweep).Total;

            (executorWrote + sweepWrote).Should().Be(1, "exactly one writer ends the run");
            (await _FingerprintAsync(fixture.QualifiedTimeJobsTable, job, ct))
                .Should()
                .Be(executorWrote == 1 ? _Carried : JobFailureFingerprints.LeaseLapsed);
        }
    }

    [Fact]
    public virtual async Task requeue_clears_the_fingerprint()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("fingerprint-requeue", ct);
        var job = await _SeedRunningTimeJobAsync(host.OwnerTag, lapsed: true, ct);
        (await host.Persistence.ReclaimStalledTimeJobsAsync(ct)).Total.Should().Be(1);
        (await _FingerprintAsync(fixture.QualifiedTimeJobsTable, job, ct))
            .Should()
            .Be(JobFailureFingerprints.LeaseLapsed);

        (await host.Persistence.RequeueTimeJobAsync(job, traceParent: null, ct))
            .Should()
            .Be(JobRequeueOutcome.Requeued);

        (await _FingerprintAsync(fixture.QualifiedTimeJobsTable, job, ct)).Should().BeNull();
    }

    private async Task<Guid> _SeedRunningTimeJobAsync(
        string owner,
        bool lapsed,
        CancellationToken cancellationToken,
        NodeDeathPolicy policy = NodeDeathPolicy.MarkFailed
    )
    {
        var id = Guid.NewGuid();
        // Wide margins, so database-clock drift between seed and sweep cannot flip a row between lapsed and live.
        await fixture.SeedTimeJobAsync(
            id,
            _Function,
            (int)JobStatus.InProgress,
            owner,
            cancellationToken,
            policy,
            DateTime.UtcNow.AddMinutes(lapsed ? -5 : 10)
        );

        return id;
    }

    private async Task<Guid> _SeedRunningOccurrenceAsync(
        string owner,
        NodeDeathPolicy policy,
        bool lapsed,
        CancellationToken cancellationToken
    )
    {
        var cronId = Guid.NewGuid();
        var occurrence = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await fixture.SeedCronJobAsync(cronId, _Function, "* * * * *", policy, cancellationToken);
        await fixture.SeedCronOccurrenceAsync(
            occurrence,
            cronId,
            (int)JobStatus.InProgress,
            owner,
            policy,
            now.AddMinutes(lapsed ? -5 : 10),
            now.AddMinutes(-1),
            cancellationToken
        );

        return occurrence;
    }

    private static JobExecutionState _State(Guid id, string owner) =>
        new()
        {
            FunctionName = _Function,
            JobId = id,
            ClaimOwner = owner,
            ClaimGeneration = 1,
        };

    private Task<string?> _FingerprintAsync(string table, Guid id, CancellationToken cancellationToken) =>
        fixture.QuerySingleRowAsync(
            $"SELECT \"FailureFingerprint\" FROM {table} WHERE \"Id\" = @id;",
            static async (reader, ct) => await reader.IsDBNullAsync(0, ct) ? null : reader.GetString(0),
            $"Row {id} not found in {table}.",
            cancellationToken,
            ("@id", id)
        );
}
