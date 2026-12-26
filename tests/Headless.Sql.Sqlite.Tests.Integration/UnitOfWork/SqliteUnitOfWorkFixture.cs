// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.UnitOfWork;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// SQLite leaf fixture for the <c>RunAsync</c> conformance suite and the provider-specific scenarios, over one database
/// file. The probe table is created outside any unit of work and probe counting uses an independent connection so it
/// observes committed state only. The tests share one probe table, so the collection runs serially.
/// </summary>
[UsedImplicitly]
[CollectionDefinition(DisableParallelization = true)]
public sealed class SqliteUnitOfWorkFixture
    : ICollectionFixture<SqliteUnitOfWorkFixture>,
        IUnitOfWorkRunFixture,
        IUnitOfWorkResourceFixture,
        IAsyncLifetime
{
    private readonly SqliteTestDatabase _database = SqliteTestDatabase.Create();

    public string ConnectionString => _database.ConnectionString;

    public ValueTask InitializeAsync()
    {
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        return _database.DisposeAsync();
    }

    public UnitOfWorkResourceSession CreateSession(CapturingLoggerProvider? logs = null)
    {
        return RelationalUnitOfWorkFixtureSupport.CreateSession(logs);
    }

    public ValueTask<UnitOfWorkResourceHandle> BeginOwnedAsync(
        IUnitOfWorkFactory factory,
        CancellationToken cancellationToken
    )
    {
        return RelationalUnitOfWorkFixtureSupport.BeginOwnedAsync(
            factory,
            () => new SqliteConnection(ConnectionString),
            static (uowFactory, connection, ct) => uowFactory.BeginAsync(connection, ct),
            cancellationToken
        );
    }

    public Task<UnitOfWorkObservedHandle> EnlistObservedAsync(
        IUnitOfWorkFactory factory,
        CancellationToken cancellationToken
    )
    {
        return RelationalUnitOfWorkFixtureSupport.EnlistObservedAsync<SqliteConnection, SqliteTransaction>(
            factory,
            () => new SqliteConnection(ConnectionString),
            static (uowFactory, connection, transaction) => uowFactory.Enlist(connection, transaction),
            cancellationToken
        );
    }

    public ValueTask<IUnitOfWork> BeginOwnedOnAsync(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        CancellationToken cancellationToken
    )
    {
        return factory.BeginAsync((SqliteConnection)connection, cancellationToken);
    }

    public IUnitOfWork EnlistOn(IUnitOfWorkFactory factory, DbConnection connection, DbTransaction transaction)
    {
        return factory.Enlist((SqliteConnection)connection, (SqliteTransaction)transaction);
    }

    public Task RunOnAsync(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        Func<IUnitOfWork, CancellationToken, Task> operation,
        CancellationToken cancellationToken
    )
    {
        return factory.RunAsync(
            (SqliteConnection)connection,
            operation,
            UnitOfWorkScopeOption.JoinIfActive,
            cancellationToken
        );
    }

    public Task<TResult> RunOnAsync<TResult>(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        Func<IUnitOfWork, CancellationToken, Task<TResult>> operation,
        UnitOfWorkScopeOption scopeOption,
        CancellationToken cancellationToken
    )
    {
        return factory.RunAsync((SqliteConnection)connection, operation, scopeOption, cancellationToken);
    }

    public Task RunWithStateOnAsync<TState>(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        TState state,
        Func<IUnitOfWork, TState, CancellationToken, Task> operation,
        CancellationToken cancellationToken
    )
    {
        return factory.RunAsync((SqliteConnection)connection, state, operation, cancellationToken);
    }

    public Task<TResult> RunWithStateOnAsync<TState, TResult>(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        TState state,
        Func<IUnitOfWork, TState, CancellationToken, Task<TResult>> operation,
        CancellationToken cancellationToken
    )
    {
        return factory.RunAsync((SqliteConnection)connection, state, operation, cancellationToken);
    }

    public Task InsertProbeRowAsync(IUnitOfWork unitOfWork, string name, CancellationToken cancellationToken)
    {
        return RelationalUnitOfWorkFixtureSupport.InsertProbeRowAsync(unitOfWork, name, cancellationToken);
    }

    public Task RunAsync(
        Func<IUnitOfWorkRunContext, CancellationToken, Task> operation,
        CancellationToken cancellationToken
    )
    {
        return RelationalUnitOfWorkFixtureSupport.RunAsync(
            () => new SqliteConnection(ConnectionString),
            static (uowFactory, connection, op, ct) => uowFactory.RunAsync(connection, op, ct),
            operation,
            cancellationToken
        );
    }

    public Task<int> CountProbeRowsAsync(CancellationToken cancellationToken)
    {
        return RelationalUnitOfWorkFixtureSupport.CountProbeRowsAsync(
            () => new SqliteConnection(ConnectionString),
            cancellationToken
        );
    }

    public Task ResetAsync(CancellationToken cancellationToken)
    {
        return RelationalUnitOfWorkFixtureSupport.ExecuteNonQueryAsync(
            () => new SqliteConnection(ConnectionString),
            static command =>
                command.CommandText =
                    "CREATE TABLE IF NOT EXISTS probe_rows (id INTEGER PRIMARY KEY, name TEXT); DELETE FROM probe_rows;",
            cancellationToken
        );
    }

    /// <summary>Inserts one probe row on <paramref name="transaction" />; shared by the provider-specific scenarios.</summary>
    public static Task InsertProbeRowAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string name,
        CancellationToken cancellationToken
    )
    {
        return RelationalUnitOfWorkFixtureSupport.InsertProbeRowAsync(connection, transaction, name, cancellationToken);
    }

    public static ServiceProvider BuildProvider(CapturingLoggerProvider? logs = null)
    {
        return RelationalUnitOfWorkFixtureSupport.BuildProvider(logs);
    }
}
