// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Jobs.PostgreSql;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Headless.UnitOfWork;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Extension = Headless.Jobs.RelationalJobsProviderExtension<
    Headless.Jobs.PostgreSql.PostgreSqlJobsOptions,
    Headless.Jobs.PostgreSql.PostgreSqlJobsOptionsValidator,
    Headless.Jobs.PostgreSql.PostgreSqlJobsStorageOptionsValidator
>;

namespace Headless.Jobs;

/// <summary>Chooses PostgreSQL as the durable Jobs store, without Entity Framework Core.</summary>
public static class SetupJobsPostgreSql
{
    extension(JobsOptionsBuilder setup)
    {
        /// <summary>
        /// Stores jobs in PostgreSQL, binding <see cref="PostgreSqlJobsOptions"/> from the canonical
        /// <see cref="PostgreSqlJobsOptions.SectionPath"/> (<c>Headless:Jobs:PostgreSql</c>) section when present, and falling back
        /// to the connection registered by <c>AddPostgreSqlSql</c> when no connection string is configured there.
        /// </summary>
        /// <returns>The setup builder for chaining.</returns>
        /// <remarks>
        /// Jobs takes one durable store, and it needs a coordination provider: register one with
        /// <c>AddHeadlessCoordination</c> before <c>AddHeadlessJobs</c>. The tables are created by
        /// <c>resources provision</c> and verified at host start.
        /// Options resolution throws <see cref="InvalidOperationException"/> when no configuration section is present
        /// and <c>AddPostgreSqlSql</c> was not called or registered another provider's connection.
        /// </remarks>
        /// <exception cref="InvalidOperationException">Another durable Jobs store is already registered.</exception>
        [RequiresUnreferencedCode(
            "Binding configuration reflects over the bound type, and trimming can remove the members it sets."
        )]
        [RequiresDynamicCode(
            "Binding configuration to a generic or collection type can require code generated at runtime."
        )]
        public JobsOptionsBuilder UsePostgreSql()
        {
            new Extension(
                _Provider,
                static (options, services) =>
                    services.BindSectionOrSharedPostgreSqlConnection(
                        options,
                        PostgreSqlJobsOptions.SectionPath,
                        static o => o.DataSource is not null || !string.IsNullOrWhiteSpace(o.ConnectionString),
                        static (o, connectionString) => o.ConnectionString = connectionString,
                        setDataSource: static (o, dataSource) => o.DataSource = dataSource
                    ),
                PostgreSqlJobsOptions.SectionPath
            ).Register(setup);

            return setup;
        }

        /// <summary>Stores jobs in PostgreSQL, in the database named by <paramref name="connectionString" />.</summary>
        /// <param name="connectionString">The Npgsql connection string.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// Jobs takes one durable store, and it needs a coordination provider: register one with
        /// <c>AddHeadlessCoordination</c> before <c>AddHeadlessJobs</c>. The tables are created by
        /// <c>resources provision</c> and verified at host start.
        /// </remarks>
        /// <exception cref="ArgumentException"><paramref name="connectionString" /> is <see langword="null" /> or whitespace.</exception>
        /// <exception cref="InvalidOperationException">Another durable Jobs store is already registered.</exception>
        public JobsOptionsBuilder UsePostgreSql(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);

            return setup.UsePostgreSql(options => options.ConnectionString = connectionString);
        }

        /// <summary>
        /// Stores jobs in PostgreSQL, binding <see cref="PostgreSqlJobsOptions" /> from <paramref name="configuration" />.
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
        public JobsOptionsBuilder UsePostgreSql(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            new Extension(_Provider, configuration).Register(setup);

            return setup;
        }

        /// <summary>Stores jobs in PostgreSQL, configured by <paramref name="configure" />.</summary>
        /// <param name="configure">Delegate that configures the provider options.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// Jobs takes one durable store, and it needs a coordination provider: register one with
        /// <c>AddHeadlessCoordination</c> before <c>AddHeadlessJobs</c>. The tables are created by
        /// <c>resources provision</c> and verified at host start.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
        /// <exception cref="InvalidOperationException">Another durable Jobs store is already registered.</exception>
        public JobsOptionsBuilder UsePostgreSql(Action<PostgreSqlJobsOptions> configure)
        {
            Argument.IsNotNull(configure);

            new Extension(_Provider, configure).Register(setup);

            return setup;
        }

        /// <summary>
        /// Stores jobs in PostgreSQL, configured by <paramref name="configure" /> with access to the application services.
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
        public JobsOptionsBuilder UsePostgreSql(Action<PostgreSqlJobsOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);

            new Extension(_Provider, configure).Register(setup);

            return setup;
        }
    }

    private static readonly RelationalJobsProvider _Provider = new(
        PostgreSqlDialect.Instance,
        "UsePostgreSql",
        "Headless.Jobs.PostgreSql",
        "jobs-storage-postgresql",
        static (factory, connection, cancellationToken) =>
            factory.BeginAsync((NpgsqlConnection)connection, cancellationToken),
        static services => services.AddUnitOfWork(),
        PostgreSqlJobsSchemaContribution.Create
    )
    {
        GuidKind = SequentialGuidType.Version7,
    };
}
