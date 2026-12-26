// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.UnitOfWork;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Polly.Retry;

namespace Tests;

/// <summary>Runs the returned-error suite against <c>RunAsync(SqliteConnection, …)</c>.</summary>
[Collection<SqliteUnitOfWorkFixture>]
public sealed class SqliteConnectionReturnedErrorConformanceTests(SqliteUnitOfWorkFixture fixture)
    : UnitOfWorkReturnedErrorConformanceTests(new SqliteReplayFixture(fixture, replays: false));

/// <summary>Runs the returned-error suite against the connection-factory <c>RunAsync</c>, which replays.</summary>
[Collection<SqliteUnitOfWorkFixture>]
public sealed class SqliteConnectionFactoryReturnedErrorConformanceTests(SqliteUnitOfWorkFixture fixture)
    : UnitOfWorkReturnedErrorConformanceTests(new SqliteReplayFixture(fixture, replays: true));

/// <summary>Runs the returned-error suite against <c>RunAsync(DbContext, …)</c> over SQLite.</summary>
[Collection<SqliteUnitOfWorkFixture>]
public sealed class SqliteEntityFrameworkReturnedErrorConformanceTests(SqliteUnitOfWorkFixture fixture)
    : UnitOfWorkReturnedErrorConformanceTests(
        new EntityFrameworkReplayFixture(
            fixture,
            options => options.UseSqlite(fixture.ConnectionString),
            breakConnection: null
        )
    );

/// <summary>Runs the context-state suite over SQLite.</summary>
[Collection<SqliteUnitOfWorkFixture>]
public sealed class SqliteEntityFrameworkRefusedContextConformanceTests(SqliteUnitOfWorkFixture fixture)
    : EntityFrameworkReturnedErrorConformanceTests(fixture, options => options.UseSqlite(fixture.ConnectionString));

/// <summary>
/// The two raw-ADO SQLite spellings: <c>RunAsync(connection, …)</c>, and <c>RunAsync(connectionFactory, …)</c> with a
/// policy that replays every fault once with no delay. SQLite runs in the process, so there is no server to answer a
/// commit with a fault or to lose; the suites that arm one do not run on it.
/// </summary>
public sealed class SqliteReplayFixture(SqliteUnitOfWorkFixture database, bool replays) : IUnitOfWorkReplayFixture
{
    public bool ReplaysBeforeCommit => replays;

    public async Task<TResult> RunAsync<TResult>(
        Func<IUnitOfWorkReplayContext, CancellationToken, Task<TResult>> operation,
        CancellationToken cancellationToken
    )
    {
        await using var provider = SqliteUnitOfWorkFixture.BuildProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();

        if (replays)
        {
            return await factory.RunAsync(
                _ => ValueTask.FromResult(new SqliteConnection(database.ConnectionString)),
                (unit, connection, ct) => operation(new Context(database, factory, connection, unit), ct),
                IsolationLevel.ReadCommitted,
                new RetryStrategyOptions
                {
                    MaxRetryAttempts = 1,
                    Delay = TimeSpan.Zero,
                    ShouldHandle = static args => ValueTask.FromResult(args.Outcome.Exception is not null),
                },
                cancellationToken
            );
        }

        await using var connection = new SqliteConnection(database.ConnectionString);

        return await factory.RunAsync(
            connection,
            (unit, ct) => operation(new Context(database, factory, connection, unit), ct),
            cancellationToken
        );
    }

    public Task<int> CountProbeRowsAsync(CancellationToken cancellationToken)
    {
        return database.CountProbeRowsAsync(cancellationToken);
    }

    public Task ResetAsync(CancellationToken cancellationToken)
    {
        return database.ResetAsync(cancellationToken);
    }

    private sealed class Context(
        SqliteUnitOfWorkFixture database,
        IUnitOfWorkFactory factory,
        SqliteConnection connection,
        IUnitOfWork unitOfWork
    ) : IUnitOfWorkReplayContext
    {
        public IUnitOfWork UnitOfWork => unitOfWork;

        public Task InsertProbeRowAsync(string name, CancellationToken cancellationToken)
        {
            return database.InsertProbeRowAsync(unitOfWork, name, cancellationToken);
        }

        public Task ArmCommitFaultAsync(CancellationToken cancellationToken)
        {
            throw new NotSupportedException("SQLite runs in the process; no server faults its commit.");
        }

        public Task BreakConnectionAsync(CancellationToken cancellationToken)
        {
            throw new NotSupportedException("SQLite runs in the process; there is no connection to lose.");
        }

        public Task RunJoinedAsync(
            IsolationLevel isolation,
            Func<IUnitOfWork, CancellationToken, Task> operation,
            CancellationToken cancellationToken
        )
        {
            return factory.RunAsync(connection, operation, isolation, cancellationToken);
        }

        public Task<TResult> RunJoinedAsync<TResult>(
            Func<IUnitOfWork, CancellationToken, Task<TResult>> operation,
            CancellationToken cancellationToken
        )
        {
            return factory.RunAsync(connection, operation, cancellationToken);
        }
    }
}
