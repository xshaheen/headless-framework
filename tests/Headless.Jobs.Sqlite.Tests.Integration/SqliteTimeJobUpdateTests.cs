// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;

namespace Tests;

/// <summary>Runs the time-job-update conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteTimeJobUpdateTests(SqliteJobsCoordinationFixture fixture)
    : JobsTimeJobUpdateConformanceTests<SqliteJobsCoordinationFixture>(fixture)
{
    [Fact]
    public async Task update_clamps_root_and_carried_descendant_updated_at_to_stored_stamp_when_ahead_of_sqlite_clock()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync(
            "node-sqlite-clamp",
            timeProvider: await Fixture.CreateSkewedNodeClockAsync(TimeSpan.FromHours(-1), ct),
            cancellationToken: ct
        );
        var owner = host.OwnerTag;
        var manager = host.TimeJobs;
        var persistence = host.Persistence;

        var child = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "child",
            RunCondition = RunCondition.OnSuccess,
        };
        var root = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "root",
            ScheduledAt = new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero),
            Children = [child],
        };
        await persistence.AddTimeJobsAsync([root], ct);
        var due = (await persistence.GetEarliestTimeJobsAsync(ct)).Jobs;
        await Fixture.ExecuteSqlAsync(
            $"UPDATE {Fixture.QualifiedTimeJobsTable} SET \"ScheduledAt\" = {Fixture.UtcNowOffsetSqlExpression(-10)} WHERE \"Id\" = @id;",
            ct,
            ("@id", root.Id)
        );
        (await persistence.QueueTimeJobsAsync(due, ct).ToListAsync(ct)).Should().ContainSingle();
        (await Fixture.ReadTimeJobAsync(child.Id, ct)).Should().Be(((int)JobStatus.Idle, owner));

        // Read the detached copy before advancing the stored UpdatedAt stamps so copy.UpdatedAt holds the older claim stamp.
        var copy = (await persistence.GetTimeJobByIdAsync(root.Id, ct))!;
        copy.Description = "edited root";
        copy.ScheduledAt = await Fixture.ReadStoreUtcNowAsync(ct);
        var childCopy = copy.Children.Single();
        childCopy.Description = "edited child";

        // Seed both stored UpdatedAt values ahead of SQLite's current clock so an edit must advance past them rather than step backward or stay equal.
        var futureRootStamp = (await Fixture.ReadStoreUtcNowAsync(ct)).AddMinutes(10);
        var futureChildStamp = futureRootStamp.AddSeconds(5);
        await Fixture.ExecuteSqlAsync(
            $"UPDATE {Fixture.QualifiedTimeJobsTable} SET \"UpdatedAt\" = @updatedAt WHERE \"Id\" = @id;",
            ct,
            ("@updatedAt", Fixture.InstantParameter(futureRootStamp)),
            ("@id", root.Id)
        );
        await Fixture.ExecuteSqlAsync(
            $"UPDATE {Fixture.QualifiedTimeJobsTable} SET \"UpdatedAt\" = @updatedAt WHERE \"Id\" = @id;",
            ct,
            ("@updatedAt", Fixture.InstantParameter(futureChildStamp)),
            ("@id", child.Id)
        );

        var stalePeekBeforeEdit = (await persistence.GetTimeJobByIdAsync(root.Id, ct))!;

        var updateResult = await manager.UpdateAsync(copy, ct);
        updateResult.IsSucceeded.Should().BeTrue(updateResult.Exception?.ToString());

        copy.UpdatedAt.Should().Be(futureRootStamp.AddMicroseconds(1));
        childCopy.UpdatedAt.Should().Be(futureChildStamp.AddMicroseconds(1));

        var (_, storedRootUpdatedAt) = await Fixture.ReadTimeJobClaimTimestampsAsync(root.Id, ct);
        var (_, storedChildUpdatedAt) = await Fixture.ReadTimeJobClaimTimestampsAsync(child.Id, ct);
        storedRootUpdatedAt.Should().Be(futureRootStamp.AddMicroseconds(1));
        storedChildUpdatedAt.Should().Be(futureChildStamp.AddMicroseconds(1));

        // A pre-edit peek holding the old CAS token must be rejected, while a post-edit reread claims cleanly.
        (await persistence.QueueTimeJobsAsync([stalePeekBeforeEdit], ct).ToListAsync(ct)).Should().BeEmpty();
        var reread = (await persistence.GetTimeJobByIdAsync(root.Id, ct))!;
        (await persistence.QueueTimeJobsAsync([reread], ct).ToListAsync(ct)).Should().ContainSingle();
    }

    [Fact]
    public async Task same_millisecond_edit_after_add_invalidates_a_pre_edit_peek_on_sqlite()
    {
        var ct = AbortToken;
        // Sub-millisecond ticks on the host clock mirror normal TimeProvider.GetUtcNow() precision on AddAsync.
        var clockAheadBySubMillisecond = (await Fixture.ReadStoreUtcNowAsync(ct)).AddMinutes(10).AddTicks(4567);
        await using var host = await Fixture.StartHostAsync(
            "node-sqlite-same-ms",
            timeProvider: new FrozenNodeClock(clockAheadBySubMillisecond),
            cancellationToken: ct
        );
        var manager = host.TimeJobs;
        var persistence = host.Persistence;

        var added = await manager.AddAsync(
            new TimeJobEntity
            {
                Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
                Description = "before edit",
                ScheduledAt = new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero),
            },
            ct
        );
        var jobId = added.Id;

        var stalePeek = (await persistence.GetEarliestTimeJobsAsync(ct))
            .Jobs.Should()
            .ContainSingle(x => x.Id == jobId)
            .Subject;
        var copy = (await persistence.GetTimeJobByIdAsync(jobId, ct))!;
        copy.Description = "after edit";
        copy.ScheduledAt = await Fixture.ReadStoreUtcNowAsync(ct);

        var updated = await manager.UpdateAsync(copy, ct);
        updated.IsSucceeded.Should().BeTrue(updated.Exception?.ToString());
        copy.UpdatedAt.Should().BeAfter(stalePeek.UpdatedAt);

        (await persistence.QueueTimeJobsAsync([stalePeek], ct).ToListAsync(ct)).Should().BeEmpty();
        var reread = (await persistence.GetTimeJobByIdAsync(jobId, ct))!;
        var claimed = (await persistence.QueueTimeJobsAsync([reread], ct).ToListAsync(ct))
            .Should()
            .ContainSingle()
            .Subject;
        claimed.Description.Should().Be("after edit");
    }

    [Fact]
    public async Task seeded_cron_position_insert_stores_the_seeded_position_on_sqlite()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync(
            "node-sqlite-cron-seed",
            start: false,
            cancellationToken: ct
        );
        var cron = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "cron-seeded",
            Expression = "* * * * *",
        };
        var reconciledThrough = new DateTimeOffset(2027, 1, 10, 7, 0, 0, TimeSpan.Zero);

        await host.Persistence.InsertCronJobsAsync(
            [cron],
            (_, _) =>
                new CronSchedulePositionSeed
                {
                    ReconciledThrough = reconciledThrough,
                    NextDueAt = reconciledThrough.AddMinutes(1),
                },
            ct
        );

        var stored = await host.Persistence.GetCronJobByIdAsync(cron.Id, ct);
        stored!.ReconciledThrough.Should().Be(reconciledThrough);
        stored.NextDueAt.Should().Be(reconciledThrough.AddMinutes(1));
    }
}
