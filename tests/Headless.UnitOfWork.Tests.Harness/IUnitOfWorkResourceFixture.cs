// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Polly.Retry;

namespace Tests;

/// <summary>
/// Provider fixture for the resource-backed unit-of-work conformance scenarios: a real relational transaction
/// (PostgreSQL, SQL Server) coordinated through <see cref="IUnitOfWorkFactory" />, instead of the in-memory
/// <see cref="FakeUnitOfWorkResource" />. Every scenario proves its outcome through <see cref="CountProbeRowsAsync" />
/// on an independent connection — never through factory state alone.
/// </summary>
public interface IUnitOfWorkResourceFixture
{
    /// <summary>Creates an isolated session: a fresh factory, optionally capturing its log output.</summary>
    UnitOfWorkResourceSession CreateSession(CapturingLoggerProvider? logs = null);

    /// <summary>
    /// Begins an owned unit of work on a fresh connection: the transaction starts on this line and
    /// <see cref="IUnitOfWork.CompleteAsync" /> commits it.
    /// </summary>
    ValueTask<UnitOfWorkResourceHandle> BeginOwnedAsync(
        IUnitOfWorkFactory factory,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Opens a connection and transaction and enlists it in observed mode: the caller drives commit/rollback
    /// through the returned handle, then calls <see cref="IUnitOfWork.CompleteAsync" /> or
    /// <see cref="IUnitOfWork.RollbackAsync" /> to settle the unit.
    /// </summary>
    Task<UnitOfWorkObservedHandle> EnlistObservedAsync(IUnitOfWorkFactory factory, CancellationToken cancellationToken);

    /// <summary>The provider's <c>BeginAsync(connection)</c> on a connection the test already holds.</summary>
    ValueTask<IUnitOfWork> BeginOwnedOnAsync(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        CancellationToken cancellationToken
    );

    /// <summary>The provider's <c>Enlist(connection, transaction)</c> on a connection and transaction the test already holds.</summary>
    IUnitOfWork EnlistOn(IUnitOfWorkFactory factory, DbConnection connection, DbTransaction transaction);

    /// <summary>The provider's <c>RunAsync(connection, …)</c> on a connection the test already holds.</summary>
    Task RunOnAsync(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        Func<IUnitOfWork, CancellationToken, Task> operation,
        CancellationToken cancellationToken
    );

    Task<TResult> RunOnAsync<TResult>(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        Func<IUnitOfWork, CancellationToken, Task<TResult>> operation,
        UnitOfWorkScopeOption scopeOption,
        CancellationToken cancellationToken
    );

    /// <summary>The provider's <c>RunAsync(connection, state, …)</c> on a connection the test already holds.</summary>
    Task RunWithStateOnAsync<TState>(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        TState state,
        Func<IUnitOfWork, TState, CancellationToken, Task> operation,
        CancellationToken cancellationToken
    );

    /// <summary>The overload of <c>RunAsync(connection, state, …)</c> whose block returns a result.</summary>
    Task<TResult> RunWithStateOnAsync<TState, TResult>(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        TState state,
        Func<IUnitOfWork, TState, CancellationToken, Task<TResult>> operation,
        CancellationToken cancellationToken
    );

    /// <summary>Inserts one probe row inside <paramref name="unitOfWork" />'s live transaction.</summary>
    Task InsertProbeRowAsync(IUnitOfWork unitOfWork, string name, CancellationToken cancellationToken);

    /// <summary>Counts probe rows using a connection independent of any unit's transaction.</summary>
    Task<int> CountProbeRowsAsync(CancellationToken cancellationToken);

    /// <summary>Creates the probe table when absent and deletes all probe rows between scenarios.</summary>
    Task ResetAsync(CancellationToken cancellationToken);
}

/// <summary>One isolated resource-conformance session: the scoped provider, its DI scope, and the manager it hosts.</summary>
public sealed class UnitOfWorkResourceSession(
    ServiceProvider provider,
    AsyncServiceScope scope,
    IUnitOfWorkFactory factory
) : IAsyncDisposable
{
    /// <summary>The factory this scenario drives.</summary>
    public IUnitOfWorkFactory Factory { get; } = factory;

    /// <summary>Disposes the DI scope (draining a still-active unit as a leak) and then the provider.</summary>
    public async ValueTask DisposeAsync()
    {
        await scope.DisposeAsync().ConfigureAwait(false);
        await provider.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// An owned unit of work plus the connection backing it. Disposing completes the unit's own disposal contract
/// (a no-op once it already reached a terminal state) and then releases the connection.
/// </summary>
public sealed class UnitOfWorkResourceHandle(IUnitOfWork unitOfWork, DbConnection connection) : IAsyncDisposable
{
    private bool _unitDisposed;

    /// <summary>The begun unit; the scenario completes or rolls it back explicitly.</summary>
    public IUnitOfWork UnitOfWork { get; } = unitOfWork;

    /// <summary>The connection the unit was begun on; the join and refusal scenarios run a second call on it.</summary>
    public DbConnection Connection { get; } = connection;

    /// <summary>Disposes only the unit of work so a scenario can observe connection state before releasing the connection.</summary>
    public async ValueTask DisposeUnitOfWorkAsync()
    {
        if (_unitDisposed)
        {
            return;
        }

        _unitDisposed = true;
        await UnitOfWork.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await DisposeUnitOfWorkAsync().ConfigureAwait(false);
        await Connection.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// An observed unit of work plus the caller-owned connection and transaction backing it. The scenario commits or
/// rolls the transaction back itself through this handle before settling the unit.
/// </summary>
public sealed class UnitOfWorkObservedHandle(IUnitOfWork unitOfWork, DbConnection connection, DbTransaction transaction)
    : IAsyncDisposable
{
    private bool _unitDisposed;

    /// <summary>The enlisted unit; the scenario completes or rolls it back explicitly.</summary>
    public IUnitOfWork UnitOfWork { get; } = unitOfWork;

    /// <summary>Commits the caller-owned transaction (the edge the unit's <c>CompleteAsync</c> observes).</summary>
    public Task CommitTransactionAsync(CancellationToken cancellationToken)
    {
        return transaction.CommitAsync(cancellationToken);
    }

    /// <summary>Rolls the caller-owned transaction back (the edge the unit's <c>RollbackAsync</c> observes).</summary>
    public Task RollbackTransactionAsync(CancellationToken cancellationToken)
    {
        return transaction.RollbackAsync(cancellationToken);
    }

    /// <summary>Disposes only the unit of work while leaving the caller-owned transaction open.</summary>
    public async ValueTask DisposeUnitOfWorkAsync()
    {
        if (_unitDisposed)
        {
            return;
        }

        _unitDisposed = true;
        await UnitOfWork.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await DisposeUnitOfWorkAsync().ConfigureAwait(false);
        await transaction.DisposeAsync().ConfigureAwait(false);
        await connection.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// Shared implementation behind the PostgreSQL, SQL Server, and SQLite unit-of-work fixtures so each provider leaf
/// only supplies its driver connection, transaction calls, and provider-specific helpers.
/// </summary>
public static class RelationalUnitOfWorkFixtureSupport
{
    public static ServiceProvider BuildProvider(
        CapturingLoggerProvider? logs = null,
        Action<IServiceCollection>? configure = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging(builder =>
        {
            if (logs is not null)
            {
                builder.AddProvider(logs);
            }
        });
        services.AddUnitOfWork();
        configure?.Invoke(services);

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    public static void ConfigureDefaultReplay(IServiceCollection services, int maxRetryAttempts = 2)
    {
        services.Configure<UnitOfWorkRetryOptions>(options =>
            options.RetryStrategy = new RetryStrategyOptions
            {
                MaxRetryAttempts = maxRetryAttempts,
                Delay = TimeSpan.Zero,
                ShouldHandle = UnitOfWorkRetryOptions.DefaultShouldHandle,
            }
        );
    }

    public static UnitOfWorkResourceSession CreateSession(CapturingLoggerProvider? logs = null)
    {
        var provider = BuildProvider(logs);
        var scope = provider.CreateAsyncScope();

        return new UnitOfWorkResourceSession(
            provider,
            scope,
            scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>()
        );
    }

    public static async ValueTask<UnitOfWorkResourceHandle> BeginOwnedAsync<TConnection>(
        IUnitOfWorkFactory factory,
        Func<TConnection> createConnection,
        Func<IUnitOfWorkFactory, TConnection, CancellationToken, ValueTask<IUnitOfWork>> begin,
        CancellationToken cancellationToken
    )
        where TConnection : DbConnection
    {
        var connection = createConnection();

        try
        {
            var unitOfWork = await begin(factory, connection, cancellationToken).ConfigureAwait(false);

            return new UnitOfWorkResourceHandle(unitOfWork, connection);
        }
        catch
        {
            // A rejected begin never returns a handle to release the connection, so dispose the ADO object here.
            await connection.DisposeAsync().ConfigureAwait(false);

            throw;
        }
    }

    public static async Task<UnitOfWorkObservedHandle> EnlistObservedAsync<TConnection, TTransaction>(
        IUnitOfWorkFactory factory,
        Func<TConnection> createConnection,
        Func<IUnitOfWorkFactory, TConnection, TTransaction, IUnitOfWork> enlist,
        CancellationToken cancellationToken
    )
        where TConnection : DbConnection
        where TTransaction : DbTransaction
    {
        var connection = createConnection();
        TTransaction? transaction = null;

        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            transaction = (TTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var unitOfWork = enlist(factory, connection, transaction);

            return new UnitOfWorkObservedHandle(unitOfWork, connection, transaction);
        }
        catch
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }

            await connection.DisposeAsync().ConfigureAwait(false);

            throw;
        }
    }

    public static async Task RunAsync<TConnection>(
        Func<TConnection> createConnection,
        Func<IUnitOfWorkFactory, TConnection, Func<IUnitOfWork, CancellationToken, Task>, CancellationToken, Task> run,
        Func<IUnitOfWorkRunContext, CancellationToken, Task> operation,
        CancellationToken cancellationToken
    )
        where TConnection : DbConnection
    {
        await using var session = CreateSession();
        await using var connection = createConnection();

        await run(
                session.Factory,
                connection,
                (unitOfWork, ct) => operation(new RelationalRunContext(unitOfWork), ct),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public static Task InsertProbeRowAsync(IUnitOfWork unitOfWork, string name, CancellationToken cancellationToken)
    {
        var resource = (IRelationalUnitOfWorkResource?)unitOfWork.Resource
            ?? throw new InvalidOperationException("The unit of work exposed no relational resource.");

        return InsertProbeRowAsync(resource.Connection, resource.Transaction, name, cancellationToken);
    }

    public static async Task InsertProbeRowAsync(
        DbConnection connection,
        DbTransaction transaction,
        string name,
        CancellationToken cancellationToken
    )
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO probe_rows (name) VALUES (@name)";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@name";
        parameter.Value = name;
        command.Parameters.Add(parameter);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<int> CountProbeRowsAsync(
        Func<DbConnection> createConnection,
        CancellationToken cancellationToken
    )
    {
        await using var connection = createConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM probe_rows";

        return Convert.ToInt32(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture
        );
    }

    public static async Task ExecuteNonQueryAsync(
        Func<DbConnection> createConnection,
        Action<DbCommand> configureCommand,
        CancellationToken cancellationToken
    )
    {
        await using var connection = createConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        configureCommand(command);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private sealed class RelationalRunContext(IUnitOfWork unitOfWork) : IUnitOfWorkRunContext
    {
        public IUnitOfWork UnitOfWork => unitOfWork;

        public Task InsertProbeRowAsync(string name, CancellationToken cancellationToken) =>
            RelationalUnitOfWorkFixtureSupport.InsertProbeRowAsync(unitOfWork, name, cancellationToken);
    }
}
