// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Caching;
using Headless.Hosting;
using Headless.Settings;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>
/// Provider-neutral contract for a raw-ADO settings storage fixture. Each leaf fixture owns its own
/// Testcontainers instance (PostgreSQL or SQL Server) and implements these members; the shared host bootstrap lives
/// in <see cref="SettingsStorageFixtureExtensions" />. The fixtures derive from the provider's container fixture,
/// so the shared part is an interface rather than an abstract base class.
/// </summary>
public interface ISettingsStorageFixture
{
    /// <summary>Connection string to the shared container database.</summary>
    string ConnectionString { get; }

    /// <summary>
    /// The exception type the provider's driver raises when the database rejects a write, such as a value longer
    /// than its column (<c>PostgresException</c> or <c>SqlException</c>).
    /// </summary>
    Type ProviderExceptionType { get; }

    /// <summary>Wires the storage provider for this backend (e.g. <c>setup.UsePostgreSql(connectionString)</c>).</summary>
    void UseStorage(HeadlessSettingsSetupBuilder setup, string connectionString);

    /// <summary>Drops <paramref name="schema" /> with every table and type the provider's initializer creates.</summary>
    Task DropSchemaAsync(string schema, CancellationToken cancellationToken);

    /// <summary>Reports whether <paramref name="tableName" /> exists in <paramref name="schema" />.</summary>
    Task<bool> TableExistsAsync(string schema, string tableName, CancellationToken cancellationToken);

    /// <summary>The naming style of the fixture's database, which decides the default object names.</summary>
    StorageNamingStyle NamingStyle { get; }

    /// <summary>Points <paramref name="builder" /> at this backend's EF Core provider (no connection is opened).</summary>
    void UseEntityFrameworkProvider(DbContextOptionsBuilder builder, string connectionString);

    /// <summary>
    /// Reads the objects the schema runner created for Settings in <paramref name="schema" />: every column as
    /// <c>table.column</c> and every index, primary key included, as <c>table.index</c>. The runner's own
    /// <c>headless_schema_history</c> table is left out, since no Settings EF model maps it.
    /// </summary>
    Task<SettingsStoreObjects> ReadStoreObjectsAsync(string schema, CancellationToken cancellationToken);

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

    /// <summary>Enlists a caller-committed <paramref name="transaction"/> as an observed unit of work.</summary>
    IUnitOfWork EnlistUnitOfWork(IUnitOfWorkFactory factory, DbConnection connection, DbTransaction transaction);
}

/// <summary>A schema's columns and indexes as <c>table.name</c> strings, compared between raw DDL and the EF model.</summary>
public sealed record SettingsStoreObjects(IReadOnlySet<string> Columns, IReadOnlySet<string> Indexes);

/// <summary>Shared host bootstrap for <see cref="ISettingsStorageFixture" /> implementations.</summary>
public static class SettingsStorageFixtureExtensions
{
    /// <summary>
    /// Builds an unstarted host that stores settings in <paramref name="schema" /> through the fixture's provider.
    /// Pass <paramref name="connectionString" /> to point the provider somewhere other than the fixture's database, and
    /// <paramref name="setupResources" /> <see langword="false" /> for a host whose start must only verify the schema.
    /// </summary>
    public static IHost CreateHost(
        this ISettingsStorageFixture fixture,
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
        builder.Services.AddHeadlessSettings(setup =>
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
