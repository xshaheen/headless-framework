// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Testing;
using Headless.Testing.Testcontainers;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// SQL Server leaf fixture for the <c>RunAsync</c> conformance suite and the provider-specific scenarios. The
/// probe table is created outside any unit of work and probe counting uses an independent connection so it
/// observes committed state only. The tests share one probe table, so the collection runs serially.
/// </summary>
[UsedImplicitly]
[CollectionDefinition(DisableParallelization = true)]
public sealed class SqlServerUnitOfWorkFixture
    : HeadlessSqlServerFixture,
        ICollectionFixture<SqlServerUnitOfWorkFixture>,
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
            () => new SqlConnection(ConnectionString),
            static (uowFactory, connection, ct) => uowFactory.BeginAsync(connection, ct),
            cancellationToken
        );
    }

    public Task<UnitOfWorkObservedHandle> EnlistObservedAsync(
        IUnitOfWorkFactory factory,
        CancellationToken cancellationToken
    )
    {
        return RelationalUnitOfWorkFixtureSupport.EnlistObservedAsync<SqlConnection, SqlTransaction>(
            factory,
            () => new SqlConnection(ConnectionString),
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
        return factory.BeginAsync((SqlConnection)connection, cancellationToken);
    }

    public IUnitOfWork EnlistOn(IUnitOfWorkFactory factory, DbConnection connection, DbTransaction transaction)
    {
        return factory.Enlist((SqlConnection)connection, (SqlTransaction)transaction);
    }

    public Task RunOnAsync(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        Func<IUnitOfWork, CancellationToken, Task> operation,
        CancellationToken cancellationToken
    )
    {
        return factory.RunAsync(
            (SqlConnection)connection,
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
        return factory.RunAsync((SqlConnection)connection, operation, scopeOption, cancellationToken);
    }

    public Task RunWithStateOnAsync<TState>(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        TState state,
        Func<IUnitOfWork, TState, CancellationToken, Task> operation,
        CancellationToken cancellationToken
    )
    {
        return factory.RunAsync((SqlConnection)connection, state, operation, cancellationToken);
    }

    public Task<TResult> RunWithStateOnAsync<TState, TResult>(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        TState state,
        Func<IUnitOfWork, TState, CancellationToken, Task<TResult>> operation,
        CancellationToken cancellationToken
    )
    {
        return factory.RunAsync((SqlConnection)connection, state, operation, cancellationToken);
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
            () => new SqlConnection(ConnectionString),
            static (uowFactory, connection, op, ct) => uowFactory.RunAsync(connection, op, ct),
            operation,
            cancellationToken
        );
    }

    public Task<int> CountProbeRowsAsync(CancellationToken cancellationToken)
    {
        return RelationalUnitOfWorkFixtureSupport.CountProbeRowsAsync(
            () => new SqlConnection(ConnectionString),
            cancellationToken
        );
    }

    public Task ResetAsync(CancellationToken cancellationToken)
    {
        return RelationalUnitOfWorkFixtureSupport.ExecuteNonQueryAsync(
            () => new SqlConnection(ConnectionString),
            static command =>
                command.CommandText =
                    "IF OBJECT_ID('dbo.probe_rows', 'U') IS NULL CREATE TABLE dbo.probe_rows (id int IDENTITY PRIMARY KEY, name nvarchar(200)); DELETE FROM dbo.probe_rows;",
            cancellationToken
        );
    }

    /// <summary>Inserts one probe row on <paramref name="transaction" />; shared by the provider-specific scenarios.</summary>
    public static Task InsertProbeRowAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string name,
        CancellationToken cancellationToken
    )
    {
        return RelationalUnitOfWorkFixtureSupport.InsertProbeRowAsync(connection, transaction, name, cancellationToken);
    }

    /// <summary>
    /// Kills session <paramref name="sessionId" /> from another connection and waits until it is gone, so the next
    /// request its client sends meets a dropped session.
    /// </summary>
    public static async Task KillSessionAsync(
        string connectionString,
        int sessionId,
        CancellationToken cancellationToken
    )
    {
        await using var admin = new SqlConnection(connectionString);
        await admin.OpenAsync(cancellationToken);

        // KILL takes no variable, so the id is formatted into dynamic SQL from a typed parameter.
        await using (
            var kill = new SqlCommand(
                "DECLARE @sql nvarchar(64) = N'KILL ' + CAST(@spid AS nvarchar(11)); EXEC (@sql);",
                admin
            )
        )
        {
            kill.Parameters.AddWithValue("@spid", sessionId);
            await kill.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var alive = new SqlCommand(
            "SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE session_id = @spid",
            admin
        );
        alive.Parameters.AddWithValue("@spid", sessionId);

        // KILL returns before the session is gone; the poll fails naming the count it last read.
        await Eventually.UntilAsync(
            async ct => Convert.ToInt32(await alive.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture),
            count => count == 0,
            timeout: TimeSpan.FromSeconds(5),
            interval: TimeSpan.FromMilliseconds(25),
            cancellationToken: cancellationToken
        );
    }

    public static ServiceProvider BuildProvider(CapturingLoggerProvider? logs = null)
    {
        return RelationalUnitOfWorkFixtureSupport.BuildProvider(logs);
    }
}
