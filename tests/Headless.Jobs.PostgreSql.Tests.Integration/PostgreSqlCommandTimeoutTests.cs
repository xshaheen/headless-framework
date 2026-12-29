// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Jobs;
using Headless.Testing.Tests;
using Npgsql;

namespace Tests;

/// <summary>
/// A store statement that ran past its timeout reaches the caller after one attempt, although Npgsql calls it
/// transient, while a fault such as a deadlock is still retried.
/// </summary>
[Collection<PostgreSqlJobsClaimsCollection>]
public sealed class PostgreSqlCommandTimeoutTests(PostgreSqlJobsCoordinationFixture fixture) : TestBase
{
    private static readonly DateTimeOffset _PastDue = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private sealed record SeededRows(TimeJobEntity TimeJob, CronJobEntity CronJob, Guid OccurrenceId);

    // The marker picks the statement that fails, so a call's later statements are covered as well as its first.
    [Theory]
    [InlineData("read a job", "time_jobs")]
    [InlineData("page jobs", "time_jobs")]
    [InlineData("read the store clock", "clock_timestamp")]
    [InlineData("peek due jobs", "time_jobs")]
    [InlineData("requeue a job", "UPDATE")]
    [InlineData("read why a requeue was refused", "SELECT \"status\",")]
    [InlineData("release a join", "UPDATE")]
    [InlineData("read a released join", "SELECT \"id\", \"scheduled_at\" FROM")]
    [InlineData("release a workflow completion", "UPDATE")]
    [InlineData("acquire a job", "time_jobs")]
    [InlineData("acquire an occurrence", "cron_job_occurrences")]
    [InlineData("defer a stale definition", "SELECT")]
    [InlineData("write a deferral", "UPDATE")]
    [InlineData("advance a schedule", "UPDATE")]
    [InlineData("read an advanced schedule", "SELECT")]
    [InlineData("edit a definition", "UPDATE")]
    [InlineData("sweep idempotency reservations", "DELETE")]
    [InlineData("read expired jobs", "time_jobs")]
    public async Task a_statement_that_ran_past_its_timeout_is_sent_once(string call, string marker)
    {
        var ct = AbortToken;
        var fault = new CommandFault(_CommandTimeout, marker);
        await using var host = await _StartAsync(fault, ct);
        var rows = await _SeedAsync(host.Persistence, ct);
        fault.Arm();

        var act = () => _RunAsync(call, host.Persistence, rows, ct);

        // A call may wrap the fault, so only the root cause is the same for every call.
        (await act.Should().ThrowAsync<Exception>()).Which.GetBaseException().Should().BeOfType<TimeoutException>();
        fault.Commands.Should().Be(1);
    }

    [Fact]
    public async Task a_deadlocked_statement_is_still_retried()
    {
        var ct = AbortToken;
        var fault = new CommandFault(_Deadlock, "UPDATE");
        await using var host = await _StartAsync(fault, ct);
        var rows = await _SeedAsync(host.Persistence, ct);
        fault.Arm();

        var deferred = await host.Persistence.DeferStaleFingerprintDefinitionAsync(_Defer(rows.CronJob), ct);

        deferred.Should().BeTrue();
        fault.Commands.Should().Be(2);
    }

    [Fact]
    public async Task a_deadlocked_definition_edit_is_replayed_and_saved_once()
    {
        var ct = AbortToken;
        var fault = new CommandFault(_Deadlock, "UPDATE");
        await using var host = await _StartAsync(fault, ct);
        var rows = await _SeedAsync(host.Persistence, ct);
        rows.CronJob.Description = "edited";
        fault.Arm();

        var updated = await host.Persistence.UpdateCronJobsAsync([rows.CronJob], ct);

        updated.Should().Be(1);
        fault.Commands.Should().Be(2);
        (await host.Persistence.GetCronJobByIdAsync(rows.CronJob.Id, ct))!.Description.Should().Be("edited");
    }

    private static Task _RunAsync(string call, IJobPersistenceProvider store, SeededRows rows, CancellationToken ct) =>
        call switch
        {
            "read a job" => store.GetTimeJobByIdAsync(rows.TimeJob.Id, ct),
            "page jobs" => store.GetTimeJobsPaginatedAsync(null, 1, 10, ct),
            "read the store clock" => store.ReleaseCompletedJoinAsync(rows.TimeJob.Id, ct),
            "peek due jobs" => store.GetEarliestTimeJobsAsync(ct),
            "requeue a job" => store.RequeueTimeJobAsync(rows.TimeJob.Id, traceParent: null, ct),
            "read why a requeue was refused" => store.RequeueTimeJobAsync(rows.TimeJob.Id, traceParent: null, ct),
            "release a join" => store.ReleaseCompletedJoinAsync(rows.TimeJob.Id, ct),
            "read a released join" => store.ReleaseCompletedJoinAsync(rows.TimeJob.Id, ct),
            "release a workflow completion" => store.ReleaseWorkflowCompletionAsync(rows.TimeJob.Id, ct),
            "acquire a job" => store.AcquireImmediateTimeJobsAsync([rows.TimeJob.Id], ct),
            "acquire an occurrence" => store.AcquireImmediateCronOccurrencesAsync([rows.OccurrenceId], ct),
            "defer a stale definition" => store.DeferStaleFingerprintDefinitionAsync(_Defer(rows.CronJob), ct),
            "write a deferral" => store.DeferStaleFingerprintDefinitionAsync(_Defer(rows.CronJob), ct),
            "advance a schedule" => store.AdvanceCronScheduleAsync(_Advance(rows.CronJob), ct),
            "read an advanced schedule" => store.AdvanceCronScheduleAsync(_Advance(rows.CronJob), ct),
            "edit a definition" => store.UpdateCronJobsAsync([rows.CronJob], ct),
            "sweep idempotency reservations" => store.DeleteExpiredIdempotencyReservationsAsync(ct),
            "read expired jobs" => store.PurgeFinishedJobsAsync(
                new FinishedJobPurgeRequest
                {
                    SucceededRetention = TimeSpan.FromDays(1),
                    MaxBatchSize = 10,
                    MaxBatches = 1,
                },
                ct
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(call), call, message: null),
        };

    private Task<StartedJobsHost> _StartAsync(CommandFault fault, CancellationToken cancellationToken) =>
        fixture.StartHostAsync(
            "command-timeout",
            waitForStampOwner: true,
            stopBackgroundRecovery: true,
            interceptor: fault,
            cancellationToken: cancellationToken
        );

    private static async Task<SeededRows> _SeedAsync(IJobPersistenceProvider store, CancellationToken cancellationToken)
    {
        var timeJob = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "command-timeout",
            ScheduledAt = _PastDue,
        };
        await store.AddTimeJobsAsync([timeJob], cancellationToken);
        var cronJob = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "command-timeout",
            Expression = "* * * * *",
        };
        await store.InsertCronJobsAsync([cronJob], cancellationToken);
        var occurrence = new CronJobOccurrenceEntity
        {
            Id = Guid.NewGuid(),
            CronJobId = cronJob.Id,
            ScheduledAt = _PastDue,
        };
        await store.InsertCronJobOccurrencesAsync([occurrence], cancellationToken);
        var stored = await store.GetCronJobByIdAsync(cronJob.Id, cancellationToken);

        return new SeededRows(timeJob, stored!, occurrence.Id);
    }

    private static CronFingerprintDeferRequest _Defer(CronJobEntity definition) =>
        new()
        {
            CronJobId = definition.Id,
            ExpectedScheduleRevision = definition.ScheduleRevision,
            ObservedReconciledThrough = definition.ReconciledThrough,
            ObservedEvaluationFingerprint = definition.EvaluationFingerprint,
            InitialDelay = TimeSpan.FromMinutes(1),
            MaximumDelay = TimeSpan.FromMinutes(5),
        };

    private static CronScheduleAdvance _Advance(CronJobEntity definition) =>
        new()
        {
            CronJobId = definition.Id,
            ObservedReconciledThrough = definition.ReconciledThrough,
            ObservedNextDueAt = definition.NextDueAt,
            ExpectedScheduleRevision = definition.ScheduleRevision,
            ReconciledThrough = definition.ReconciledThrough.AddMinutes(1),
            NextDueAt = definition.NextDueAt.AddMinutes(1),
        };

    private static NpgsqlException _CommandTimeout(TimeoutException timeout) =>
        new("Exception while reading from stream", timeout);

    private static PostgresException _Deadlock(TimeoutException _) =>
        new("deadlock detected", "ERROR", "ERROR", PostgresErrorCodes.DeadlockDetected);

    // Once armed, counts the statements that hold the marker and fails the first before it is sent.
    private sealed class CommandFault(Func<TimeoutException, Exception> createFailure, string marker)
        : JobsCommandInterceptor
    {
        private int _commands;
        private volatile bool _armed;

        public int Commands => Volatile.Read(ref _commands);

        public void Arm() => _armed = true;

        public override void CommandExecuting(DbCommand command)
        {
            if (
                _armed
                && command.CommandText.Contains(marker, StringComparison.Ordinal)
                && Interlocked.Increment(ref _commands) == 1
            )
            {
                throw createFailure(new TimeoutException("The injected command timeout."));
            }
        }
    }
}
