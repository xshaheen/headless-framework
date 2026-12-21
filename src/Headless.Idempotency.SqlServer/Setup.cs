// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Idempotency.SqlServer;
using Headless.Sql;
using Headless.Sql.SqlServer;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Extension = Headless.Idempotency.RelationalIdempotencyProviderExtension<
    Headless.Idempotency.SqlServer.SqlServerIdempotencyOptions,
    Headless.Idempotency.SqlServer.SqlServerIdempotencyOptionsValidator,
    Headless.Idempotency.SqlServer.SqlServerIdempotencyStorageOptionsValidator
>;

namespace Headless.Idempotency;

/// <summary>Chooses SQL Server as the idempotency provider.</summary>
[PublicAPI]
public static class SetupIdempotencySqlServer
{
    extension(HeadlessIdempotencySetupBuilder setup)
    {
        /// <summary>
        /// Configures SQL Server storage by binding <see cref="SqlServerIdempotencyOptions"/> from the canonical
        /// <see cref="SqlServerIdempotencyOptions.SectionPath"/> (<c>Headless:Idempotency:SqlServer</c>) section when
        /// present, and falling back to the connection registered by <c>AddSqlServerSql</c> when no connection string
        /// is configured there.
        /// </summary>
        /// <returns>The setup builder for chaining.</returns>
        /// <remarks>
        /// Options resolution throws <see cref="InvalidOperationException"/> when no configuration section is present
        /// and <c>AddSqlServerSql</c> was not called or registered another provider's connection.
        /// </remarks>
        public HeadlessIdempotencySetupBuilder UseSqlServer()
        {
            setup.RegisterExtension(
                new Extension(
                    _Provider,
                    static (options, services) =>
                    {
                        var section = services
                            .GetService<IConfiguration>()
                            ?.GetSection(SqlServerIdempotencyOptions.SectionPath);
                        var hasSection = section is not null && section.Exists();
                        if (hasSection)
                        {
                            section!.Bind(options);
                        }

                        if (string.IsNullOrWhiteSpace(options.ConnectionString))
                        {
                            if (services.GetService<ISqlConnectionFactory>() is SqlServerConnectionFactory factory)
                            {
                                options.ConnectionString = factory.GetConnectionString();
                            }
                            else if (!hasSection)
                            {
                                options.ConnectionString = services.GetSqlServerConnectionString();
                            }
                        }
                    },
                    SqlServerIdempotencyOptions.SectionPath
                )
            );

            return setup;
        }

        /// <summary>
        /// Stores idempotency records in SQL Server, in the database named by <paramref name="connectionString" />.
        /// </summary>
        /// <param name="connectionString">The SqlClient connection string.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// The record table is created by <c>resources provision</c> and verified at host start.
        /// An enlisted call is accepted only on a unit whose SqlClient connection reaches this same database.
        /// </remarks>
        /// <exception cref="ArgumentException"><paramref name="connectionString" /> is <see langword="null" /> or whitespace.</exception>
        public HeadlessIdempotencySetupBuilder UseSqlServer(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);

            return setup.UseSqlServer(options => options.ConnectionString = connectionString);
        }

        /// <summary>
        /// Stores idempotency records in SQL Server, binding <see cref="SqlServerIdempotencyOptions" /> from
        /// <paramref name="configuration" />.
        /// </summary>
        /// <param name="configuration">The configuration section bound to the provider options.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// The record table is created by <c>resources provision</c> and verified at host start.
        /// An enlisted call is accepted only on a unit whose SqlClient connection reaches the configured database.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configuration" /> is <see langword="null" />.</exception>
        public HeadlessIdempotencySetupBuilder UseSqlServer(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterExtension(new Extension(_Provider, configuration));

            return setup;
        }

        /// <summary>Stores idempotency records in SQL Server, configured by <paramref name="configure" />.</summary>
        /// <param name="configure">Delegate that configures the provider options.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// The record table is created by <c>resources provision</c> and verified at host start.
        /// An enlisted call is accepted only on a unit whose SqlClient connection reaches the configured database.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
        public HeadlessIdempotencySetupBuilder UseSqlServer(Action<SqlServerIdempotencyOptions> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new Extension(_Provider, configure));

            return setup;
        }

        /// <summary>
        /// Stores idempotency records in SQL Server, configured by <paramref name="configure" /> with access to the
        /// application services.
        /// </summary>
        /// <param name="configure">Delegate that configures the provider options with service resolution.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// The record table is created by <c>resources provision</c> and verified at host start.
        /// An enlisted call is accepted only on a unit whose SqlClient connection reaches the configured database.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
        public HeadlessIdempotencySetupBuilder UseSqlServer(
            Action<SqlServerIdempotencyOptions, IServiceProvider> configure
        )
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new Extension(_Provider, configure));

            return setup;
        }
    }

    private static readonly RelationalIdempotencyProvider _Provider = new(
        SqlServerDialect.Instance,
        "Headless.Idempotency.SqlServer",
        static (factory, connection, cancellationToken) =>
            factory.BeginAsync((SqlConnection)connection, cancellationToken),
        static services => services.AddUnitOfWork(),
        SqlServerIdempotencySchemaContribution.Create,
        "DATALENGTH"
    );
}
