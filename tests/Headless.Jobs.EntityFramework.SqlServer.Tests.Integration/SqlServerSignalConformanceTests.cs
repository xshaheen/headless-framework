// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Jobs;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>Runs the workflow waits and typed external signals conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsSignalsCollection>]
public sealed class SqlServerSignalConformanceTests(SqlServerJobsCoordinationFixture fixture)
    : JobsSignalConformanceTests<SqlServerJobsCoordinationFixture>(fixture)
{
    /// <summary>
    /// The pool keeps a session's isolation level, and SQL Server refuses to skip locked rows under a serializable one, so
    /// a cleanup that names no level of its own would fail on such a connection.
    /// </summary>
    [Fact]
    public async Task signal_cleanup_runs_on_a_pooled_connection_an_earlier_transaction_left_serializable()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync(
            "signals-serializable",
            configureJobs: static jobs => jobs.AddModule<SignalTestModule>(),
            runBackgroundServices: false,
            cancellationToken: ct
        );
        var occurrence = Faker.Random.AlphaNumeric(20);
        var expiredAt = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var factory = host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>();
        await using var db = await factory.CreateDbContextAsync(ct);
        db.AddRange(
            _DetachedKey(JobSignalKeyState.Unmatched, $"reply-{occurrence}", expiredAt),
            _DetachedKey(JobSignalKeyState.Closed, $"tombstone-{occurrence}", expiredAt)
        );
        await db.SaveChangesAsync(ct);

        try
        {
            await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct))
            {
                await transaction.CommitAsync(ct);
            }

            // The pool hands the connection it got back last to the next caller, which is the cleanup after this read.
            var level = await db
                .Database.SqlQueryRaw<short>(
                    "SELECT transaction_isolation_level AS [Value] FROM sys.dm_exec_sessions WHERE session_id = @@SPID"
                )
                .SingleAsync(ct);
            level.Should().Be(4, "the cleanup must get a connection whose session is still serializable");

            await host.Persistence.SweepExpiredSignalKeysAsync(maxBatchSize: 100, ct);
        }
        finally
        {
            // Every host of this collection shares the pool, so no later test may get the serializable connection.
            SqlConnection.ClearPool((SqlConnection)db.Database.GetDbConnection());
        }

        var left = await db.Set<JobSignalKeyEntity>().CountAsync(x => x.Occurrence.EndsWith(occurrence), ct);
        left.Should().Be(0);
    }

    private static JobSignalKeyEntity _DetachedKey(
        JobSignalKeyState state,
        string occurrence,
        DateTimeOffset expiredAt
    ) =>
        new()
        {
            ScopeKey = "S",
            SignalName = "sqlserver.cleanup",
            Occurrence = occurrence,
            State = state,
            ReceivedAt = state is JobSignalKeyState.Unmatched ? expiredAt : null,
            EarlyReplyExpiresAt = state is JobSignalKeyState.Unmatched ? expiredAt : null,
            PayloadVersion = state is JobSignalKeyState.Unmatched ? "v1" : null,
            PayloadDigest = state is JobSignalKeyState.Unmatched ? new string('a', 64) : null,
            ClosedAt = state is JobSignalKeyState.Closed ? expiredAt : null,
            WorkflowDeletedAt = state is JobSignalKeyState.Closed ? expiredAt : null,
            TombstoneExpiresAt = state is JobSignalKeyState.Closed ? expiredAt : null,
        };
}
