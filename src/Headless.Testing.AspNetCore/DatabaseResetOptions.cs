// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Checks;
using Headless.Threading;
using Respawn;
using Respawn.Graph;

namespace Headless.Testing.AspNetCore;

/// <summary>
/// Configuration for <see cref="DatabaseReset"/>. Provides Respawner settings and
/// an optional connection provider for <see cref="HeadlessTestServer{TProgram}"/> integration.
/// </summary>
[PublicAPI]
public sealed class DatabaseResetOptions
{
    /// <summary>The database adapter. Defaults to <see cref="DbAdapter.Postgres"/>.</summary>
    public IDbAdapter DbAdapter { get; set; } = Respawn.DbAdapter.Postgres;

    /// <summary>
    /// Additional tables whose rows survive a reset, such as reference data the application seeds once at startup.
    /// The EF Core <c>__EFMigrationsHistory</c> table and the Headless <c>headless_schema_history</c> table are always
    /// preserved, in every schema: deleting either makes the next startup re-run work against a schema that already
    /// exists. A <see cref="Table"/> without a schema matches the name in every schema.
    /// </summary>
    public List<Table> TablesToPreserve { get; init; } = [];

    /// <summary>
    /// Whether the reset also preserves the host-state tables that framework features declare
    /// (<c>SchemaContribution.HostStateTables</c>), including definitions, cluster membership, encryption keys and
    /// scope markers. Defaults to <see langword="true"/>. A test that disables preservation must restore the state
    /// the running host depends on and clear any cached keys before reuse.
    /// It applies to <see cref="HeadlessTestServer{TProgram}.ResetDatabaseAsync"/> and to the
    /// <see cref="DatabaseReset.CreateAsync(DbConnection, IServiceProvider, DatabaseResetOptions?, CancellationToken)"/>
    /// overload that takes the host's service provider; the overload without one has no declarations to read.
    /// </summary>
    public bool PreserveHostStateTables { get; set; } = true;

    /// <summary>
    /// Factory for creating an <em>unopened</em> <see cref="DbConnection"/>.
    /// Required when using <see cref="HeadlessTestServer{TProgram}.ResetDatabaseAsync"/>;
    /// not needed for standalone <see cref="DatabaseReset"/> usage.
    /// </summary>
    public Func<IServiceProvider, DbConnection>? ConnectionProvider { get; set; }

    /// <summary>
    /// Maximum attempts per <see cref="HeadlessTestServer{TProgram}.ResetDatabaseAsync"/> call, including the
    /// first attempt. Defaults to three. Set to one to disable retries.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than one.</exception>
    public int MaxAttempts
    {
        get;
        set => field = Argument.IsPositive(value);
    } = TransientRetry.MaxAttempts;

    /// <summary>
    /// Real-time delay before the test server retries a reset. Receives the failed attempt number, starting at one.
    /// Return a nonnegative delay. Defaults to 100 milliseconds after each failure.
    /// </summary>
    /// <exception cref="ArgumentNullException">The delegate is <see langword="null"/>.</exception>
    public Func<int, TimeSpan> RetryDelay
    {
        get;
        set => field = Argument.IsNotNull(value);
    } = static _ => TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Optional predicate for provider-specific transient exceptions that are not a
    /// <see cref="DbException"/>, <see cref="IOException"/>, or <see cref="System.Net.Sockets.SocketException"/>.
    /// The built-in transient set is always applied before this predicate.
    /// </summary>
    public Func<Exception, bool>? AdditionalTransientExceptionFilter { get; set; }
}
