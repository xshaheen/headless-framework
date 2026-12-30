// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Jobs;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// The change marker on a relational store: every write an operator sees raises the row's <c>ChangedAt</c>, stamped by
/// the database in the statement that writes the row and never lower than the row's previous marker; and a change read
/// pages through the rows in passes that reach every write, even one committed after a later stamp or one enlisted in a
/// transaction held open past the overlap window.
/// </summary>
public abstract class JobsChangeMarkerConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    private const string _Function = "change-marker-job";
    private static readonly TimeSpan _WideOverlap = TimeSpan.FromMinutes(5);

    #region Stamp

    [Fact]
    public virtual Task completion_write_stamps_the_database_clock_and_raises_the_marker() =>
        _RunAsync("change-completion", async (store, owner, ct) =>
        {
            var id = await _SeedRunningTimeJobAsync(owner, ct);
            var seeded = await _TimeJobMarkerAsync(id, ct);
            var before = await fixture.ReadStoreUtcNowAsync(ct);

            (await store.UpdateTimeJobAsync(_State(id, owner).SetProperty(x => x.Status, JobStatus.Succeeded), ct))
                .Should()
                .Be(1);

            var after = await fixture.ReadStoreUtcNowAsync(ct);
            var stamped = await _TimeJobMarkerAsync(id, ct);
            stamped.Should().BeAfter(seeded);
            stamped.Should().BeOnOrAfter(before);
            // A write in the clock tick of the write before it goes one step past that write, and so past the clock.
            stamped.Should().BeOnOrBefore(after > seeded ? after : seeded.AddMicroseconds(1));
        });

    [Fact]
    public virtual Task back_to_back_writes_to_one_row_produce_strictly_increasing_markers() =>
        _RunAsync("change-same-tick", async (store, owner, ct) =>
        {
            var id = await _SeedRunningTimeJobAsync(owner, ct);
            List<DateTimeOffset> markers = [await _TimeJobMarkerAsync(id, ct)];

            for (var i = 1; i <= 5; i++)
            {
                (await store.UpdateTimeJobAsync(_State(id, owner).SetProperty(x => x.RetryCount, i), ct))
                    .Should()
                    .Be(1);
                markers.Add(await _TimeJobMarkerAsync(id, ct));
            }

            markers.Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
        });

    [Fact]
    public virtual Task write_after_the_clock_steps_back_still_raises_the_marker() =>
        _RunAsync("change-clock-back", async (store, owner, ct) =>
        {
            var id = await _SeedRunningTimeJobAsync(owner, ct);
            // A marker an hour ahead of the store clock stands for a clock that stepped back after the last write.
            await _WriteMarkerAsync(
                fixture.QualifiedTimeJobsTable,
                id,
                (await fixture.ReadStoreUtcNowAsync(ct)).AddHours(1),
                ct
            );
            var previous = await _TimeJobMarkerAsync(id, ct);

            (await store.UpdateTimeJobAsync(_State(id, owner).SetProperty(x => x.RetryCount, 1), ct)).Should().Be(1);

            var stamped = await _TimeJobMarkerAsync(id, ct);
            stamped.Should().BeAfter(previous);
            (stamped - previous).Should().BeLessThan(TimeSpan.FromMilliseconds(1));
        });

    [Fact]
    public virtual Task time_job_add_and_claims_stamp_the_marker() => _RunAsync("change-claim", async (store, _, ct) =>
        {
            var before = await fixture.ReadStoreUtcNowAsync(ct);
            var scheduled = _TimeJob(FixedInstants.LongPast);
            var immediate = _TimeJob(scheduledAt: null);
            (await store.AddTimeJobsAsync([scheduled, immediate], ct)).Should().Be(2);
            var added = await _TimeJobMarkerAsync(scheduled.Id, ct);
            added.Should().BeOnOrAfter(before).And.BeOnOrBefore(await fixture.ReadStoreUtcNowAsync(ct));
            var immediateAdded = await _TimeJobMarkerAsync(immediate.Id, ct);

            await JobsScenarioClaims.ClaimDueAsync(store, x => x.Id == scheduled.Id, ct);
            (await _TimeJobMarkerAsync(scheduled.Id, ct)).Should().BeAfter(added, "the scheduled claim");

            (await store.AcquireImmediateTimeJobsAsync([immediate.Id], ct)).Should().ContainSingle();
            (await _TimeJobMarkerAsync(immediate.Id, ct)).Should().BeAfter(immediateAdded, "the immediate claim");
        });

    [Fact]
    public virtual Task cron_occurrence_claims_stamp_the_marker() =>
        _RunAsync("change-cron-claim", async (store, _, ct) =>
        {
            var cronId = Guid.NewGuid();
            await fixture.SeedCronJobAsync(cronId, _Function, "* * * * *", NodeDeathPolicy.Retry, ct);
            var before = await fixture.ReadStoreUtcNowAsync(ct);

            var created = await store
                .QueueCronJobOccurrencesAsync(
                    (
                        FixedInstants.FarFuture,
                        [new JobManagerDispatchContext(cronId) { FunctionName = _Function, Expression = "* * * * *" }]
                    ),
                    ct
                )
                .ToArrayAsync(ct);
            var createdMarker = await _OccurrenceMarkerAsync(created.Should().ContainSingle().Subject.Id, ct);
            // A claim in the same clock reading as its insert steps the marker one tick past that reading.
            createdMarker
                .Should()
                .BeOnOrAfter(before)
                .And.BeOnOrBefore((await fixture.ReadStoreUtcNowAsync(ct)).AddMicroseconds(1));

            var idle = Guid.NewGuid();
            await fixture.SeedCronOccurrenceAsync(
                idle,
                cronId,
                (int)JobStatus.Idle,
                ownerId: null,
                NodeDeathPolicy.Retry,
                lockedUntil: null,
                FixedInstants.LongPast,
                ct
            );
            var seeded = await _OccurrenceMarkerAsync(idle, ct);

            (await store.AcquireImmediateCronOccurrencesAsync([idle], ct)).Should().ContainSingle();
            (await _OccurrenceMarkerAsync(idle, ct)).Should().BeAfter(seeded);
        });

    [Fact]
    public virtual Task progress_writes_stamp_the_marker() => _RunAsync("change-progress", async (store, owner, ct) =>
        {
            var timeJob = await _SeedRunningTimeJobAsync(owner, ct);
            var (cronId, occurrence) = await _SeedRunningOccurrenceAsync(owner, ct);
            var timeJobSeeded = await _TimeJobMarkerAsync(timeJob, ct);
            var occurrenceSeeded = await _OccurrenceMarkerAsync(occurrence, ct);

            (await store.UpdateTimeJobProgressAsync(JobsLeaseTables.TimeJob(timeJob, 1), new(40, "halfway"), ct))
                .Should()
                .BeTrue();
            (
                await store.UpdateCronJobOccurrenceProgressAsync(
                    JobsLeaseTables.CronOccurrence(occurrence, 1),
                    new(40, "halfway"),
                    ct
                )
            )
                .Should()
                .BeTrue();

            (await _TimeJobMarkerAsync(timeJob, ct)).Should().BeAfter(timeJobSeeded);
            (await _OccurrenceMarkerAsync(occurrence, ct)).Should().BeAfter(occurrenceSeeded);
            cronId.Should().NotBeEmpty();
        });

    [Fact]
    public virtual Task retry_success_and_failure_writes_stamp_the_marker() =>
        _RunAsync("change-outcomes", async (store, owner, ct) =>
        {
            var retried = await _SeedRunningTimeJobAsync(owner, ct);
            var succeeded = await _SeedRunningTimeJobAsync(owner, ct);
            var (_, failed) = await _SeedRunningOccurrenceAsync(owner, ct);
            var retriedSeeded = await _TimeJobMarkerAsync(retried, ct);
            var succeededSeeded = await _TimeJobMarkerAsync(succeeded, ct);
            var failedSeeded = await _OccurrenceMarkerAsync(failed, ct);

            (await store.UpdateTimeJobAsync(_State(retried, owner).SetProperty(x => x.RetryCount, 1), ct))
                .Should()
                .Be(1);
            (
                await store.UpdateTimeJobAsync(
                    _State(succeeded, owner).SetProperty(x => x.Status, JobStatus.Succeeded),
                    ct
                )
            )
                .Should()
                .Be(1);
            var failure = _State(failed, owner)
                .SetProperty(x => x.Status, JobStatus.Failed)
                .SetProperty(x => x.ExceptionDetails, "boom");
            (await store.UpdateCronJobOccurrenceAsync(failure, ct)).Should().Be(1);

            (await _TimeJobMarkerAsync(retried, ct)).Should().BeAfter(retriedSeeded, "the retry write");
            (await _TimeJobMarkerAsync(succeeded, ct)).Should().BeAfter(succeededSeeded, "the success write");
            (await _OccurrenceMarkerAsync(failed, ct)).Should().BeAfter(failedSeeded, "the failure write");
        });

    [Fact]
    public virtual Task cancel_and_requeue_stamp_the_marker() =>
        _RunAsync("change-cancel-requeue", async (store, owner, ct) =>
        {
            var idle = Guid.NewGuid();
            var failed = Guid.NewGuid();
            await fixture.SeedTimeJobAsync(idle, _Function, (int)JobStatus.Idle, ownerId: null, ct);
            var running = await _SeedRunningTimeJobAsync(owner, ct);
            await fixture.SeedTimeJobAsync(failed, _Function, (int)JobStatus.Failed, ownerId: null, ct);
            var cronId = Guid.NewGuid();
            await fixture.SeedCronJobAsync(cronId, _Function, "* * * * *", NodeDeathPolicy.Retry, ct);
            var failedOccurrence = Guid.NewGuid();
            await fixture.SeedCronOccurrenceAsync(
                failedOccurrence,
                cronId,
                (int)JobStatus.Failed,
                ownerId: null,
                NodeDeathPolicy.Retry,
                lockedUntil: null,
                FixedInstants.LongPast,
                ct
            );
            var seeded = new Dictionary<Guid, DateTimeOffset>
            {
                [idle] = await _TimeJobMarkerAsync(idle, ct),
                [running] = await _TimeJobMarkerAsync(running, ct),
                [failed] = await _TimeJobMarkerAsync(failed, ct),
                [failedOccurrence] = await _OccurrenceMarkerAsync(failedOccurrence, ct),
            };

            (await store.RequestTimeJobCancellationAsync(idle, ct)).Should().BeTrue();
            (await store.RequestTimeJobCancellationAsync(running, ct)).Should().BeTrue();
            (await store.RequeueTimeJobAsync(failed, traceParent: null, ct)).Should().Be(JobRequeueOutcome.Requeued);
            (await store.RequeueCronJobOccurrenceAsync(failedOccurrence, traceParent: null, ct))
                .Should()
                .Be(JobRequeueOutcome.Requeued);

            (await _TimeJobMarkerAsync(idle, ct)).Should().BeAfter(seeded[idle], "cancelling an idle job");
            (await _TimeJobMarkerAsync(running, ct)).Should().BeAfter(seeded[running], "cancelling a running job");
            (await _TimeJobMarkerAsync(failed, ct)).Should().BeAfter(seeded[failed], "requeuing a time job");
            (await _OccurrenceMarkerAsync(failedOccurrence, ct))
                .Should()
                .BeAfter(seeded[failedOccurrence], "requeuing an occurrence");
        });

    [Fact]
    public virtual Task deleting_a_child_stamps_the_surviving_parent() =>
        _RunAsync("change-delete-child", async (store, _, ct) =>
        {
            var parent = _TimeJob(FixedInstants.FarFuture);
            var child = _TimeJob(scheduledAt: null);
            child.ParentId = parent.Id;
            child.RunCondition = RunCondition.OnSuccess;
            (await store.AddTimeJobsAsync([parent, child], ct)).Should().Be(2);
            var seeded = await _TimeJobMarkerAsync(parent.Id, ct);

            (await store.RemoveTimeJobsAsync([child.Id], ct)).Should().Be(1);

            (await _TimeJobMarkerAsync(parent.Id, ct)).Should().BeAfter(seeded);
        });

    [Fact]
    public virtual Task editing_a_time_job_stamps_the_marker() => _RunAsync("change-edit", async (store, _, ct) =>
        {
            var job = _TimeJob(FixedInstants.FarFuture);
            (await store.AddTimeJobsAsync([job], ct)).Should().Be(1);
            var seeded = await _TimeJobMarkerAsync(job.Id, ct);
            var stored = (await store.GetTimeJobByIdAsync(job.Id, ct))!;
            stored.Description = "edited";
            // A value the caller set on the entity never reaches the column: the store owns the marker.
            stored.ChangedAt = FixedInstants.LongPast;

            (await store.UpdateTimeJobsAsync([stored], ct)).Should().Be(1);

            (await _TimeJobMarkerAsync(job.Id, ct)).Should().BeAfter(seeded);
        });

    [Fact]
    public virtual Task cron_add_pause_and_resume_stamp_the_definition_marker() =>
        _RunAsync("change-cron-definition", async (store, _, ct) =>
        {
            var before = await fixture.ReadStoreUtcNowAsync(ct);
            var definition = new CronJobEntity
            {
                Id = Guid.NewGuid(),
                Function = _Function,
                Expression = "0 * * * * *",
                ScheduleRevision = 1,
            };
            (await store.InsertCronJobsAsync([definition], ct)).Should().Be(1);
            var added = await _CronJobMarkerAsync(definition.Id, ct);
            added.Should().BeOnOrAfter(before).And.BeOnOrBefore(await fixture.ReadStoreUtcNowAsync(ct));

            var paused = await store.PauseCronJobAsync(definition.Id, FixedInstants.LongPast, ct);
            paused.Should().NotBeNull();
            var pausedMarker = await _CronJobMarkerAsync(definition.Id, ct);
            pausedMarker.Should().BeAfter(added, "pausing the definition");

            var resumed = await store.ResumeCronJobAsync(
                definition.Id,
                paused!.ScheduleRevision,
                anchor => new CronJobOccurrenceEntity
                {
                    Id = Guid.NewGuid(),
                    CronJobId = definition.Id,
                    Status = JobStatus.Idle,
                    ScheduledAt = anchor.AddMinutes(5),
                },
                FixedInstants.LongPast,
                ct
            );
            resumed.Should().NotBeNull();
            (await _CronJobMarkerAsync(definition.Id, ct)).Should().BeAfter(pausedMarker, "resuming the definition");
        });

    #endregion

    #region Read

    [Fact]
    public virtual Task change_read_returns_rows_in_marker_order_with_the_next_cursor() =>
        _RunAsync("change-read-order", async (store, _, ct) =>
        {
            var cursor = await store.GetChangeStartCursorAsync(ct);
            TimeJobEntity[] jobs = [_TimeJob(null), _TimeJob(null), _TimeJob(null)];
            foreach (var job in jobs)
            {
                (await store.AddTimeJobsAsync([job], ct)).Should().Be(1);
            }

            var page = await store.ReadChangesAsync(cursor, pageSize: 10, TimeSpan.Zero, ct);

            page.Changes.Select(x => x.Id).Should().BeEquivalentTo(jobs.Select(x => x.Id));
            page.Changes.Should().OnlyContain(x => x.Kind == JobChangeKind.TimeJob);
            page.Changes.Select(x => x.ChangedAt).Should().BeInAscendingOrder();
            foreach (var change in page.Changes)
            {
                change.ChangedAt.Should().Be(await _TimeJobMarkerAsync(change.Id, ct));
                change.Version.Should().Be(change.ChangedAt.UtcTicks);
            }

            page.Cursor.TimeJobs.Should().Be(new JobChangePosition(page.Changes[^1].ChangedAt, page.Changes[^1].Id));
            JobChangeCursor.TryParse(page.Cursor.ToString(), out var parsed).Should().BeTrue();
            parsed.Should().Be(page.Cursor);

            var next = await store.ReadChangesAsync(parsed!, pageSize: 10, TimeSpan.Zero, ct);
            next.Changes.Should().BeEmpty("nothing changed since the last read and no overlap window was asked for");
        });

    protected Task VerifyWritesCommittedOutOfStampOrderAreBothReadAsync() =>
        _RunAsync("change-read-out-of-order", async (store, owner, ct) =>
        {
            var earlyId = await _SeedRunningTimeJobAsync(owner, ct);
            var lateId = await _SeedRunningTimeJobAsync(owner, ct);
            var cursor = await store.GetChangeStartCursorAsync(ct);
            var seen = new HashSet<Guid>();

            // The early write stamps its row inside a transaction that commits only after the late write landed.
            await using var connection = fixture.CreateConnection();
            await connection.OpenAsync(ct);
            await using (var transaction = await connection.BeginTransactionAsync(ct))
            {
                await using (var command = connection.CreateCommand())
                {
                    command.Transaction = transaction;
                    command.CommandText = fixture.Sql(
                        $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"ChangedAt\" = {fixture.UtcNowSqlExpression} WHERE \"Id\" = @id;"
                    );
                    JobsCoordinationFixtureExtensions.AddParameter(command, "@id", earlyId);
                    (await command.ExecuteNonQueryAsync(ct)).Should().Be(1);
                }

                (await store.UpdateTimeJobAsync(_State(lateId, owner).SetProperty(x => x.RetryCount, 1), ct))
                    .Should()
                    .Be(1);

                // On PostgreSQL the read returns the late row at once and passes the early stamp; on a store that
                // locks rows on read it waits for the commit. Either way the early row must arrive afterwards.
                var pending = store.ReadChangesAsync(cursor, pageSize: 10, _WideOverlap, ct);
                // real-wait: the read must reach the store first, and a read waiting on a lock raises no signal
                _ = await Task.WhenAny(pending, Task.Delay(TimeSpan.FromSeconds(1), ct));
                await transaction.CommitAsync(ct);
                var first = await pending;
                seen.UnionWith(first.Changes.Select(x => x.Id));
                cursor = first.Cursor;
            }

            for (var read = 0; read < 5 && !seen.IsSupersetOf([earlyId, lateId]); read++)
            {
                var page = await store.ReadChangesAsync(cursor, pageSize: 10, _WideOverlap, ct);
                seen.UnionWith(page.Changes.Select(x => x.Id));
                cursor = page.Cursor;
            }

            seen.Should().Contain([earlyId, lateId]);
        });

    [Fact]
    public virtual Task a_burst_larger_than_a_page_inside_the_overlap_does_not_hide_a_later_write() =>
        _RunAsync("change-read-burst", async (store, _, ct) =>
        {
            const int pageSize = 10;
            var cursor = await store.GetChangeStartCursorAsync(ct);
            var burst = Enumerable.Range(0, 25).Select(_ => _TimeJob(null)).ToArray();
            (await store.AddTimeJobsAsync(burst, ct)).Should().Be(burst.Length);
            var later = _TimeJob(null);
            (await store.AddTimeJobsAsync([later], ct)).Should().Be(1);

            var reads = 0;
            var seenLater = false;
            while (!seenLater && reads < 10)
            {
                var page = await store.ReadChangesAsync(cursor, pageSize, _WideOverlap, ct);
                page.Changes.Count.Should().BeLessThanOrEqualTo(pageSize);
                seenLater = page.Changes.Any(x => x.Id == later.Id);
                cursor = page.Cursor;
                reads++;
            }

            seenLater.Should().BeTrue("successive reads page forward through the pass instead of rereading one page");
            reads.Should().BeLessThanOrEqualTo(3);
        });

    protected async Task VerifyEnlistedTimeJobHeldOpenPastTheWindowReachesAnotherNodesChangeReadAsync()
    {
        var ct = AbortToken;
        await using var writerHost = await fixture.StartCoordinatedEnqueueHostAsync(
            "change-enlisted-writer",
            cancellationToken: ct
        );
        await using var readerHost = await fixture.StartPeerHostAsync("change-enlisted-reader", ct);

        using var readerStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var overlap = TimeSpan.FromMilliseconds(300);
        var reader = readerHost.Persistence;
        var enlisted = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            Request = [],
            ScheduledAt = FixedInstants.FarFuture,
        };
        var autonomous = _TimeJob(null);
        var seen = new ConcurrentDictionary<Guid, byte>();
        var autonomousSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enlistedSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cursor = await reader.GetChangeStartCursorAsync(ct);
        var readLoop = Task.Run(
            async () =>
            {
                try
                {
                    // Back to back: each read is a fresh pass of the change feed, so the reader keeps moving on
                    // while the enlisted transaction stays open.
                    while (!readerStop.IsCancellationRequested)
                    {
                        var page = await reader.ReadChangesAsync(cursor, pageSize: 50, overlap, readerStop.Token);
                        foreach (var change in page.Changes)
                        {
                            seen.TryAdd(change.Id, 0);
                        }

                        if (seen.ContainsKey(autonomous.Id))
                        {
                            autonomousSeen.TrySetResult();
                        }

                        if (seen.ContainsKey(enlisted.Id))
                        {
                            enlistedSeen.TrySetResult();
                        }

                        cursor = page.Cursor;
                        await Task.Yield();
                    }
                }
                catch (OperationCanceledException) when (readerStop.IsCancellationRequested)
                {
                    // The test finished and stopped the reader.
                }
                catch (Exception e)
                {
                    // A dead reader would otherwise leave the awaits below to run into their ceiling.
                    autonomousSeen.TrySetException(e);
                    enlistedSeen.TrySetException(e);
                }
            },
            ct
        );

        try
        {
            await fixture.RunCoordinatedTransactionAsync(
                writerHost.Services,
                async (_, unitOfWork, _, _, innerCt) =>
                {
                    (await unitOfWork.TimeJobs.AddAsync(enlisted, innerCt)).Should().NotBeNull();

                    // real-wait: the overlap window is measured on the database's change-stamp clock, so the enlisted row's stamp has to age past it while another write moves the readers on; no host clock moves the database's
                    await Task.Delay(overlap * 3, innerCt);
                    (await reader.AddTimeJobsAsync([autonomous], innerCt)).Should().Be(1);
                    // A store that locks rows on read blocks the reader on this open transaction, so the reader may
                    // never see the autonomous write before the commit: the wait is best effort, and the assertion
                    // that matters is the one after the commit.
                    try
                    {
                        await autonomousSeen.Task.WaitAsync(TimeSpan.FromSeconds(5), innerCt);
                    }
                    catch (TimeoutException) { }

                    // real-wait: the reader must have read past the overlap window of the enlisted row's stamp on the database's change-stamp clock before the commit lands
                    await Task.Delay(overlap * 3, innerCt);
                },
                ct
            );

            await enlistedSeen.Task.Bounded(TimeSpan.FromSeconds(15));

            seen.Should().ContainKey(enlisted.Id);
        }
        finally
        {
            await readerStop.CancelAsync();
            await readLoop.ContinueWith(static _ => { }, TaskScheduler.Default);
        }
    }

    protected async Task VerifyEnlistedKeyedReplacementHeldOpenPastTheWindowReachesChangeReadForSupersededRowAsync()
    {
        var ct = AbortToken;
        await using var writerHost = await fixture.StartCoordinatedEnqueueHostAsync(
            "change-keyed-writer",
            cancellationToken: ct
        );
        await using var readerHost = await fixture.StartPeerHostAsync("change-keyed-reader", ct);

        using var readerStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var overlap = TimeSpan.FromMilliseconds(300);
        var reader = readerHost.Persistence;
        var key = new JobKey("change-keyed-replace");
        var first = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            Request = [],
            ScheduledAt = FixedInstants.FarFuture,
        };
        var writerManager = writerHost.Services.GetRequiredService<ITimeJobManager>();
        var created = await writerManager.ScheduleKeyedAsync(key, first, cancellationToken: ct);
        created.Disposition.Should().Be(JobScheduleDisposition.Created);
        var firstId = created.RunId!.Value;

        // Age the first generation past the overlap window and advance the store marker with an unrelated write so
        // the reader's start cursor lies past generation 1's creation stamp.
        // real-wait: the overlap window is measured on the database's change-stamp clock; no host clock moves it
        await Task.Delay(overlap * 2, ct);
        var baseline = _TimeJob(null);
        (await reader.AddTimeJobsAsync([baseline], ct)).Should().Be(1);

        var second = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            Request = [],
            ScheduledAt = FixedInstants.FarFuture.AddMinutes(1),
        };
        var autonomous = _TimeJob(null);
        var seen = new ConcurrentDictionary<Guid, byte>();
        var autonomousSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cursor = await reader.GetChangeStartCursorAsync(ct);
        var readLoop = Task.Run(
            async () =>
            {
                try
                {
                    while (!readerStop.IsCancellationRequested)
                    {
                        var page = await reader.ReadChangesAsync(cursor, pageSize: 50, overlap, readerStop.Token);
                        foreach (var change in page.Changes)
                        {
                            seen.TryAdd(change.Id, 0);
                        }

                        if (seen.ContainsKey(autonomous.Id))
                        {
                            autonomousSeen.TrySetResult();
                        }

                        if (seen.ContainsKey(firstId))
                        {
                            firstSeen.TrySetResult();
                        }

                        if (seen.ContainsKey(second.Id))
                        {
                            secondSeen.TrySetResult();
                        }

                        cursor = page.Cursor;
                        await Task.Yield();
                    }
                }
                catch (OperationCanceledException) when (readerStop.IsCancellationRequested)
                {
                    // The test finished and stopped the reader.
                }
                catch (Exception e)
                {
                    autonomousSeen.TrySetException(e);
                    firstSeen.TrySetException(e);
                    secondSeen.TrySetException(e);
                }
            },
            ct
        );

        try
        {
            await fixture.RunCoordinatedTransactionAsync(
                writerHost.Services,
                async (_, unitOfWork, _, _, innerCt) =>
                {
                    var replaced = await unitOfWork.TimeJobs.ScheduleKeyedAsync(
                        key,
                        second,
                        expectedGeneration: 1,
                        cancellationToken: innerCt
                    );
                    replaced.Disposition.Should().Be(JobScheduleDisposition.Replaced);
                    replaced.RunId.Should().Be(second.Id);

                    // real-wait: the overlap window is measured on the database's change-stamp clock, so the superseded row's in-transaction stamp has to age past it before another write moves readers on
                    await Task.Delay(overlap * 3, innerCt);
                    (await reader.AddTimeJobsAsync([autonomous], innerCt)).Should().Be(1);
                    // Best effort: a store that locks rows on read blocks the reader until this transaction commits.
                    try
                    {
                        await autonomousSeen.Task.WaitAsync(TimeSpan.FromSeconds(5), innerCt);
                    }
                    catch (TimeoutException) { }

                    // real-wait: the reader must have moved past the overlap window of the in-transaction stamp before commit
                    await Task.Delay(overlap * 3, innerCt);
                },
                ct
            );

            await Task.WhenAll(firstSeen.Task, secondSeen.Task).Bounded(TimeSpan.FromSeconds(15));

            seen.Should().ContainKey(firstId);
            seen.Should().ContainKey(second.Id);
            (await reader.GetTimeJobByIdAsync(firstId, ct))!.Status.Should().Be(JobStatus.Skipped);
        }
        finally
        {
            await readerStop.CancelAsync();
            await readLoop.ContinueWith(static _ => { }, TaskScheduler.Default);
        }
    }

    #endregion

    #region Helpers

    private async Task _RunAsync(string nodeId, Func<IJobPersistenceProvider, string, CancellationToken, Task> scenario)
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(nodeId, ct);
        await scenario(host.Persistence, host.OwnerTag, ct);
    }

    private async Task<Guid> _SeedRunningTimeJobAsync(string owner, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        await fixture.SeedTimeJobAsync(
            id,
            _Function,
            (int)JobStatus.InProgress,
            owner,
            cancellationToken,
            lockedUntil: FixedInstants.FarFuture
        );
        return id;
    }

    private async Task<(Guid CronId, Guid OccurrenceId)> _SeedRunningOccurrenceAsync(
        string owner,
        CancellationToken cancellationToken
    )
    {
        var cronId = Guid.NewGuid();
        var occurrence = Guid.NewGuid();
        await fixture.SeedCronJobAsync(cronId, _Function, "* * * * *", NodeDeathPolicy.Retry, cancellationToken);
        await fixture.SeedCronOccurrenceAsync(
            occurrence,
            cronId,
            (int)JobStatus.InProgress,
            owner,
            NodeDeathPolicy.Retry,
            FixedInstants.FarFuture,
            FixedInstants.LongPast,
            cancellationToken
        );

        return (cronId, occurrence);
    }

    private static TimeJobEntity _TimeJob(DateTimeOffset? scheduledAt) =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = _Function,
            ScheduledAt = scheduledAt,
        };

    private static JobExecutionState _State(Guid id, string owner) =>
        new()
        {
            FunctionName = _Function,
            JobId = id,
            ClaimOwner = owner,
            ClaimGeneration = 1,
        };

    private Task<DateTimeOffset> _TimeJobMarkerAsync(Guid id, CancellationToken cancellationToken) =>
        _ReadMarkerAsync(fixture.QualifiedTimeJobsTable, id, cancellationToken);

    private Task<DateTimeOffset> _CronJobMarkerAsync(Guid id, CancellationToken cancellationToken) =>
        _ReadMarkerAsync(fixture.QualifiedCronJobsTable, id, cancellationToken);

    private Task<DateTimeOffset> _OccurrenceMarkerAsync(Guid id, CancellationToken cancellationToken) =>
        _ReadMarkerAsync(fixture.QualifiedCronJobOccurrencesTable, id, cancellationToken);

    private Task<DateTimeOffset> _ReadMarkerAsync(string table, Guid id, CancellationToken cancellationToken) =>
        fixture.QuerySingleRowAsync(
            $"SELECT \"ChangedAt\" FROM {table} WHERE \"Id\" = @id;",
            static (reader, _) => Task.FromResult(reader.GetFieldValue<DateTimeOffset>(0)),
            $"Row {id} not found in {table}.",
            cancellationToken,
            ("@id", id)
        );

    private async Task _WriteMarkerAsync(
        string table,
        Guid id,
        DateTimeOffset value,
        CancellationToken cancellationToken
    ) =>
        (
            await fixture.ExecuteSqlAsync(
                $"UPDATE {table} SET \"ChangedAt\" = @value WHERE \"Id\" = @id;",
                cancellationToken,
                ("@id", id),
                ("@value", value)
            )
        )
            .Should()
            .Be(1);

    #endregion
}

/// <summary>
/// The change-marker facts that need keyed jobs, which only server backends support.
/// </summary>
public abstract class JobsServerChangeMarkerConformanceTests<TFixture>(TFixture fixture)
    : JobsChangeMarkerConformanceTests<TFixture>(fixture)
    where TFixture : class, IJobsCoordinationFixture
{
    [Fact]
    public virtual Task enlisted_keyed_replacement_held_open_past_the_window_reaches_change_read_for_superseded_row() =>
        VerifyEnlistedKeyedReplacementHeldOpenPastTheWindowReachesChangeReadForSupersededRowAsync();

    [Fact]
    public virtual Task writes_committed_out_of_stamp_order_are_both_read() =>
        VerifyWritesCommittedOutOfStampOrderAreBothReadAsync();

    [Fact]
    public virtual Task enlisted_time_job_held_open_past_the_window_reaches_another_nodes_change_read() =>
        VerifyEnlistedTimeJobHeldOpenPastTheWindowReachesAnotherNodesChangeReadAsync();
}
