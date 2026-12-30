// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>
/// Schedules, claims, and renews jobs on a SQLite file in rollback-journal mode while another connection reads the
/// file. In that mode SQLite commits nothing until the read ends, so each write waits and then succeeds.
/// </summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteStoreDuringReadTests(SqliteJobsCoordinationFixture fixture) : TestBase
{
    private const string _Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName;
    private const string _EveryMinute = "* * * * *";

    private StartedJobsHost _host = null!;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        _host = await fixture.StartHostAsync(
            "sqlite-during-read",
            waitForStampOwner: true,
            stopBackgroundRecovery: true,
            cancellationToken: AbortToken
        );
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _host.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_store_the_job_when_another_connection_is_reading()
    {
        // when
        var id = await _RunDuringReadAsync(() =>
            _host.Scheduler.ScheduleAsync(
                new CoordinatedFacadeRequest(Guid.NewGuid(), "during a read"),
                FixedInstants.FarFuture,
                AbortToken
            )
        );

        // then
        (await _host.Persistence.GetTimeJobByIdAsync(id, AbortToken)).Should().NotBeNull();
    }

    [Fact]
    public async Task should_claim_a_due_job_and_its_continuation_when_another_connection_is_reading()
    {
        // given
        var (job, continuation) = await _AddChainAsync();

        // when
        var claimed = await _RunDuringReadAsync(() =>
            _host.Persistence.QueueTimedOutTimeJobsAsync(AbortToken).ToArrayAsync(AbortToken).AsTask()
        );

        // then
        claimed.Should().ContainSingle().Which.Id.Should().Be(job);
        await _ShouldHoldJobAsync(job, JobStatus.Queued);
        await _ShouldHoldJobAsync(continuation, JobStatus.Idle);
    }

    [Fact]
    public async Task should_claim_a_job_that_starts_now_when_another_connection_is_reading()
    {
        // given
        var (job, continuation) = await _AddChainAsync();

        // when
        var claimed = await _RunDuringReadAsync(() =>
            _host.Persistence.AcquireImmediateTimeJobsAsync([job], AbortToken)
        );

        // then
        claimed.Should().ContainSingle().Which.Id.Should().Be(job);
        await _ShouldHoldJobAsync(job, JobStatus.InProgress);
        await _ShouldHoldJobAsync(continuation, JobStatus.Idle);
    }

    [Fact]
    public async Task should_claim_a_due_occurrence_when_another_connection_is_reading()
    {
        // given
        var occurrence = await _AddDueOccurrenceAsync();

        // when
        var claimed = await _RunDuringReadAsync(() =>
            _host.Persistence.QueueTimedOutCronJobOccurrencesAsync(AbortToken).ToArrayAsync(AbortToken).AsTask()
        );

        // then
        claimed.Should().ContainSingle().Which.Id.Should().Be(occurrence);
        await _ShouldHoldOccurrenceAsync(occurrence, JobStatus.Queued);
    }

    [Fact]
    public async Task should_claim_an_occurrence_that_starts_now_when_another_connection_is_reading()
    {
        // given
        var occurrence = await _AddDueOccurrenceAsync();

        // when
        var claimed = await _RunDuringReadAsync(() =>
            _host.Persistence.AcquireImmediateCronOccurrencesAsync([occurrence], AbortToken)
        );

        // then
        claimed.Should().ContainSingle().Which.Id.Should().Be(occurrence);
        await _ShouldHoldOccurrenceAsync(occurrence, JobStatus.InProgress);
    }

    [Fact]
    public async Task should_create_and_claim_the_next_occurrence_when_another_connection_is_reading()
    {
        // given
        var recurring = await _AddRecurringJobAsync();
        var next = new JobManagerDispatchContext(recurring) { FunctionName = _Function, Expression = _EveryMinute };

        // when
        var claimed = await _RunDuringReadAsync(() =>
            _host
                .Persistence.QueueCronJobOccurrencesAsync((FixedInstants.FarFuture, [next]), AbortToken)
                .ToArrayAsync(AbortToken)
                .AsTask()
        );

        // then
        claimed.Should().ContainSingle().Which.CronJobId.Should().Be(recurring);
        await _ShouldHoldOccurrenceAsync(claimed[0].Id, JobStatus.Queued);
    }

    [Fact]
    public async Task should_renew_a_running_job_and_its_continuation_when_another_connection_is_reading()
    {
        // given
        var (job, continuation) = await _AddChainAsync();
        var claimed = await _host.Persistence.AcquireImmediateTimeJobsAsync([job], AbortToken);
        await _ExpireInTheFarFutureAsync(fixture.QualifiedTimeJobsTable);

        // when
        var renewal = await _RunDuringReadAsync(() =>
            _host.Persistence.RenewTimeJobLeaseAsync(
                JobsLeaseTables.TimeJob(job, claimed[0].Lease.Generation),
                _host.OwnerTag,
                cancellationToken: AbortToken
            )
        );

        // then
        renewal.Should().Be(JobLeaseRenewalResult.Active);
        var (jobExpiry, _) = await fixture.ReadTimeJobClaimTimestampsAsync(job, AbortToken);
        jobExpiry.Should().BeBefore(FixedInstants.FarFuture);
        var (continuationExpiry, _) = await fixture.ReadTimeJobClaimTimestampsAsync(continuation, AbortToken);
        continuationExpiry.Should().Be(jobExpiry);
    }

    [Fact]
    public async Task should_renew_a_running_occurrence_when_another_connection_is_reading()
    {
        // given
        var occurrence = await _AddDueOccurrenceAsync();
        var claimed = await _host.Persistence.AcquireImmediateCronOccurrencesAsync([occurrence], AbortToken);
        await _ExpireInTheFarFutureAsync(fixture.QualifiedCronJobOccurrencesTable);

        // when
        var renewal = await _RunDuringReadAsync(() =>
            _host.Persistence.RenewCronJobOccurrenceLeaseAsync(
                JobsLeaseTables.CronOccurrence(occurrence, claimed[0].Lease.Generation),
                _host.OwnerTag,
                AbortToken
            )
        );

        // then
        renewal.Should().Be(JobLeaseRenewalResult.Active);
        var (expiry, _) = await fixture.ReadCronOccurrenceClaimTimestampsAsync(occurrence, AbortToken);
        expiry.Should().BeBefore(FixedInstants.FarFuture);
    }

    // Runs a write while another connection reads the file, and ends the read only once the write waits to commit. The
    // driver waits for the file on the calling thread, so the write gets a thread of its own.
    private async Task<T> _RunDuringReadAsync<T>(Func<Task<T>> write)
    {
        await using var read = await SqliteRollbackJournal.StartReadAsync(fixture.ConnectionString, AbortToken);
        var writing = Task.Run(write, AbortToken);
        await SqliteRollbackJournal.WaitUntilTheWriteWaitsToCommitAsync(fixture.ConnectionString, writing, AbortToken);
        writing.IsCompleted.Should().BeFalse("nothing is acknowledged before it commits");
        await read.DisposeAsync();

        return await writing;
    }

    private async Task<(Guid Job, Guid Continuation)> _AddChainAsync()
    {
        var continuation = new TimeJobEntity { Id = Guid.NewGuid(), Function = _Function };
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = _Function,
            ScheduledAt = FixedInstants.LongPast,
            Children = [continuation],
        };
        await _host.Persistence.AddTimeJobsAsync([job], AbortToken);

        return (job.Id, continuation.Id);
    }

    private async Task<Guid> _AddRecurringJobAsync()
    {
        var id = Guid.NewGuid();
        await fixture.SeedCronJobAsync(id, _Function, _EveryMinute, NodeDeathPolicy.Retry, AbortToken);

        return id;
    }

    private async Task<Guid> _AddDueOccurrenceAsync()
    {
        var id = Guid.NewGuid();
        await fixture.SeedCronOccurrenceAsync(
            id,
            await _AddRecurringJobAsync(),
            (int)JobStatus.Idle,
            ownerId: null,
            NodeDeathPolicy.Retry,
            lockedUntil: null,
            FixedInstants.LongPast,
            AbortToken
        );

        return id;
    }

    // A renewal sets the expiry from the store's clock, so a stored one brings this expiry back to the near future.
    private Task _ExpireInTheFarFutureAsync(string table) =>
        fixture.ExecuteSqlAsync(
            $"UPDATE {table} SET \"LeaseExpiresAt\" = @expiresAt;",
            AbortToken,
            ("@expiresAt", FixedInstants.FarFuture)
        );

    private async Task _ShouldHoldJobAsync(Guid id, JobStatus status) =>
        (await fixture.ReadTimeJobAsync(id, AbortToken)).Should().Be(((int)status, _host.OwnerTag));

    private async Task _ShouldHoldOccurrenceAsync(Guid id, JobStatus status) =>
        (await fixture.ReadCronOccurrenceAsync(id, AbortToken)).Should().Be(((int)status, _host.OwnerTag));
}
