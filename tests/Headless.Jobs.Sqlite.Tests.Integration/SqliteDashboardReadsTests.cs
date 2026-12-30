// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Jobs;

namespace Tests;

/// <summary>Runs the dashboard read conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteDashboardReadsTests(SqliteJobsCoordinationFixture fixture)
    : JobsDashboardReadsConformanceTests<SqliteJobsCoordinationFixture>(fixture)
{
    [Fact]
    public async Task same_second_cancel_fail_and_skip_transitions_strictly_advance_changed_at_and_protect_requeued_rows_from_bulk_delete()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync(
            "sqlite-monotonic-markers",
            waitForStampOwner: true,
            cancellationToken: ct
        );
        var store = host.Persistence;
        var owner = host.OwnerTag;

        const int countPerPath = 100;
        var cancelIds = new Guid[countPerPath];
        var failIds = new Guid[countPerPath];
        var initialJobs = new List<TimeJobEntity>(countPerPath * 2);

        for (var i = 0; i < countPerPath; i++)
        {
            var cancelJob = new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "sqlite-cancel-requeue",
                ScheduledAt = FixedInstants.FarFuture,
            };
            cancelIds[i] = cancelJob.Id;
            initialJobs.Add(cancelJob);

            var failJob = new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "sqlite-fail-requeue",
                ScheduledAt = null,
            };
            failIds[i] = failJob.Id;
            initialJobs.Add(failJob);
        }

        (await store.AddTimeJobsAsync([.. initialJobs], ct)).Should().Be(initialJobs.Count);

        var cronId = Guid.NewGuid();
        await Fixture.SeedCronJobAsync(cronId, "sqlite-cron-marker", "0 0 * * *", NodeDeathPolicy.Retry, ct);
        var occurrenceId = Guid.NewGuid();
        await store.InsertCronJobOccurrencesAsync(
            [
                new CronJobOccurrenceEntity
                {
                    Id = occurrenceId,
                    CronJobId = cronId,
                    Function = "sqlite-cron-marker",
                    ScheduledAt = FixedInstants.LongPast,
                },
            ],
            ct
        );
        var claimedOcc = (await store.AcquireImmediateCronOccurrencesAsync([occurrenceId], ct))
            .Should()
            .ContainSingle()
            .Subject;

        // Claim and fail the second group so its ChangedAt carries sub-second precision via JobsRowSet.
        var claimedFails = await store.AcquireImmediateTimeJobsAsync(failIds, ct);
        claimedFails.Should().HaveCount(countPerPath);

        var insertCancelMarkers = new DateTimeOffset[countPerPath];
        var cancelledMarkers = new DateTimeOffset[countPerPath];
        var failedMarkers = new DateTimeOffset[countPerPath];

        for (var i = 0; i < countPerPath; i++)
        {
            insertCancelMarkers[i] = await _ReadTimeJobMarkerAsync(cancelIds[i], ct);
            (await store.RequestTimeJobCancellationAsync(cancelIds[i], ct)).Should().BeTrue();
            cancelledMarkers[i] = await _ReadTimeJobMarkerAsync(cancelIds[i], ct);
            cancelledMarkers[i].Should().BeAfter(insertCancelMarkers[i]);

            var failClaim = claimedFails[i];
            var claimedMarker = await _ReadTimeJobMarkerAsync(failClaim.Id, ct);
            var failState = new JobExecutionState
            {
                FunctionName = "sqlite-fail-requeue",
                JobId = failClaim.Id,
                ClaimOwner = owner,
                ClaimGeneration = failClaim.Lease.Generation,
            }
                .SetProperty(x => x.Status, JobStatus.Failed)
                .SetProperty(x => x.ExceptionDetails, "boom");
            (await store.UpdateTimeJobAsync(failState, ct)).Should().Be(1);
            failedMarkers[i] = await _ReadTimeJobMarkerAsync(failClaim.Id, ct);
            failedMarkers[i].Should().BeAfter(claimedMarker);
        }

        var occFailState = new JobExecutionState
        {
            FunctionName = "sqlite-cron-marker",
            JobId = occurrenceId,
            ClaimOwner = owner,
            ClaimGeneration = claimedOcc.Lease.Generation,
        }
            .SetProperty(x => x.Status, JobStatus.Failed)
            .SetProperty(x => x.ExceptionDetails, "boom");
        (await store.UpdateCronJobOccurrenceAsync(occFailState, ct)).Should().Be(1);
        var occFailedMarker = await _ReadCronOccurrenceMarkerAsync(occurrenceId, ct);

        // Confirm bulk delete before requeuing all 200 time jobs and the cron occurrence.
        var highWaterBeforeRequeue = (await store.GetLatestChangeMarkerAsync(ct))!.Value;
        var preRequeueTargets = await store.ReadJobOperationScopeAsync(
            new JobOperationScope
            {
                Kind = JobOperationKind.Delete,
                Query = new JobRunQuery(),
                HighWaterMark = highWaterBeforeRequeue,
                ConfirmedAt = highWaterBeforeRequeue,
            },
            after: null,
            chunkSize: 500,
            ct
        );
        preRequeueTargets.Targets.Should().HaveCount((countPerPath * 2) + 1);

        for (var i = 0; i < countPerPath; i++)
        {
            (await store.RequeueTimeJobAsync(cancelIds[i], traceParent: null, ct))
                .Should()
                .Be(JobRequeueOutcome.Requeued);
            var requeuedFromCancel = await _ReadTimeJobMarkerAsync(cancelIds[i], ct);
            requeuedFromCancel.Should().BeAfter(cancelledMarkers[i]);

            (await store.RequeueTimeJobAsync(failIds[i], traceParent: null, ct))
                .Should()
                .Be(JobRequeueOutcome.Requeued);
            var requeuedFromFail = await _ReadTimeJobMarkerAsync(failIds[i], ct);
            requeuedFromFail.Should().BeAfter(failedMarkers[i]);
        }

        (await store.RequeueCronJobOccurrenceAsync(occurrenceId, traceParent: null, ct))
            .Should()
            .Be(JobRequeueOutcome.Requeued);
        var occRequeuedMarker = await _ReadCronOccurrenceMarkerAsync(occurrenceId, ct);
        occRequeuedMarker.Should().BeAfter(occFailedMarker);

        // Both a delete passing markers captured before requeue and a scope read after requeue must delete 0 requeued rows.
        var deletedByCapturedMarker = 0;
        foreach (var target in preRequeueTargets.Targets)
        {
            var removed =
                target.Kind == JobRunKind.TimeJob
                    ? await store.RemoveTimeJobIfUnchangedAsync(target.Id, target.ChangedAt, ct)
                    : await store.RemoveCronJobOccurrenceIfUnchangedAsync(target.Id, target.ChangedAt, ct);
            if (removed)
            {
                deletedByCapturedMarker++;
            }
        }

        deletedByCapturedMarker.Should().Be(0);

        var postRequeueScope = await store.ReadJobOperationScopeAsync(
            new JobOperationScope
            {
                Kind = JobOperationKind.Delete,
                Query = new JobRunQuery(),
                HighWaterMark = highWaterBeforeRequeue,
                ConfirmedAt = highWaterBeforeRequeue,
            },
            after: null,
            chunkSize: 500,
            ct
        );
        postRequeueScope.Targets.Should().BeEmpty();

        // The skip path writes through raw SQL, so a marker already ahead of the clock must still advance and keep the one
        // stored text shape that makes text order the instant order.
        var skipChild = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "sqlite-skip-child",
            RunCondition = RunCondition.OnSuccess,
        };
        var skipRoot = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "sqlite-skip-root",
            ScheduledAt = FixedInstants.FarFuture,
            Children = [skipChild],
        };
        (await store.AddTimeJobsAsync([skipRoot], ct)).Should().Be(2);

        // Ahead of the clock, so the next marker has to be derived from the stored one.
        var futureBoundary = new DateTimeOffset(2035, 6, 15, 12, 34, 56, 999, TimeSpan.Zero);
        (
            await Fixture.ExecuteSqlAsync(
                $"UPDATE {Fixture.QualifiedTimeJobsTable} SET \"ChangedAt\" = @marker WHERE \"Id\" = @id;",
                ct,
                ("@marker", Fixture.InstantParameter(futureBoundary)),
                ("@id", skipChild.Id)
            )
        )
            .Should()
            .Be(1);

        (await store.RequestTimeJobCancellationAsync(skipRoot.Id, ct)).Should().BeTrue();

        var skippedChildRawMarker = await _ReadRawMarkerTextAsync(Fixture.QualifiedTimeJobsTable, skipChild.Id, ct);
        skippedChildRawMarker.Should().Be("2035-06-15 12:34:56.999001+00:00");
        (await _ReadTimeJobMarkerAsync(skipChild.Id, ct)).Should().Be(futureBoundary.AddMicroseconds(1));
    }

    private Task<DateTimeOffset> _ReadTimeJobMarkerAsync(Guid id, CancellationToken ct) =>
        _ReadMarkerInstantAsync(Fixture.QualifiedTimeJobsTable, id, ct);

    private Task<DateTimeOffset> _ReadCronOccurrenceMarkerAsync(Guid id, CancellationToken ct) =>
        _ReadMarkerInstantAsync(Fixture.QualifiedCronJobOccurrencesTable, id, ct);

    private async Task<DateTimeOffset> _ReadMarkerInstantAsync(string table, Guid id, CancellationToken ct)
    {
        var raw = await _ReadRawMarkerTextAsync(table, id, ct);
        return DateTimeOffset.Parse(
            raw,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal
        );
    }

    private Task<string> _ReadRawMarkerTextAsync(string table, Guid id, CancellationToken ct) =>
        Fixture.QuerySingleRowAsync(
            $"SELECT \"ChangedAt\" FROM {table} WHERE \"Id\" = @id;",
            static (reader, _) => Task.FromResult(reader.GetString(0)),
            $"Row {id} not found in {table}.",
            ct,
            ("@id", id)
        );
}
