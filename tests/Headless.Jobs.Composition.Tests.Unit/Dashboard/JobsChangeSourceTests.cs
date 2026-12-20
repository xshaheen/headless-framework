// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Dashboard;

public sealed class JobsChangeSourceTests : TestBase
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 5, 9, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task should_batch_read_backs_by_kind_preserve_order_and_emit_removed_for_deleted_rows()
    {
        // given: a page with multiple time jobs, cron occurrences, cron jobs, and one deleted row per kind
        var timeJob1 = Guid.NewGuid();
        var timeJob2 = Guid.NewGuid();
        var missingTimeJob = Guid.NewGuid();
        var occ1 = Guid.NewGuid();
        var occ2 = Guid.NewGuid();
        var missingOcc = Guid.NewGuid();
        var cron1 = Guid.NewGuid();
        var cron2 = Guid.NewGuid();
        var missingCron = Guid.NewGuid();

        var now = _time.GetUtcNow();
        var startCursor = JobChangeCursor.StartAt(now.UtcDateTime.AddSeconds(-10));
        var nextCursor = JobChangeCursor.StartAt(now.UtcDateTime);

        var t1 = now.UtcDateTime.AddTicks(101);
        var t2 = now.UtcDateTime.AddTicks(102);
        var t3 = now.UtcDateTime.AddTicks(103);
        var t4 = now.UtcDateTime.AddTicks(104);
        var t5 = now.UtcDateTime.AddTicks(105);
        var t6 = now.UtcDateTime.AddTicks(106);
        var t7 = now.UtcDateTime.AddTicks(107);
        var t8 = now.UtcDateTime.AddTicks(108);
        var t9 = now.UtcDateTime.AddTicks(109);

        var reader = Substitute.For<IJobsDashboardReader>();
        reader
            .ReadChangesAsync(startCursor, 50, TimeSpan.FromSeconds(5), AbortToken)
            .Returns(
                new JobChangePage
                {
                    Changes =
                    [
                        new JobChange
                        {
                            Kind = JobChangeKind.CronJobOccurrence,
                            Id = occ1,
                            ChangedAt = t1,
                        },
                        new JobChange
                        {
                            Kind = JobChangeKind.TimeJob,
                            Id = timeJob1,
                            ChangedAt = t2,
                        },
                        new JobChange
                        {
                            Kind = JobChangeKind.CronJob,
                            Id = cron1,
                            ChangedAt = t3,
                        },
                        new JobChange
                        {
                            Kind = JobChangeKind.TimeJob,
                            Id = missingTimeJob,
                            ChangedAt = t4,
                        },
                        new JobChange
                        {
                            Kind = JobChangeKind.CronJobOccurrence,
                            Id = occ2,
                            ChangedAt = t5,
                        },
                        new JobChange
                        {
                            Kind = JobChangeKind.CronJob,
                            Id = missingCron,
                            ChangedAt = t6,
                        },
                        new JobChange
                        {
                            Kind = JobChangeKind.TimeJob,
                            Id = timeJob2,
                            ChangedAt = t7,
                        },
                        new JobChange
                        {
                            Kind = JobChangeKind.CronJobOccurrence,
                            Id = missingOcc,
                            ChangedAt = t8,
                        },
                        new JobChange
                        {
                            Kind = JobChangeKind.CronJob,
                            Id = cron2,
                            ChangedAt = t9,
                        },
                    ],
                    Cursor = nextCursor,
                }
            );

        reader
            .GetRunsAsync(JobRunKind.TimeJob, Arg.Any<IReadOnlyCollection<Guid>>(), AbortToken)
            .Returns(
                new Dictionary<Guid, JobRunSummary>
                {
                    [timeJob1] = _RunSummary(timeJob1, JobRunKind.TimeJob, "fn.t1", now),
                    [timeJob2] = _RunSummary(timeJob2, JobRunKind.TimeJob, "fn.t2", now),
                }
            );

        reader
            .GetRunsAsync(JobRunKind.CronJobOccurrence, Arg.Any<IReadOnlyCollection<Guid>>(), AbortToken)
            .Returns(
                new Dictionary<Guid, JobRunSummary>
                {
                    [occ1] = _RunSummary(occ1, JobRunKind.CronJobOccurrence, "fn.o1", now),
                    [occ2] = _RunSummary(occ2, JobRunKind.CronJobOccurrence, "fn.o2", now),
                }
            );

        reader
            .GetCronJobsByIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), AbortToken)
            .Returns(
                new Dictionary<Guid, CronJobEntity>
                {
                    [cron1] = _CronJob(cron1, "fn.c1", now),
                    [cron2] = _CronJob(cron2, "fn.c2", now),
                }
            );

        reader
            .Preview(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<DateTime>(), 1)
            .Returns(new CronSchedulePreview([], "Every minute", ValidationMessage: null));

        var source = new JobsChangeSource("jobs", reader, _time, pageSize: 50, overlapWindow: TimeSpan.FromSeconds(5));

        // when
        var batch = await source.ReadChangesAsync(startCursor.ToString(), AbortToken);

        // then: at most one batched lookup per kind and zero single-row read-backs
        await reader.Received(1).GetRunsAsync(JobRunKind.TimeJob, Arg.Any<IReadOnlyCollection<Guid>>(), AbortToken);
        await reader
            .Received(1)
            .GetRunsAsync(JobRunKind.CronJobOccurrence, Arg.Any<IReadOnlyCollection<Guid>>(), AbortToken);
        await reader.Received(1).GetCronJobsByIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), AbortToken);
        await reader.DidNotReceiveWithAnyArgs().GetRunAsync(default, AbortToken);
        await reader.DidNotReceiveWithAnyArgs().GetCronJobAsync(default, AbortToken);

        batch.Cursor.Should().Be(nextCursor.ToString());
        batch.HasMore.Should().BeFalse();
        batch.Changes.Should().HaveCount(9);
        batch
            .Changes.Select(static c => c.Target.Id)
            .Should()
            .Equal(
                occ1.ToString(),
                timeJob1.ToString(),
                cron1.ToString(),
                missingTimeJob.ToString(),
                occ2.ToString(),
                missingCron.ToString(),
                timeJob2.ToString(),
                missingOcc.ToString(),
                cron2.ToString()
            );

        // Deleted rows emit no projection and keep the change's version.
        batch.Changes[3].Projection.Should().BeNull();
        batch.Changes[3].Version.Should().Be(t4.Ticks.ToString(CultureInfo.InvariantCulture));
        batch.Changes[5].Projection.Should().BeNull();
        batch.Changes[5].Version.Should().Be(t6.Ticks.ToString(CultureInfo.InvariantCulture));
        batch.Changes[7].Projection.Should().BeNull();
        batch.Changes[7].Version.Should().Be(t8.Ticks.ToString(CultureInfo.InvariantCulture));

        // Existing rows carry their projections.
        batch.Changes[0].Projection.Should().NotBeNull();
        batch.Changes[1].Projection.Should().NotBeNull();
        batch.Changes[2].Projection.Should().NotBeNull();
    }

    [Fact]
    public async Task should_skip_all_read_back_queries_when_change_page_is_empty()
    {
        var startCursor = JobChangeCursor.StartAt(_time.GetUtcNow().UtcDateTime);
        var reader = Substitute.For<IJobsDashboardReader>();
        reader
            .ReadChangesAsync(startCursor, 50, TimeSpan.FromSeconds(5), AbortToken)
            .Returns(new JobChangePage { Changes = [], Cursor = startCursor });

        var source = new JobsChangeSource("jobs", reader, _time, pageSize: 50, overlapWindow: TimeSpan.FromSeconds(5));

        var batch = await source.ReadChangesAsync(startCursor.ToString(), AbortToken);

        batch.Changes.Should().BeEmpty();
        batch.HasMore.Should().BeFalse();
        await reader.DidNotReceiveWithAnyArgs().GetRunsAsync(default, default!, AbortToken);
        await reader.DidNotReceiveWithAnyArgs().GetCronJobsByIdsAsync(default!, AbortToken);
        await reader.DidNotReceiveWithAnyArgs().GetRunAsync(default, AbortToken);
        await reader.DidNotReceiveWithAnyArgs().GetCronJobAsync(default, AbortToken);
    }

    private static JobRunSummary _RunSummary(Guid id, JobRunKind kind, string function, DateTimeOffset now) =>
        new()
        {
            Id = id,
            Kind = kind,
            Function = function,
            Status = JobStatus.Succeeded,
            CreatedAt = now,
            ChangedAt = now.UtcDateTime,
        };

    private static CronJobEntity _CronJob(Guid id, string function, DateTimeOffset now) =>
        new()
        {
            Id = id,
            Function = function,
            Expression = "* * * * *",
            CreatedAt = now,
            UpdatedAt = now,
            ChangedAt = now.UtcDateTime,
        };
}
