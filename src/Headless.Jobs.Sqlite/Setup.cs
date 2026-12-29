// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Jobs.Sqlite;
using Headless.Sql;
using Headless.Sql.Sqlite;
using Headless.UnitOfWork;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Extension = Headless.Jobs.RelationalJobsProviderExtension<
    Headless.Jobs.Sqlite.SqliteJobsOptions,
    Headless.Jobs.Sqlite.SqliteJobsOptionsValidator,
    Headless.Jobs.Sqlite.SqliteJobsStorageOptionsValidator
>;

namespace Headless.Jobs;

/// <summary>Chooses SQLite as the durable Jobs store, without Entity Framework Core.</summary>
/// <remarks>
/// SQLite supports neither keyed or idempotent enqueue nor a job's <c>ClusterMaxConcurrency</c>: a keyed call throws
/// <see cref="NotSupportedException" />, and a host that registers a cluster-limited job fails to start.
/// </remarks>
public static class SetupJobsSqlite
{
    extension(JobsOptionsBuilder setup)
    {
        /// <summary>
        /// Stores jobs in SQLite, binding <see cref="SqliteJobsOptions"/> from the canonical
        /// <see cref="SqliteJobsOptions.SectionPath"/> (<c>Headless:Jobs:Sqlite</c>) section when present, and falling back
        /// to the connection registered by <c>AddSqliteSql</c> when no connection string is configured there.
        /// </summary>
        /// <returns>The setup builder for chaining.</returns>
        /// <remarks>
        /// Jobs takes one durable store, and it needs a coordination provider: register one with
        /// <c>AddHeadlessCoordination</c> before <c>AddHeadlessJobs</c>. The tables are created by
        /// <c>resources provision</c> and verified at host start.
        /// Options resolution throws <see cref="InvalidOperationException"/> when no configuration section is present
        /// and <c>AddSqliteSql</c> was not called or registered another provider's connection.
        /// </remarks>
        /// <exception cref="InvalidOperationException">Another durable Jobs store is already registered.</exception>
        [RequiresUnreferencedCode(
            "Binding configuration reflects over the bound type, and trimming can remove the members it sets."
        )]
        [RequiresDynamicCode(
            "Binding configuration to a generic or collection type can require code generated at runtime."
        )]
        public JobsOptionsBuilder UseSqlite()
        {
            new Extension(
                _Provider,
                static (options, services) =>
                    services.BindSectionOrSharedSqliteConnection(
                        options,
                        SqliteJobsOptions.SectionPath,
                        static o => !string.IsNullOrWhiteSpace(o.ConnectionString),
                        static (o, connectionString) => o.ConnectionString = connectionString
                    ),
                SqliteJobsOptions.SectionPath
            ).Register(setup);

            return setup;
        }

        /// <summary>Stores jobs in SQLite, in the database named by <paramref name="connectionString" />.</summary>
        /// <param name="connectionString">The SQLite connection string.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// Jobs takes one durable store, and it needs a coordination provider: register one with
        /// <c>AddHeadlessCoordination</c> before <c>AddHeadlessJobs</c>. The tables are created by
        /// <c>resources provision</c> and verified at host start.
        /// </remarks>
        /// <exception cref="ArgumentException"><paramref name="connectionString" /> is <see langword="null" /> or whitespace.</exception>
        /// <exception cref="InvalidOperationException">Another durable Jobs store is already registered.</exception>
        public JobsOptionsBuilder UseSqlite(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);

            return setup.UseSqlite(options => options.ConnectionString = connectionString);
        }

        /// <summary>
        /// Stores jobs in SQLite, binding <see cref="SqliteJobsOptions" /> from <paramref name="configuration" />.
        /// </summary>
        /// <param name="configuration">The configuration section bound to the provider options.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// Jobs takes one durable store, and it needs a coordination provider: register one with
        /// <c>AddHeadlessCoordination</c> before <c>AddHeadlessJobs</c>. The tables are created by
        /// <c>resources provision</c> and verified at host start.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configuration" /> is <see langword="null" />.</exception>
        /// <exception cref="InvalidOperationException">Another durable Jobs store is already registered.</exception>
        [RequiresUnreferencedCode(
            "Binding configuration reflects over the bound type, and trimming can remove the members it sets."
        )]
        [RequiresDynamicCode(
            "Binding configuration to a generic or collection type can require code generated at runtime."
        )]
        public JobsOptionsBuilder UseSqlite(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            new Extension(_Provider, configuration).Register(setup);

            return setup;
        }

        /// <summary>Stores jobs in SQLite, configured by <paramref name="configure" />.</summary>
        /// <param name="configure">Delegate that configures the provider options.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// Jobs takes one durable store, and it needs a coordination provider: register one with
        /// <c>AddHeadlessCoordination</c> before <c>AddHeadlessJobs</c>. The tables are created by
        /// <c>resources provision</c> and verified at host start.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
        /// <exception cref="InvalidOperationException">Another durable Jobs store is already registered.</exception>
        public JobsOptionsBuilder UseSqlite(Action<SqliteJobsOptions> configure)
        {
            Argument.IsNotNull(configure);

            new Extension(_Provider, configure).Register(setup);

            return setup;
        }

        /// <summary>
        /// Stores jobs in SQLite, configured by <paramref name="configure" /> with access to the application services.
        /// </summary>
        /// <param name="configure">Delegate that configures the provider options with service resolution.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// Jobs takes one durable store, and it needs a coordination provider: register one with
        /// <c>AddHeadlessCoordination</c> before <c>AddHeadlessJobs</c>. The tables are created by
        /// <c>resources provision</c> and verified at host start.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
        /// <exception cref="InvalidOperationException">Another durable Jobs store is already registered.</exception>
        public JobsOptionsBuilder UseSqlite(Action<SqliteJobsOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);

            new Extension(_Provider, configure).Register(setup);

            return setup;
        }
    }

    private static readonly RelationalJobsProvider _Provider = new(
        SqliteDialect.Instance,
        "UseSqlite",
        "Headless.Jobs.Sqlite",
        "jobs-storage-sqlite",
        static (factory, connection, cancellationToken) =>
            factory.BeginAsync((SqliteConnection)connection, cancellationToken),
        static services => services.AddUnitOfWork(),
        SqliteJobsSchemaContribution.Create
    )
    {
        GuidKind = SequentialGuidType.Version7,
        // Keyed writes and cluster slots lock a single key, which SQLite's one database write lock cannot express.
        SupportsKeyedAndIdempotency = false,
        SupportsClusterConcurrency = false,
    };
}
