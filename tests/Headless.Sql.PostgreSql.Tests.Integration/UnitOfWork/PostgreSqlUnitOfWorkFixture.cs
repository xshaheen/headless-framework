// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Testing.Testcontainers;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Tests;

/// <summary>
/// PostgreSQL leaf fixture for the <c>RunAsync</c> conformance suite and the provider-specific scenarios. The
/// probe table is created outside any unit of work (transactional DDL would vanish on rollback) and probe
/// counting uses an independent connection so it observes committed state only. The tests share one probe table,
/// so the collection runs serially.
/// </summary>
[UsedImplicitly]
[CollectionDefinition(DisableParallelization = true)]
public sealed class PostgreSqlUnitOfWorkFixture
    : HeadlessPostgreSqlFixture,
        ICollectionFixture<PostgreSqlUnitOfWorkFixture>,
        IUnitOfWorkRunFixture,
        IUnitOfWorkResourceFixture
{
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
            () => new NpgsqlConnection(ConnectionString),
            static (uowFactory, connection, ct) => uowFactory.BeginAsync(connection, ct),
            cancellationToken
        );
    }

    public Task<UnitOfWorkObservedHandle> EnlistObservedAsync(
        IUnitOfWorkFactory factory,
        CancellationToken cancellationToken
    )
    {
        return RelationalUnitOfWorkFixtureSupport.EnlistObservedAsync<NpgsqlConnection, NpgsqlTransaction>(
            factory,
            () => new NpgsqlConnection(ConnectionString),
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
        return factory.BeginAsync((NpgsqlConnection)connection, cancellationToken);
    }

    public IUnitOfWork EnlistOn(IUnitOfWorkFactory factory, DbConnection connection, DbTransaction transaction)
    {
        return factory.Enlist((NpgsqlConnection)connection, (NpgsqlTransaction)transaction);
    }

    public Task RunOnAsync(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        Func<IUnitOfWork, CancellationToken, Task> operation,
        CancellationToken cancellationToken
    )
    {
        return factory.RunAsync(
            (NpgsqlConnection)connection,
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
        return factory.RunAsync((NpgsqlConnection)connection, operation, scopeOption, cancellationToken);
    }

    public Task RunWithStateOnAsync<TState>(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        TState state,
        Func<IUnitOfWork, TState, CancellationToken, Task> operation,
        CancellationToken cancellationToken
    )
    {
        return factory.RunAsync((NpgsqlConnection)connection, state, operation, cancellationToken);
    }

    public Task<TResult> RunWithStateOnAsync<TState, TResult>(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        TState state,
        Func<IUnitOfWork, TState, CancellationToken, Task<TResult>> operation,
        CancellationToken cancellationToken
    )
    {
        return factory.RunAsync((NpgsqlConnection)connection, state, operation, cancellationToken);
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
            () => new NpgsqlConnection(ConnectionString),
            static (uowFactory, connection, op, ct) => uowFactory.RunAsync(connection, op, ct),
            operation,
            cancellationToken
        );
    }

    public Task<int> CountProbeRowsAsync(CancellationToken cancellationToken)
    {
        return RelationalUnitOfWorkFixtureSupport.CountProbeRowsAsync(
            () => new NpgsqlConnection(ConnectionString),
            cancellationToken
        );
    }

    public Task ResetAsync(CancellationToken cancellationToken)
    {
        return RelationalUnitOfWorkFixtureSupport.ExecuteNonQueryAsync(
            () => new NpgsqlConnection(ConnectionString),
            static command =>
                command.CommandText =
                    "CREATE TABLE IF NOT EXISTS probe_rows (id serial PRIMARY KEY, name text); DELETE FROM probe_rows;",
            cancellationToken
        );
    }

    /// <summary>Inserts one probe row on <paramref name="transaction" />; shared by the provider-specific scenarios.</summary>
    public static Task InsertProbeRowAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string name,
        CancellationToken cancellationToken
    )
    {
        return RelationalUnitOfWorkFixtureSupport.InsertProbeRowAsync(connection, transaction, name, cancellationToken);
    }

    /// <summary>
    /// Schedules a disconnect inside COMMIT, after any ordinary pre-commit queries have run.
    /// </summary>
    public static async Task ArmCommitDisconnectAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            CREATE TEMP TABLE commit_disconnect (id integer) ON COMMIT DROP;
            CREATE FUNCTION pg_temp.terminate_at_commit() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                PERFORM pg_terminate_backend(pg_backend_pid());
                PERFORM 1;
                RETURN NEW;
            END;
            $$;
            CREATE CONSTRAINT TRIGGER terminate_at_commit AFTER INSERT ON commit_disconnect
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION pg_temp.terminate_at_commit();
            INSERT INTO commit_disconnect VALUES (1);
            """,
            connection
        );
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public static ServiceProvider BuildProvider(CapturingLoggerProvider? logs = null)
    {
        return RelationalUnitOfWorkFixtureSupport.BuildProvider(logs);
    }
}
