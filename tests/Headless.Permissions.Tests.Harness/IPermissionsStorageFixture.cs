// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Caching;
using Headless.Hosting;
using Headless.Permissions;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>
/// Provider-neutral contract for a raw-ADO permissions storage fixture. Each leaf fixture owns its own
/// database instance (PostgreSQL, SQL Server, or SQLite) and implements these members; the shared host bootstrap lives
/// in <see cref="PermissionsStorageFixtureExtensions" />. The fixtures derive from the provider's database fixture,
/// so the shared part is an interface rather than an abstract base class.
/// </summary>
public interface IPermissionsStorageFixture
{
    /// <summary>Connection string to the shared container database.</summary>
    string ConnectionString { get; }

    /// <summary>A connection string to another database on the same server, for refusal tests.</summary>
    string OtherDatabaseConnectionString { get; }

    /// <summary>The naming style of the fixture's database, which decides the default object names.</summary>
    StorageNamingStyle NamingStyle { get; }

    /// <summary>Wires the storage provider for this backend (e.g. <c>setup.UsePostgreSql(connectionString)</c>).</summary>
    void UseStorage(HeadlessPermissionsSetupBuilder setup, string connectionString);

    /// <summary>Qualifies a plain test table in <paramref name="schema" /> for this engine.</summary>
    string QualifyTable(string schema, string tableName) => $"{schema}.{tableName}";

    /// <summary>Whether the engine supports concurrent writers blocking on per-scope row locks.</summary>
    bool SupportsConcurrentWriteBlocking => true;

    /// <summary>Whether the engine exposes column lengths through <c>INFORMATION_SCHEMA.COLUMNS</c>.</summary>
    bool SupportsInformationSchemaColumnLengths => true;

    /// <summary>Whether the engine supports statement-level insert triggers for counting SQL <c>INSERT</c> commands.</summary>
    bool SupportsStatementInsertCounter => true;

    /// <summary>
    /// Drops <paramref name="schema" /> with every object in it, the schema runner's history included: the runner
    /// trusts that history, so one that outlived the tables would stop them being recreated.
    /// </summary>
    Task DropSchemaAsync(string schema, CancellationToken cancellationToken);

    /// <summary>Reports whether <paramref name="tableName" /> exists in <paramref name="schema" />.</summary>
    Task<bool> TableExistsAsync(string schema, string tableName, CancellationToken cancellationToken);

    /// <summary>Counts the rows of <paramref name="tableName" /> in <paramref name="schema" />.</summary>
    Task<long> CountRowsAsync(string schema, string tableName, CancellationToken cancellationToken);

    /// <summary>
    /// Adds a statement-level insert trigger on the grants table of <paramref name="schema" /> that counts the
    /// <c>INSERT</c> commands the store sends, read back with <see cref="ReadInsertCommandCountAsync" />.
    /// </summary>
    Task CreateInsertCommandCounterAsync(string schema, CancellationToken cancellationToken);

    /// <summary>Reads the count the trigger from <see cref="CreateInsertCommandCounterAsync" /> kept.</summary>
    Task<int> ReadInsertCommandCountAsync(string schema, CancellationToken cancellationToken);

    /// <summary>
    /// The exception type the provider's driver raises when the database rejects a write, such as a value longer
    /// than its column (<c>PostgresException</c>, <c>SqlException</c>, or <c>SqliteException</c>).
    /// </summary>
    Type ProviderExceptionType { get; }

    /// <summary>Counts the sessions of the fixture's database that wait for another session's lock.</summary>
    string BlockedSessionsSql { get; }

    /// <summary>Creates an unopened provider connection.</summary>
    DbConnection CreateConnection(string connectionString);

    /// <summary>Runs <paramref name="operation"/> in a raw-ADO unit of work on <paramref name="connection"/>.</summary>
    Task RunUnitOfWorkAsync(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        Func<IUnitOfWork, Task> operation,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Begins an owned raw-ADO unit of work on <paramref name="connection"/>, for a test that holds two units open at
    /// once.
    /// </summary>
    ValueTask<IUnitOfWork> BeginUnitOfWorkAsync(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        CancellationToken cancellationToken
    );

    /// <summary>Runs <paramref name="work"/> as one owned raw-ADO unit of work on <paramref name="connection"/>.</summary>
    Task RunUnitOfWorkAsync(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        Func<IUnitOfWork, CancellationToken, Task> work,
        CancellationToken cancellationToken
    );

    /// <summary>Runs <paramref name="work"/> as one owned, replayable raw-ADO unit of work.</summary>
    Task RunReplayableUnitOfWorkAsync(
        IUnitOfWorkFactory factory,
        Func<IUnitOfWork, CancellationToken, Task> work,
        CancellationToken cancellationToken
    );

    /// <summary>Enlists a caller-committed <paramref name="transaction"/> as an observed unit of work.</summary>
    IUnitOfWork EnlistUnitOfWork(IUnitOfWorkFactory factory, DbConnection connection, DbTransaction transaction);

    /// <summary>Begins a transaction that reads one snapshot, taken at its first read, until it ends.</summary>
    Task<DbTransaction> BeginSnapshotAsync(DbConnection connection, CancellationToken cancellationToken);
}

/// <summary>Shared host bootstrap for <see cref="IPermissionsStorageFixture" /> implementations.</summary>
public static class PermissionsStorageFixtureExtensions
{
    /// <summary>
    /// Builds an unstarted host that stores permissions in <paramref name="schema" /> through the fixture's provider.
    /// <paramref name="configureStorage" /> adjusts the storage options after the schema is set, and
    /// <paramref name="configureServices" /> registers services before the permissions registration.
    /// </summary>
    public static IHost CreateHost(
        this IPermissionsStorageFixture fixture,
        string schema,
        Action<PermissionsStorageOptions>? configureStorage = null,
        Action<IServiceCollection>? configureServices = null
    )
    {
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.Services.AddSingleton(TimeProvider.System);
        configureServices?.Invoke(builder.Services);
        // Grant caching is required, and the host refuses to start without a registered cache.
        builder.Services.AddHeadlessCaching(setup => setup.UseInMemory());
        builder.Services.AddHeadlessPermissions(setup =>
        {
            setup.ConfigureStorage(options =>
            {
                options.Schema = schema;
                configureStorage?.Invoke(options);
            });
            fixture.UseStorage(setup, fixture.ConnectionString);
        });
        builder.Services.AddDeployStepsOnStartup(o => o.Seed = false);

        return builder.Build();
    }

    /// <summary>The permission grants table name the fixture's database uses by default.</summary>
    public static string GrantsTable(this IPermissionsStorageFixture fixture)
    {
        return new PermissionsStorageOptions().ResolvePermissionGrantsTableName(fixture.NamingStyle);
    }

    /// <summary>The scope lock table name the fixture's database uses by default.</summary>
    public static string ScopesTable(this IPermissionsStorageFixture fixture)
    {
        return new PermissionsStorageOptions().ResolvePermissionGrantScopesTableName(fixture.NamingStyle);
    }
}
