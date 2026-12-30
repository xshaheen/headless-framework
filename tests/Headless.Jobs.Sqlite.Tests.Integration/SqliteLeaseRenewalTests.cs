// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;

namespace Tests;

/// <summary>
/// The answer a running job gets for its lease renewal. The job goes on only after a renewal that SQLite stored, and
/// it stops waiting for one that takes too long.
/// </summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteLeaseRenewalTests(SqliteJobsCoordinationFixture fixture) : TestBase
{
    [Fact]
    public async Task should_throw_and_keep_the_stored_lease_when_sqlite_refuses_the_commit()
    {
        // given
        await using var host = await _StartHostAsync();
        var running = await _StartJobAsync(host);
        await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"LeaseExpiresAt\" = @expiresAt;",
            AbortToken,
            ("@expiresAt", FixedInstants.FarFuture)
        );
        // A deferred foreign key is checked at the commit, after the renewal already returned its row.
        await fixture.ExecuteSqlAsync(
            $"""
            CREATE TABLE jobs_fault_parent (id TEXT PRIMARY KEY);
            CREATE TABLE jobs_fault_child (parent_id TEXT REFERENCES jobs_fault_parent (id) DEFERRABLE INITIALLY DEFERRED);
            CREATE TRIGGER jobs_commit_fault AFTER UPDATE ON {fixture.QualifiedTimeJobsTable}
            BEGIN INSERT INTO jobs_fault_child VALUES ('missing'); END;
            """,
            AbortToken
        );

        // when
        var renew = () =>
            host.Persistence.RenewTimeJobLeaseAsync(running, host.OwnerTag, cancellationToken: AbortToken);

        // then
        await renew.Should().ThrowAsync<SqliteException>().WithMessage("*FOREIGN KEY constraint failed*");
        var (expiry, _) = await fixture.ReadTimeJobClaimTimestampsAsync(running.Key, AbortToken);
        expiry.Should().Be(FixedInstants.FarFuture);
    }

    [Fact]
    public async Task should_return_to_the_caller_while_a_writer_holds_the_file()
    {
        // given
        await using var host = await _StartHostAsync();
        var running = await _StartJobAsync(host);
        await using var writer = new SqliteConnection(fixture.ConnectionString);
        await writer.OpenAsync(AbortToken);
        await using var command = writer.CreateCommand();
        command.CommandText = "BEGIN EXCLUSIVE;";
        await command.ExecuteNonQueryAsync(AbortToken);

        // when
        var renewal = host.Persistence.RenewTimeJobLeaseAsync(running, host.OwnerTag, cancellationToken: AbortToken);

        // then
        renewal
            .IsCompleted.Should()
            .BeFalse("the renewal waits for the writer, which commits only after this returns");
        command.CommandText = "COMMIT;";
        await command.ExecuteNonQueryAsync(AbortToken);
        (await renewal).Should().Be(JobLeaseRenewalResult.Active);
    }

    private Task<StartedJobsHost> _StartHostAsync() =>
        fixture.StartHostAsync(
            "sqlite-lease-renewal",
            waitForStampOwner: true,
            stopBackgroundRecovery: true,
            cancellationToken: AbortToken
        );

    private static async Task<FencedRow<Guid>> _StartJobAsync(StartedJobsHost host)
    {
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
        };
        await host.Persistence.AddTimeJobsAsync([job], AbortToken);
        var claimed = await host.Persistence.AcquireImmediateTimeJobsAsync([job.Id], AbortToken);

        return JobsLeaseTables.TimeJob(job.Id, claimed[0].Lease.Generation);
    }
}
