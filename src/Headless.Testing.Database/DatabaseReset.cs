// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless.Checks;
using Headless.Hosting.Schema;
using Headless.Testing.Database.Internal;
using Headless.Threading;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Testing.Database;

/// <summary>
/// Fast first-party database resetter for PostgreSQL, SQL Server, and SQLite. Discovers the live schema once in
/// <see cref="CreateAsync(DbConnection, IServiceProvider, DatabaseResetOptions?, CancellationToken)"/> and resets only
/// dirty tables on each <see cref="ResetAsync"/> call while preserving <c>__EFMigrationsHistory</c>,
/// <c>headless_schema_history</c>, declared framework host-state tables, and
/// <see cref="DatabaseResetOptions.TablesToPreserve"/>.
/// </summary>
/// <remarks>
/// <para>
/// <c>CreateAsync</c> must be called <b>after</b> migrations and schema steps have been applied, so the resetter
/// discovers the full table and foreign-key layout once.
/// </para>
/// <para>
/// Usable standalone without ASP.NET Core or <c>HeadlessTestServer&lt;TProgram&gt;</c>. The connection passed to
/// <c>CreateAsync</c> and <see cref="ResetAsync"/> must already be open.
/// </para>
/// </remarks>
public sealed class DatabaseReset
{
    internal const string EfMigrationsHistoryTableName = "__EFMigrationsHistory";

    private readonly IDatabaseResetter _resetter;
    private readonly int _maxAttempts;
    private readonly Func<int, TimeSpan> _retryDelay;
    private readonly Func<Exception, bool>? _additionalTransientExceptionFilter;

    private DatabaseReset(
        DatabaseResetEngine engine,
        IDatabaseResetter resetter,
        IReadOnlyList<DatabaseTable> tablesToReset,
        DatabaseResetOptions options
    )
    {
        Engine = engine;
        _resetter = resetter;
        TablesToReset = tablesToReset;
        _maxAttempts = options.MaxAttempts;
        _retryDelay = options.RetryDelay;
        _additionalTransientExceptionFilter = options.AdditionalTransientExceptionFilter;
    }

    /// <summary>The resolved database engine used by this resetter.</summary>
    public DatabaseResetEngine Engine { get; }

    /// <summary>The discovered tables owned by this resetter (excluding preserved, history, and filtered tables).</summary>
    public IReadOnlyList<DatabaseTable> TablesToReset { get; }

    /// <summary>
    /// Creates a <see cref="DatabaseReset"/> against the provided open <paramref name="connection"/>, preserving each
    /// registered feature's schema history table under the name its dialect stores it by, and the host-state tables
    /// declared by <see cref="SchemaContribution"/> registrations in <paramref name="services"/>.
    /// </summary>
    /// <remarks>
    /// Use this overload whenever the database belongs to a running host, including a host started by a hand-written
    /// <c>WebApplicationFactory</c>. The host relies on definitions, membership rows, encryption keys, and scope
    /// markers across tests.
    /// </remarks>
    /// <param name="connection">An <b>open</b> <see cref="DbConnection"/>.</param>
    /// <param name="services">
    /// The host's root service provider. Its <see cref="SchemaContribution"/> registrations name the host-state tables.
    /// </param>
    /// <param name="options">
    /// Optional configuration. When <see langword="null"/>, auto-detects the engine from <paramref name="connection"/>
    /// with default preservation rules.
    /// </param>
    /// <param name="cancellationToken">
    /// Token used to cancel schema discovery. When omitted or non-cancellable, defaults to the running xUnit test's
    /// cancellation token when available.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="connection"/> or <paramref name="services"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when <paramref name="connection"/> is not in the <see cref="ConnectionState.Open"/> state, or when
    /// <see cref="PostgreSqlResetStrategy.OrderedDelete"/> encounters a foreign-key cycle.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// Thrown when <see cref="DatabaseResetOptions.Engine"/> is <see cref="DatabaseResetEngine.Auto"/> and the
    /// connection type is not recognized as PostgreSQL, SQL Server, or SQLite.
    /// </exception>
    public static Task<DatabaseReset> CreateAsync(
        DbConnection connection,
        IServiceProvider services,
        DatabaseResetOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(connection);
        Argument.IsNotNull(services);
        options ??= new DatabaseResetOptions();

        List<DatabaseTable> keptTables = [];

        foreach (var contribution in services.GetServices<SchemaContribution>())
        {
            // The dialect names the history table: on SQLite the name carries the schema as a prefix, which the
            // schema-less always-kept entry cannot match. Kept regardless of PreserveHostStateTables because the
            // runner trusts the history and never recreates a table whose step it still records.
            keptTables.Add(
                new DatabaseTable(contribution.Schema, contribution.Dialect.HistoryTableName(contribution.Schema))
            );

            if (options.PreserveHostStateTables)
            {
                foreach (var table in contribution.HostStateTables)
                {
                    keptTables.Add(new DatabaseTable(contribution.Schema, table));
                }
            }
        }

        return _CreateAsync(connection, options, keptTables, cancellationToken);
    }

    /// <summary>
    /// Creates a <see cref="DatabaseReset"/> against the provided open <paramref name="connection"/>, for a database
    /// no host owns.
    /// </summary>
    /// <remarks>
    /// Without a service provider this overload preserves <c>__EFMigrationsHistory</c>,
    /// <c>headless_schema_history</c>, and <see cref="DatabaseResetOptions.TablesToPreserve"/>. On SQLite, where the
    /// schema runner prefixes history tables with the schema name, call the overload that takes the host's
    /// <see cref="IServiceProvider"/> when a host owns the database.
    /// </remarks>
    /// <param name="connection">An <b>open</b> <see cref="DbConnection"/>.</param>
    /// <param name="options">
    /// Optional configuration. When <see langword="null"/>, auto-detects the engine from <paramref name="connection"/>
    /// with default preservation rules.
    /// </param>
    /// <param name="cancellationToken">
    /// Token used to cancel schema discovery. When omitted or non-cancellable, defaults to the running xUnit test's
    /// cancellation token when available.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="connection"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when <paramref name="connection"/> is not in the <see cref="ConnectionState.Open"/> state, or when
    /// <see cref="PostgreSqlResetStrategy.OrderedDelete"/> encounters a foreign-key cycle.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// Thrown when <see cref="DatabaseResetOptions.Engine"/> is <see cref="DatabaseResetEngine.Auto"/> and the
    /// connection type is not recognized as PostgreSQL, SQL Server, or SQLite.
    /// </exception>
    public static Task<DatabaseReset> CreateAsync(
        DbConnection connection,
        DatabaseResetOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(connection);
        return _CreateAsync(connection, options ?? new DatabaseResetOptions(), [], cancellationToken);
    }

    private static async Task<DatabaseReset> _CreateAsync(
        DbConnection connection,
        DatabaseResetOptions options,
        List<DatabaseTable> keptTables,
        CancellationToken cancellationToken
    )
    {
        cancellationToken = DatabaseResetSupport.ResolveCancellationToken(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        Ensure.True(connection.State == ConnectionState.Open, "Connection must be open to create DatabaseReset.");

        var engine = DatabaseResetSupport.ResolveEngine(connection, options.Engine);

        var preservedTables = new List<DatabaseTable>(options.TablesToPreserve.Count + keptTables.Count + 2)
        {
            new(EfMigrationsHistoryTableName),
            new(SchemaRunner.HistoryTableName),
        };
        preservedTables.AddRange(keptTables);
        preservedTables.AddRange(options.TablesToPreserve);

        (IDatabaseResetter resetter, IReadOnlyList<DatabaseTable> tables) result;

        try
        {
            result = engine switch
            {
                DatabaseResetEngine.PostgreSql => await PostgreSqlDatabaseResetter
                    .CreateAsync(connection, options, preservedTables, cancellationToken)
                    .ConfigureAwait(false),
                DatabaseResetEngine.SqlServer => await SqlServerDatabaseResetter
                    .CreateAsync(connection, options, preservedTables, cancellationToken)
                    .ConfigureAwait(false),
                DatabaseResetEngine.Sqlite => await SqliteDatabaseResetter
                    .CreateAsync(connection, options, preservedTables, cancellationToken)
                    .ConfigureAwait(false),
                _ => throw new ArgumentOutOfRangeException(
                    nameof(options),
                    engine,
                    $"Unsupported database reset engine '{engine}'."
                ),
            };
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is not OperationCanceledException)
        {
            throw new OperationCanceledException("Database reset initialization was cancelled.", ex, cancellationToken);
        }

        return new DatabaseReset(engine, result.resetter, result.tables, options);
    }

    /// <summary>
    /// Clears all data from non-preserved tables using the provided open <paramref name="connection"/>, retrying
    /// database deadlocks and lock contention up to <see cref="DatabaseResetOptions.MaxAttempts"/>.
    /// </summary>
    /// <param name="connection">An <b>open</b> <see cref="DbConnection"/>.</param>
    /// <param name="cancellationToken">
    /// Token used to cancel the reset commands and retry delays. When omitted or non-cancellable, defaults to the
    /// running xUnit test's cancellation token when available.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="connection"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when <paramref name="connection"/> is not in the <see cref="ConnectionState.Open"/> state.
    /// </exception>
    public async Task ResetAsync(DbConnection connection, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(connection);
        cancellationToken = DatabaseResetSupport.ResolveCancellationToken(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        Ensure.True(connection.State == ConnectionState.Open, "Connection must be open to reset database.");

        if (_maxAttempts == 1)
        {
            await _ExecuteWithCancellationTranslationAsync(connection, cancellationToken).ConfigureAwait(false);
            return;
        }

        await TransientRetry
            .RunAsync(
                async token => await _ExecuteWithCancellationTranslationAsync(connection, token).ConfigureAwait(false),
                ex =>
                    connection.State == ConnectionState.Open
                    && (
                        DatabaseResetSupport.IsRetryableLockFault(ex)
                        || _additionalTransientExceptionFilter?.Invoke(ex) == true
                    ),
                _maxAttempts,
                failedAttempt =>
                    Argument.IsPositiveOrZero(_retryDelay(failedAttempt), nameof(DatabaseResetOptions.RetryDelay)),
                TimeProvider.System,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Executes a single reset attempt without the standalone deadlock retry loop. Used by
    /// <c>HeadlessTestServer&lt;TProgram&gt;</c> inside its own retry-with-connection-replacement loop so
    /// <see cref="DatabaseResetOptions.MaxAttempts"/> is honored once rather than multiplied.
    /// </summary>
    internal Task ResetOnceAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(connection);
        cancellationToken = DatabaseResetSupport.ResolveCancellationToken(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        Ensure.True(connection.State == ConnectionState.Open, "Connection must be open to reset database.");

        return _ExecuteWithCancellationTranslationAsync(connection, cancellationToken);
    }

    private async Task _ExecuteWithCancellationTranslationAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await _resetter.ResetAsync(connection, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is not OperationCanceledException)
        {
            // Drivers such as Microsoft.Data.SqlClient throw SqlException ("Operation cancelled by user.") when an
            // in-flight command is cancelled via CancellationToken; normalize to OperationCanceledException while
            // keeping the driver exception as the inner exception.
            throw new OperationCanceledException("Database reset was cancelled.", ex, cancellationToken);
        }
    }
}
