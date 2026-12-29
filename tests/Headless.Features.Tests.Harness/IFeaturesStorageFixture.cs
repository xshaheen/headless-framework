// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Caching;
using Headless.Features;
using Headless.Hosting;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>
/// Provider-neutral contract for a raw-ADO features storage fixture. Each leaf fixture owns its own
/// database instance (PostgreSQL, SQL Server, or SQLite) and implements these members; the shared host bootstrap lives
/// in <see cref="FeaturesStorageFixtureExtensions" />. The fixtures derive from the provider's database fixture,
/// so the shared part is an interface rather than an abstract base class.
/// </summary>
public interface IFeaturesStorageFixture
{
    /// <summary>Connection string to the shared container database.</summary>
    string ConnectionString { get; }

    /// <summary>
    /// The exception type the provider's driver raises when the database rejects a write, such as a value longer
    /// than its column (<c>PostgresException</c>, <c>SqlException</c>, or <c>SqliteException</c>).
    /// </summary>
    Type ProviderExceptionType { get; }

    /// <summary>Wires the storage provider for this backend (e.g. <c>setup.UsePostgreSql(connectionString)</c>).</summary>
    void UseStorage(HeadlessFeaturesSetupBuilder setup, string connectionString);

    /// <summary>Drops <paramref name="schema" /> with every table and type the provider's initializer creates.</summary>
    Task DropSchemaAsync(string schema, CancellationToken cancellationToken);

    /// <summary>Reports whether <paramref name="tableName" /> exists in <paramref name="schema" />.</summary>
    Task<bool> TableExistsAsync(string schema, string tableName, CancellationToken cancellationToken);

    /// <summary>The naming style of the fixture's database, which decides the default object names.</summary>
    StorageNamingStyle NamingStyle { get; }

    /// <summary>Qualifies a plain test table in <paramref name="schema" /> for this engine.</summary>
    string QualifyTable(string schema, string tableName) => $"{schema}.{tableName}";

    /// <summary>Whether the engine supports concurrent writers blocking on per-scope row locks.</summary>
    bool SupportsConcurrentWriteBlocking => true;

    /// <summary>Whether the engine exposes column lengths through <c>INFORMATION_SCHEMA.COLUMNS</c>.</summary>
    bool SupportsInformationSchemaColumnLengths => true;

    /// <summary>A connection string to another database on the same server, for refusal tests.</summary>
    string OtherDatabaseConnectionString { get; }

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

    /// <summary>Begins a transaction that reads one snapshot, taken at its first read, until it ends.</summary>
    Task<DbTransaction> BeginSnapshotAsync(DbConnection connection, CancellationToken cancellationToken);

    /// <summary>
    /// The statements that make every row inserted, updated, or deleted in the values table of <paramref name="schema"/>
    /// add one row to <paramref name="counterTable"/>, a table with one integer column.
    /// </summary>
    IEnumerable<string> CountValueWritesSql(string schema, string counterTable);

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
}

/// <summary>Shared host bootstrap for <see cref="IFeaturesStorageFixture" /> implementations.</summary>
public static class FeaturesStorageFixtureExtensions
{
    /// <summary>
    /// Builds an unstarted host that stores features in <paramref name="schema" /> through the fixture's provider.
    /// Pass <paramref name="connectionString" /> to point the provider somewhere other than the fixture's database, and
    /// <paramref name="setupResources" /> <see langword="false" /> for a host whose start must only verify the schema.
    /// </summary>
    public static IHost CreateHost(
        this IFeaturesStorageFixture fixture,
        string schema,
        string? connectionString = null,
        bool setupResources = true,
        Action<IServiceCollection>? configureServices = null
    )
    {
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.Services.AddSingleton(TimeProvider.System);
        // The value store caches every read, and the host refuses to start without a registered cache.
        builder.Services.AddHeadlessCaching(setup => setup.UseInMemory());
        builder.Services.AddHeadlessFeatures(setup =>
        {
            setup.ConfigureStorage(options => options.Schema = schema);
            fixture.UseStorage(setup, connectionString ?? fixture.ConnectionString);
        });

        configureServices?.Invoke(builder.Services);

        if (setupResources)
        {
            builder.Services.AddDeployStepsOnStartup(o => o.Seed = false);
        }

        return builder.Build();
    }
}
