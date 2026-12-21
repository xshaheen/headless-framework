// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Checks;
using Headless.Threading;

namespace Headless.Testing.Database;

/// <summary>
/// Configuration for <see cref="DatabaseReset"/> and <c>HeadlessTestServer&lt;TProgram&gt;</c> database resets.
/// </summary>
[PublicAPI]
public sealed class DatabaseResetOptions
{
    /// <summary>
    /// The database engine to use. Defaults to <see cref="DatabaseResetEngine.Auto"/>, which detects PostgreSQL,
    /// SQL Server, or SQLite from the <see cref="DbConnection"/> type. Set explicitly when wrapping a connection in a
    /// custom <see cref="DbConnection"/> subclass.
    /// </summary>
    public DatabaseResetEngine Engine { get; set; } = DatabaseResetEngine.Auto;

    /// <summary>
    /// The reset strategy used on PostgreSQL. Defaults to <see cref="PostgreSqlResetStrategy.ReplicaDelete"/>.
    /// Ignored on SQL Server and SQLite.
    /// </summary>
    public PostgreSqlResetStrategy PostgreSqlStrategy { get; set; } = PostgreSqlResetStrategy.ReplicaDelete;

    /// <summary>
    /// Additional tables whose rows survive a reset, such as reference data the application seeds once at startup.
    /// The EF Core <c>__EFMigrationsHistory</c> table and the Headless <c>headless_schema_history</c> table are always
    /// preserved, in every schema: deleting either makes the next startup re-run work against a schema that already
    /// exists. A <see cref="DatabaseTable"/> without a schema matches the name in every schema.
    /// </summary>
    public List<DatabaseTable> TablesToPreserve { get; init; } = [];

    /// <summary>
    /// Schemas to include when discovering resettable tables. When empty (the default), every non-system schema in
    /// the current database is included. Use this to logically isolate a resetter to one schema on a shared database;
    /// note that cross-schema foreign keys with <c>ON DELETE CASCADE</c> (or any cross-schema foreign key under
    /// <see cref="PostgreSqlResetStrategy.DirtyTruncate"/>) still follow database cascade semantics. Ignored on SQLite,
    /// which has no multi-schema table namespace.
    /// </summary>
    public List<string> SchemasToInclude { get; init; } = [];

    /// <summary>
    /// Schemas to exclude from discovery. Takes precedence over <see cref="SchemasToInclude"/> when a schema appears
    /// in both. Ignored on SQLite.
    /// </summary>
    public List<string> SchemasToExclude { get; init; } = [];

    /// <summary>
    /// Optional predicate that narrows which discovered tables this resetter owns. When set, only tables for which the
    /// predicate returns <see langword="true"/> are reset; all other tables are left untouched. Useful for
    /// prefix-isolated test runs (such as <c>Headless:Prefix</c> or SQLite prefixed schemas) sharing a database.
    /// History and preserved tables are still excluded even when the predicate returns <see langword="true"/>.
    /// </summary>
    public Func<DatabaseTable, bool>? TableFilter { get; set; }

    /// <summary>
    /// Whether the reset also preserves the host-state tables that framework features declare
    /// (<c>SchemaContribution.HostStateTables</c>), including definitions, cluster membership, encryption keys, and
    /// scope markers. Defaults to <see langword="true"/>. A test that disables preservation must restore the state the
    /// running host depends on and clear any cached keys before reuse. Applies when creating a
    /// <see cref="DatabaseReset"/> with the host's <see cref="IServiceProvider"/>.
    /// </summary>
    public bool PreserveHostStateTables { get; set; } = true;

    /// <summary>
    /// Optional command timeout applied to discovery and reset commands. When <see langword="null"/> (the default),
    /// each driver's default command timeout is used.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than or equal to zero.</exception>
    public TimeSpan? CommandTimeout
    {
        get;
        set
        {
            if (value is { } timeout)
            {
                Argument.IsPositive(timeout);
            }

            field = value;
        }
    }

    /// <summary>
    /// Factory for creating an <em>unopened</em> <see cref="DbConnection"/>. Required when configuring
    /// <c>HeadlessTestServer&lt;TProgram&gt;.ConfigureDatabaseReset</c>; not needed for standalone
    /// <see cref="DatabaseReset"/> usage.
    /// </summary>
    public Func<IServiceProvider, DbConnection>? ConnectionProvider { get; set; }

    /// <summary>
    /// Maximum attempts per reset call, including the first attempt. Defaults to three. Set to one to disable retries.
    /// Standalone <see cref="DatabaseReset.ResetAsync"/> retries database deadlocks and lock contention up to this
    /// count; <c>HeadlessTestServer&lt;TProgram&gt;.ResetDatabaseAsync</c> retries all transient failures up to this
    /// count with fresh connections.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than one.</exception>
    public int MaxAttempts
    {
        get;
        set => field = Argument.IsPositive(value);
    } = TransientRetry.MaxAttempts;

    /// <summary>
    /// Real-time delay before retrying a reset. Receives the failed attempt number, starting at one. Return a
    /// nonnegative delay. Defaults to 100 milliseconds after each failure.
    /// </summary>
    /// <exception cref="ArgumentNullException">The delegate is <see langword="null"/>.</exception>
    public Func<int, TimeSpan> RetryDelay
    {
        get;
        set => field = Argument.IsNotNull(value);
    } = static _ => TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Optional predicate for provider-specific transient exceptions that are not a <see cref="DbException"/>,
    /// <see cref="IOException"/>, or <see cref="System.Net.Sockets.SocketException"/>. The built-in transient set is
    /// always applied before this predicate.
    /// </summary>
    public Func<Exception, bool>? AdditionalTransientExceptionFilter { get; set; }
}
