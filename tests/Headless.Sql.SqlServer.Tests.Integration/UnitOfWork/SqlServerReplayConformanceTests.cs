// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Polly.Retry;

namespace Tests;

/// <summary>Runs the replay conformance suite against <c>RunAsync(SqlConnection, …)</c>, which never replays.</summary>
[Collection<SqlServerUnitOfWorkFixture>]
public sealed class SqlServerConnectionReplayConformanceTests(SqlServerUnitOfWorkFixture fixture)
    : UnitOfWorkReplayConformanceTests(new SqlServerConnectionReplayFixture(fixture));

/// <summary>Runs the replay conformance suite against <c>RunAsync(DbContext, …)</c> over SqlClient.</summary>
[Collection<SqlServerUnitOfWorkFixture>]
public sealed class SqlServerEntityFrameworkReplayConformanceTests(SqlServerUnitOfWorkFixture fixture)
    : UnitOfWorkReplayConformanceTests(
        new EntityFrameworkReplayFixture(
            fixture,
            options => options.UseSqlServer(fixture.ConnectionString),
            (connection, ct) =>
                SqlServerUnitOfWorkFixture.KillSessionAsync(
                    fixture.ConnectionString,
                    ((SqlConnection)connection).ServerProcessId,
                    ct
                )
        )
    );

/// <summary>
/// Runs the replay conformance suite against <c>RunAsync(Func&lt;CancellationToken, ValueTask&lt;SqlConnection&gt;&gt;, …)</c>
/// with the replay policy passed per call.
/// </summary>
[Collection<SqlServerUnitOfWorkFixture>]
public sealed class SqlServerConnectionFactoryReplayConformanceTests(SqlServerUnitOfWorkFixture fixture)
    : UnitOfWorkReplayConformanceTests(new SqlServerConnectionFactoryReplayFixture(fixture));

/// <summary>
/// <c>RunAsync(Func&lt;CancellationToken, ValueTask&lt;SqlConnection&gt;&gt;, …)</c>, with the replay policy passed on
/// the call and no host default: replay every fault once with no delay, so a scenario proves that a refusal comes
/// from the runner's policy and not from the classification. The factory hands out closed connections, which the
/// runner opens.
/// </summary>
public sealed class SqlServerConnectionFactoryReplayFixture(SqlServerUnitOfWorkFixture container)
    : IUnitOfWorkReplayFixture
{
    public bool ReplaysBeforeCommit => true;

    public async Task<TResult> RunAsync<TResult>(
        Func<IUnitOfWorkReplayContext, CancellationToken, Task<TResult>> operation,
        CancellationToken cancellationToken
    )
    {
        await using var provider = SqlServerUnitOfWorkFixture.BuildProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();

        return await factory.RunAsync(
            _ => ValueTask.FromResult(new SqlConnection(container.ConnectionString)),
            (unitOfWork, connection, ct) =>
                operation(new SqlServerReplayContext(factory, connection, unitOfWork, container.ConnectionString), ct),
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

    public Task<int> CountProbeRowsAsync(CancellationToken cancellationToken)
    {
        return container.CountProbeRowsAsync(cancellationToken);
    }

    public Task ResetAsync(CancellationToken cancellationToken)
    {
        return container.ResetAsync(cancellationToken);
    }
}

/// <summary>
/// <c>RunAsync(SqlConnection, …)</c> on a caller-owned connection. SQL Server has no deferred constraints, so the
/// armed attempt ends its transaction on the server behind the unit's back and the commit then faults in SqlClient.
/// </summary>
public sealed class SqlServerConnectionReplayFixture(SqlServerUnitOfWorkFixture container) : IUnitOfWorkReplayFixture
{
    public bool ReplaysBeforeCommit => false;

    public async Task<TResult> RunAsync<TResult>(
        Func<IUnitOfWorkReplayContext, CancellationToken, Task<TResult>> operation,
        CancellationToken cancellationToken
    )
    {
        await using var provider = SqlServerUnitOfWorkFixture.BuildProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        await using var connection = new SqlConnection(container.ConnectionString);

        return await factory.RunAsync(
            connection,
            (unitOfWork, ct) =>
                operation(new SqlServerReplayContext(factory, connection, unitOfWork, container.ConnectionString), ct),
            cancellationToken: cancellationToken
        );
    }

    public Task<int> CountProbeRowsAsync(CancellationToken cancellationToken)
    {
        return container.CountProbeRowsAsync(cancellationToken);
    }

    public Task ResetAsync(CancellationToken cancellationToken)
    {
        return container.ResetAsync(cancellationToken);
    }
}

/// <summary>One attempt of a raw-ADO SQL Server <c>RunAsync</c>, on the connection that attempt runs on.</summary>
public sealed class SqlServerReplayContext(
    IUnitOfWorkFactory factory,
    SqlConnection connection,
    IUnitOfWork unitOfWork,
    string adminConnectionString
) : IUnitOfWorkReplayContext
{
    public IUnitOfWork UnitOfWork => unitOfWork;

    public Task InsertProbeRowAsync(string name, CancellationToken cancellationToken)
    {
        return SqlServerUnitOfWorkFixture.InsertProbeRowAsync(connection, _Transaction(), name, cancellationToken);
    }

    public async Task ArmCommitFaultAsync(CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("ROLLBACK TRANSACTION", connection, _Transaction());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public Task BreakConnectionAsync(CancellationToken cancellationToken)
    {
        return SqlServerUnitOfWorkFixture.KillSessionAsync(
            adminConnectionString,
            connection.ServerProcessId,
            cancellationToken
        );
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

    private SqlTransaction _Transaction()
    {
        return (SqlTransaction?)(unitOfWork.Resource as IRelationalUnitOfWorkResource)?.Transaction
            ?? throw new InvalidOperationException("The unit exposed no live relational transaction.");
    }
}
