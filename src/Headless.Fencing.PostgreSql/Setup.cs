// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Fencing.PostgreSql;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Headless.UnitOfWork;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Extension = Headless.Fencing.RelationalFencingProviderExtension<
    Headless.Fencing.PostgreSql.PostgreSqlFencingOptions,
    Headless.Fencing.PostgreSql.PostgreSqlFencingOptionsValidator,
    Headless.Fencing.PostgreSql.PostgreSqlFencingStorageOptionsValidator
>;

namespace Headless.Fencing;

/// <summary>Chooses PostgreSQL as the fencing provider.</summary>
[PublicAPI]
public static class SetupFencingPostgreSql
{
    extension(HeadlessFencingSetupBuilder setup)
    {
        /// <summary>
        /// Configures PostgreSQL storage by binding <see cref="PostgreSqlFencingOptions"/> from the canonical
        /// <see cref="PostgreSqlFencingOptions.SectionPath"/> (<c>Headless:Fencing:PostgreSql</c>) section when
        /// present, and falling back to the connection registered by <c>AddPostgreSqlSql</c> when no connection string
        /// is configured there.
        /// </summary>
        /// <returns>The setup builder for chaining.</returns>
        /// <remarks>
        /// Options resolution throws <see cref="InvalidOperationException"/> when no configuration section is present
        /// and <c>AddPostgreSqlSql</c> was not called or registered another provider's connection.
        /// </remarks>
        public HeadlessFencingSetupBuilder UsePostgreSql()
        {
            setup.RegisterExtension(
                new Extension(
                    _Provider,
                    static (options, services) =>
                    {
                        var section = services
                            .GetService<IConfiguration>()
                            ?.GetSection(PostgreSqlFencingOptions.SectionPath);
                        var hasSection = section is not null && section.Exists();
                        if (hasSection)
                        {
                            section!.Bind(options);
                        }

                        if (string.IsNullOrWhiteSpace(options.ConnectionString))
                        {
                            if (services.GetService<ISqlConnectionFactory>() is NpgsqlConnectionFactory factory)
                            {
                                options.ConnectionString = factory.GetConnectionString();
                            }
                            else if (!hasSection)
                            {
                                options.ConnectionString = services.GetPostgreSqlConnectionString();
                            }
                        }
                    },
                    PostgreSqlFencingOptions.SectionPath
                )
            );

            return setup;
        }

        /// <summary>Stores leases in PostgreSQL, in the database named by <paramref name="connectionString" />.</summary>
        /// <param name="connectionString">The Npgsql connection string.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// The lease table is created by <c>resources provision</c> and verified at host start.
        /// An enlisted call is accepted only on a unit whose Npgsql connection reaches this same database.
        /// </remarks>
        /// <exception cref="ArgumentException"><paramref name="connectionString" /> is <see langword="null" /> or whitespace.</exception>
        public HeadlessFencingSetupBuilder UsePostgreSql(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);

            return setup.UsePostgreSql(options => options.ConnectionString = connectionString);
        }

        /// <summary>
        /// Stores leases in PostgreSQL, binding <see cref="PostgreSqlFencingOptions" /> from
        /// <paramref name="configuration" />.
        /// </summary>
        /// <param name="configuration">The configuration section bound to the provider options.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// The lease table is created by <c>resources provision</c> and verified at host start.
        /// An enlisted call is accepted only on a unit whose Npgsql connection reaches the configured database.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configuration" /> is <see langword="null" />.</exception>
        public HeadlessFencingSetupBuilder UsePostgreSql(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterExtension(new Extension(_Provider, configuration));

            return setup;
        }

        /// <summary>Stores leases in PostgreSQL, configured by <paramref name="configure" />.</summary>
        /// <param name="configure">Delegate that configures the provider options.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// The lease table is created by <c>resources provision</c> and verified at host start.
        /// An enlisted call is accepted only on a unit whose Npgsql connection reaches the configured database.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
        public HeadlessFencingSetupBuilder UsePostgreSql(Action<PostgreSqlFencingOptions> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new Extension(_Provider, configure));

            return setup;
        }

        /// <summary>
        /// Stores leases in PostgreSQL, configured by <paramref name="configure" /> with access to the application
        /// services.
        /// </summary>
        /// <param name="configure">Delegate that configures the provider options with service resolution.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// The lease table is created by <c>resources provision</c> and verified at host start.
        /// An enlisted call is accepted only on a unit whose Npgsql connection reaches the configured database.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
        public HeadlessFencingSetupBuilder UsePostgreSql(Action<PostgreSqlFencingOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new Extension(_Provider, configure));

            return setup;
        }
    }

    private static readonly RelationalFencingProvider _Provider = new(
        PostgreSqlDialect.Instance,
        "Headless.Fencing.PostgreSql",
        static (factory, connection, cancellationToken) =>
            factory.BeginAsync((NpgsqlConnection)connection, cancellationToken),
        static services => services.AddUnitOfWork(),
        PostgreSqlFencingSchemaContribution.Create,
        FencingReadDialect.PostgreSql
    );
}
