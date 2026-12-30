// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Jobs;
using Npgsql;

namespace Tests;

/// <summary>Runs the claim-retry conformance suite against PostgreSQL, plus the commands the store must not repeat.</summary>
[Collection<PostgreSqlJobsClaimsCollection>]
public sealed class PostgreSqlClaimRetryConformanceTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsClaimRetryConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture)
{
    protected override Exception CreateTransientClaimFailure() =>
        new PostgresException("deadlock detected", "ERROR", "ERROR", PostgresErrorCodes.DeadlockDetected);

    protected override bool IsInjectedFailure(Exception exception) =>
        exception is PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task loading_claimed_rows_does_not_repeat_a_load_that_ran_past_its_timeout(bool cron)
    {
        var ct = AbortToken;
        // Only a load selects the culture, so the statements that grant the claim pass through.
        var fault = new StatementTimeoutFault("culture");
        await using var host = await Fixture.StartHostAsync(
            "load-timeout",
            waitForStampOwner: true,
            stopBackgroundRecovery: true,
            interceptor: fault,
            cancellationToken: ct
        );
        var id = cron ? await SeedOccurrenceAsync(host.Persistence, ct) : await SeedTimeJobAsync(host.Persistence, ct);
        fault.Arm();

        Func<Task> load = cron
            ? async () => _ = await host.Persistence.AcquireImmediateCronOccurrencesAsync([id], ct)
            : async () => _ = await host.Persistence.AcquireImmediateTimeJobsAsync([id], ct);

        await load.Should().ThrowAsync<NpgsqlException>();
        fault.Commands.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task loading_fallback_claimed_rows_does_not_repeat_a_load_that_ran_past_its_timeout(bool cron)
    {
        var ct = AbortToken;
        var fault = new StatementTimeoutFault("culture");
        await using var host = await Fixture.StartHostAsync(
            "fallback-load-timeout",
            waitForStampOwner: true,
            stopBackgroundRecovery: true,
            interceptor: fault,
            cancellationToken: ct
        );
        _ = cron ? await SeedOccurrenceAsync(host.Persistence, ct) : await SeedTimeJobAsync(host.Persistence, ct);
        fault.Arm();

        Func<Task> claim = cron
            ? async () => _ = await host.Persistence.QueueTimedOutCronJobOccurrencesAsync(ct).ToArrayAsync(ct)
            : async () => _ = await host.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);

        await claim.Should().ThrowAsync<NpgsqlException>();
        fault.Commands.Should().Be(1);
    }

    [Fact]
    public async Task a_store_write_that_ran_past_its_timeout_is_not_replayed()
    {
        var ct = AbortToken;
        var fault = new StatementTimeoutFault("UPDATE");
        await using var host = await Fixture.StartHostAsync(
            "store-timeout",
            start: false,
            interceptor: fault,
            cancellationToken: ct
        );
        var id = await SeedTimeJobAsync(host.Persistence, ct);
        fault.Arm();

        Func<Task> cancel = async () => _ = await host.Persistence.RequestTimeJobCancellationAsync(id, ct);

        await cancel.Should().ThrowAsync<NpgsqlException>();
        fault.Commands.Should().Be(1);
        (await host.Persistence.GetTimeJobByIdAsync(id, ct))!.Status.Should().Be(JobStatus.Idle);
    }

    /// <summary>
    /// Fails the first statement that carries the marker after <see cref="Arm" /> with the fault Npgsql raises for a
    /// command that ran past its timeout, and counts every statement that carries it, so a repeat counts two.
    /// </summary>
    private sealed class StatementTimeoutFault(string marker) : JobsCommandInterceptor
    {
        private int _armed;
        private int _commands;

        public int Commands => Volatile.Read(ref _commands);

        public void Arm()
        {
            Volatile.Write(ref _commands, 0);
            Volatile.Write(ref _armed, 1);
        }

        public override void CommandExecuting(DbCommand command)
        {
            if (
                Volatile.Read(ref _armed) == 1
                && command.CommandText.Contains(marker, StringComparison.OrdinalIgnoreCase)
                && Interlocked.Increment(ref _commands) == 1
            )
            {
                throw new NpgsqlException("Exception while reading from stream", new TimeoutException());
            }
        }
    }
}
