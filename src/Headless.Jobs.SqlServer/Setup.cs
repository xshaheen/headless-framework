// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Jobs.SqlServer;
using Headless.Sql;
using Headless.Sql.SqlServer;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Extension = Headless.Jobs.RelationalJobsProviderExtension<
    Headless.Jobs.SqlServer.SqlServerJobsOptions,
    Headless.Jobs.SqlServer.SqlServerJobsOptionsValidator,
    Headless.Jobs.SqlServer.SqlServerJobsStorageOptionsValidator
>;

namespace Headless.Jobs;

/// <summary>Chooses SQL Server as the durable Jobs store, without Entity Framework Core.</summary>
public static class SetupJobsSqlServer
{
    extension(JobsOptionsBuilder setup)
    {
        /// <summary>
        /// Stores jobs in SQL Server, binding <see cref="SqlServerJobsOptions"/> from the canonical
        /// <see cref="SqlServerJobsOptions.SectionPath"/> (<c>Headless:Jobs:SqlServer</c>) section when present, and falling back
        /// to the connection registered by <c>AddSqlServerSql</c> when no connection string is configured there.
        /// </summary>
        /// <returns>The setup builder for chaining.</returns>
        /// <remarks>
        /// Jobs takes one durable store, and it needs a coordination provider: register one with
        /// <c>AddHeadlessCoordination</c> before <c>AddHeadlessJobs</c>. The tables are created by
        /// <c>resources provision</c> and verified at host start.
        /// Options resolution throws <see cref="InvalidOperationException"/> when no configuration section is present
        /// and <c>AddSqlServerSql</c> was not called or registered another provider's connection.
        /// </remarks>
        /// <exception cref="InvalidOperationException">Another durable Jobs store is already registered.</exception>
        [RequiresUnreferencedCode(
            "Binding configuration reflects over the bound type, and trimming can remove the members it sets."
        )]
        [RequiresDynamicCode(
            "Binding configuration to a generic or collection type can require code generated at runtime."
        )]
        public JobsOptionsBuilder UseSqlServer()
        {
            new Extension(
                _Provider,
                static (options, services) =>
                    services.BindSectionOrSharedSqlServerConnection(
                        options,
                        SqlServerJobsOptions.SectionPath,
                        static o => !string.IsNullOrWhiteSpace(o.ConnectionString),
                        static (o, connectionString) => o.ConnectionString = connectionString
                    ),
                SqlServerJobsOptions.SectionPath
            ).Register(setup);

            return setup;
        }

        /// <summary>Stores jobs in SQL Server, in the database named by <paramref name="connectionString" />.</summary>
        /// <param name="connectionString">The SqlClient connection string.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// Jobs takes one durable store, and it needs a coordination provider: register one with
        /// <c>AddHeadlessCoordination</c> before <c>AddHeadlessJobs</c>. The tables are created by
        /// <c>resources provision</c> and verified at host start.
        /// </remarks>
        /// <exception cref="ArgumentException"><paramref name="connectionString" /> is <see langword="null" /> or whitespace.</exception>
        /// <exception cref="InvalidOperationException">Another durable Jobs store is already registered.</exception>
        public JobsOptionsBuilder UseSqlServer(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);

            return setup.UseSqlServer(options => options.ConnectionString = connectionString);
        }

        /// <summary>
        /// Stores jobs in SQL Server, binding <see cref="SqlServerJobsOptions" /> from <paramref name="configuration" />.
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
        public JobsOptionsBuilder UseSqlServer(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            new Extension(_Provider, configuration).Register(setup);

            return setup;
        }

        /// <summary>Stores jobs in SQL Server, configured by <paramref name="configure" />.</summary>
        /// <param name="configure">Delegate that configures the provider options.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// Jobs takes one durable store, and it needs a coordination provider: register one with
        /// <c>AddHeadlessCoordination</c> before <c>AddHeadlessJobs</c>. The tables are created by
        /// <c>resources provision</c> and verified at host start.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
        /// <exception cref="InvalidOperationException">Another durable Jobs store is already registered.</exception>
        public JobsOptionsBuilder UseSqlServer(Action<SqlServerJobsOptions> configure)
        {
            Argument.IsNotNull(configure);

            new Extension(_Provider, configure).Register(setup);

            return setup;
        }

        /// <summary>
        /// Stores jobs in SQL Server, configured by <paramref name="configure" /> with access to the application services.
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
        public JobsOptionsBuilder UseSqlServer(Action<SqlServerJobsOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);

            new Extension(_Provider, configure).Register(setup);

            return setup;
        }
    }

    private static readonly RelationalJobsProvider _Provider = new(
        SqlServerDialect.Instance,
        "UseSqlServer",
        "Headless.Jobs.SqlServer",
        "jobs-storage-sqlserver",
        static (factory, connection, cancellationToken) =>
            factory.BeginAsync((SqlConnection)connection, cancellationToken),
        static services => services.AddUnitOfWork(),
        SqlServerJobsSchemaContribution.Create
    )
    {
        GuidKind = SequentialGuidType.SqlServer,
    };
}
