// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Testing.Tests;
using Npgsql;

namespace Tests;

/// <summary>
/// On a context with <c>EnableRetryOnFailure</c>, a store statement that ran past its timeout reaches the caller after
/// one attempt, although Npgsql calls it transient, while a fault such as a deadlock is still retried.
/// </summary>
[Collection<PostgreSqlRetryingStrategyFixture>]
public sealed class PostgreSqlCommandTimeoutTests(PostgreSqlRetryingStrategyFixture fixture) : TestBase
{
    private static readonly DateTime _PastDue = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private sealed record SeededRows(TimeJobEntity TimeJob, CronJobEntity CronJob, Guid OccurrenceId);

    // The marker picks the statement that fails, so a call's later statements are covered as well as its first.
    [Theory]
    [InlineData("read a job", "time_jobs")]
    [InlineData("page jobs", "time_jobs")]
    [InlineData("read the store clock", "clock_timestamp")]
    [InlineData("peek due jobs", "time_jobs")]
    [InlineData("requeue a job", "UPDATE")]
    [InlineData("read why a requeue was refused", "SELECT t.status")]
    [InlineData("release a join", "UPDATE")]
    [InlineData("read a released join", "SELECT t.")]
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
        var fault = new CommandTimeoutInterceptor(_CommandTimeout, marker);
        await using var host = await _StartAsync(fault, useNativeClaims: true, ct);
        var rows = await _SeedAsync(host.Persistence, ct);
        fault.Arm();

        var act = () => _RunAsync(call, host.Persistence, rows, ct);

        // EF Core wraps the fault of a save, so only the root cause is the same for every call.
        (await act.Should().ThrowAsync<Exception>()).Which.GetBaseException().Should().BeOfType<TimeoutException>();
        fault.Commands.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task the_portable_claim_sends_a_candidate_read_that_ran_past_its_timeout_once(bool cron)
    {
        var ct = AbortToken;
        var fault = new CommandTimeoutInterceptor(_CommandTimeout, cron ? "cron_job_occurrences" : "time_jobs");
        await using var host = await _StartAsync(fault, useNativeClaims: false, ct);
        _ = await _SeedAsync(host.Persistence, ct);
        fault.Arm();

        Func<Task> claim = cron
            ? async () => await host.Persistence.QueueTimedOutCronJobOccurrencesAsync(ct).ToArrayAsync(ct)
            : async () => await host.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);

        (await claim.Should().ThrowAsync<NpgsqlException>()).WithInnerException<TimeoutException>();
        fault.Commands.Should().Be(1);
    }

    [Fact]
    public async Task a_deadlocked_statement_is_still_retried()
    {
        var ct = AbortToken;
        var fault = new CommandTimeoutInterceptor(_Deadlock, "UPDATE");
        await using var host = await _StartAsync(fault, useNativeClaims: true, ct);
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
        // The change stamp follows the save, so the replay starts after the first attempt accepted its changes.
        var fault = new CommandTimeoutInterceptor(_Deadlock, "SET changed_at");
        await using var host = await _StartAsync(fault, useNativeClaims: true, ct);
        var rows = await _SeedAsync(host.Persistence, ct);
        rows.CronJob.Description = "edited";
        fault.Arm();

        var updated = await host.Persistence.UpdateCronJobsAsync([rows.CronJob], ct);

        updated.Should().Be(1);
        fault.Commands.Should().Be(2);
        (await host.Persistence.GetCronJobByIdAsync(rows.CronJob.Id, ct))!.Description.Should().Be("edited");
    }

    private static Task _RunAsync(
        string call,
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        SeededRows rows,
        CancellationToken ct
    ) =>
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

    private Task<StartedJobsHost> _StartAsync(
        CommandTimeoutInterceptor fault,
        bool useNativeClaims,
        CancellationToken cancellationToken
    ) =>
        fixture.StartHostAsync(
            "command-timeout",
            waitForStampOwner: true,
            stopBackgroundRecovery: true,
            useNativeClaims: useNativeClaims,
            interceptor: fault,
            cancellationToken: cancellationToken
        );

    private static async Task<SeededRows> _SeedAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        CancellationToken cancellationToken
    )
    {
        var timeJob = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "command-timeout",
            ExecutionTime = _PastDue,
        };
        await store.AddTimeJobsAsync([timeJob], cancellationToken);
        var cronJob = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "command-timeout",
            Expression = "* * * * *",
        };
        await store.InsertCronJobsAsync([cronJob], cancellationToken);
        var occurrence = new CronJobOccurrenceEntity<CronJobEntity>
        {
            Id = Guid.NewGuid(),
            CronJobId = cronJob.Id,
            ExecutionTime = _PastDue,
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
            ObservedReconciledThroughUtc = definition.ReconciledThroughUtc,
            ObservedEvaluationFingerprint = definition.EvaluationFingerprint,
            InitialDelay = TimeSpan.FromMinutes(1),
            MaximumDelay = TimeSpan.FromMinutes(5),
        };

    private static CronScheduleAdvance _Advance(CronJobEntity definition) =>
        new()
        {
            CronJobId = definition.Id,
            ObservedReconciledThroughUtc = definition.ReconciledThroughUtc,
            ObservedNextDueUtc = definition.NextDueUtc,
            ExpectedScheduleRevision = definition.ScheduleRevision,
            ReconciledThroughUtc = definition.ReconciledThroughUtc.AddMinutes(1),
            NextDueUtc = definition.NextDueUtc.AddMinutes(1),
        };

    private static NpgsqlException _CommandTimeout(TimeoutException timeout) =>
        new("Exception while reading from stream", timeout);

    private static PostgresException _Deadlock(TimeoutException _) =>
        new("deadlock detected", "ERROR", "ERROR", PostgresErrorCodes.DeadlockDetected);
}
