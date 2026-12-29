// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Jobs.Sqlite;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// A SQLite <c>RETURNING</c> write hands back its rows before it commits, and a reader of a rollback-journal file can
/// still make that commit fail. These prove the store answers only for what was committed.
/// </summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteRollbackJournalDurabilityTests(SqliteJobsCoordinationFixture fixture) : TestBase
{
    [Fact]
    public async Task should_hide_a_claim_from_an_open_read_until_it_commits()
    {
        // given
        await using var host = await _StartHostAsync();
        var id = await _AddJobAsync(host);
        await using var read = await SqliteRollbackJournal.StartReadAsync(fixture.ConnectionString, AbortToken);
        (await _ReadStatusAsync(read, id)).Should().Be(nameof(JobStatus.Idle));

        // when
        var claiming = Task.Run(() => host.Persistence.AcquireImmediateTimeJobsAsync([id], AbortToken), AbortToken);
        await SqliteRollbackJournal.WaitUntilTheWriteWaitsToCommitAsync(fixture.ConnectionString, claiming, AbortToken);

        // then
        claiming.IsCompleted.Should().BeFalse("a claim is not acknowledged before it commits");
        (await _ReadStatusAsync(read, id)).Should().Be(nameof(JobStatus.Idle));
        await read.DisposeAsync();
        (await claiming).Should().ContainSingle().Which.Id.Should().Be(id);
        (await fixture.ReadTimeJobAsync(id, AbortToken)).Should().Be(((int)JobStatus.InProgress, host.OwnerTag));
    }

    [Fact]
    public async Task should_fail_and_store_nothing_when_a_read_outlasts_the_busy_timeout()
    {
        // given
        await using var host = await _StartHostAsync(static services =>
            services.PostConfigure<SqliteJobsOptions>(static options =>
                options.ConnectionString = new SqliteConnectionStringBuilder(options.ConnectionString)
                {
                    DefaultTimeout = 1,
                }.ConnectionString
            )
        );
        var id = await _AddJobAsync(host);
        await using var read = await SqliteRollbackJournal.StartReadAsync(fixture.ConnectionString, AbortToken);

        // when
        var claim = () => Task.Run(() => host.Persistence.AcquireImmediateTimeJobsAsync([id], AbortToken), AbortToken);

        // then
        await claim.Should().ThrowAsync<SqliteException>();
        await read.DisposeAsync();
        (await fixture.ReadTimeJobAsync(id, AbortToken)).Should().Be(((int)JobStatus.Idle, null));
    }

    [Fact]
    public async Task should_fail_and_store_nothing_when_sqlite_refuses_the_commit_of_a_returning_write()
    {
        // given
        await using var host = await _StartHostAsync();
        var id = await _AddJobAsync(host);
        // A deferred foreign key is checked at the commit, after the update already returned its rows.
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
        var claim = () => host.Persistence.AcquireImmediateTimeJobsAsync([id], AbortToken);

        // then
        await claim.Should().ThrowAsync<SqliteException>().WithMessage("*FOREIGN KEY constraint failed*");
        (await fixture.ReadTimeJobAsync(id, AbortToken)).Should().Be(((int)JobStatus.Idle, null));
    }

    private Task<StartedJobsHost> _StartHostAsync(Action<IServiceCollection>? configureServices = null) =>
        fixture.StartHostAsync(
            "sqlite-durability",
            waitForStampOwner: true,
            stopBackgroundRecovery: true,
            configureServices: configureServices,
            cancellationToken: AbortToken
        );

    private static async Task<Guid> _AddJobAsync(StartedJobsHost host)
    {
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
        };
        await host.Persistence.AddTimeJobsAsync([job], AbortToken);

        return job.Id;
    }

    private async Task<string?> _ReadStatusAsync(SqliteConnection connection, Guid id)
    {
        await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // Test SQL over a fixture-qualified table name with a parameterized id.
        command.CommandText = $"SELECT status FROM {fixture.QualifiedTimeJobsTable} WHERE id = @id;";
#pragma warning restore CA2100
        command.Parameters.AddWithValue("@id", fixture.ParameterValue(id)!);

        return (string?)await command.ExecuteScalarAsync(AbortToken);
    }
}
