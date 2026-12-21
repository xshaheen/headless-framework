// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Idempotency.PostgreSql;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Headless.UnitOfWork;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Extension = Headless.Idempotency.RelationalIdempotencyProviderExtension<
    Headless.Idempotency.PostgreSql.PostgreSqlIdempotencyOptions,
    Headless.Idempotency.PostgreSql.PostgreSqlIdempotencyOptionsValidator,
    Headless.Idempotency.PostgreSql.PostgreSqlIdempotencyStorageOptionsValidator
>;

namespace Headless.Idempotency;

/// <summary>Chooses PostgreSQL as the idempotency provider.</summary>
[PublicAPI]
public static class SetupIdempotencyPostgreSql
{
    extension(HeadlessIdempotencySetupBuilder setup)
    {
        /// <summary>
        /// Configures PostgreSQL storage by binding <see cref="PostgreSqlIdempotencyOptions"/> from the canonical
        /// <see cref="PostgreSqlIdempotencyOptions.SectionPath"/> (<c>Headless:Idempotency:PostgreSql</c>) section when
        /// present, and falling back to the connection registered by <c>AddPostgreSqlSql</c> when no connection string
        /// is configured there.
        /// </summary>
        /// <returns>The setup builder for chaining.</returns>
        /// <remarks>
        /// Options resolution throws <see cref="InvalidOperationException"/> when no configuration section is present
        /// and <c>AddPostgreSqlSql</c> was not called or registered another provider's connection.
        /// </remarks>
        public HeadlessIdempotencySetupBuilder UsePostgreSql()
        {
            setup.RegisterExtension(
                new Extension(
                    _Provider,
                    static (options, services) =>
                    {
                        var section = services
                            .GetService<IConfiguration>()
                            ?.GetSection(PostgreSqlIdempotencyOptions.SectionPath);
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
                    PostgreSqlIdempotencyOptions.SectionPath
                )
            );

            return setup;
        }

        /// <summary>
        /// Stores idempotency records in PostgreSQL, in the database named by <paramref name="connectionString" />.
        /// </summary>
        /// <param name="connectionString">The Npgsql connection string.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// The record table is created by <c>resources provision</c> and verified at host start.
        /// An enlisted call is accepted only on a unit whose Npgsql connection reaches this same database.
        /// </remarks>
        /// <exception cref="ArgumentException"><paramref name="connectionString" /> is <see langword="null" /> or whitespace.</exception>
        public HeadlessIdempotencySetupBuilder UsePostgreSql(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);

            return setup.UsePostgreSql(options => options.ConnectionString = connectionString);
        }

        /// <summary>
        /// Stores idempotency records in PostgreSQL, binding <see cref="PostgreSqlIdempotencyOptions" /> from
        /// <paramref name="configuration" />.
        /// </summary>
        /// <param name="configuration">The configuration section bound to the provider options.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// The record table is created by <c>resources provision</c> and verified at host start.
        /// An enlisted call is accepted only on a unit whose Npgsql connection reaches the configured database.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configuration" /> is <see langword="null" />.</exception>
        public HeadlessIdempotencySetupBuilder UsePostgreSql(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterExtension(new Extension(_Provider, configuration));

            return setup;
        }

        /// <summary>Stores idempotency records in PostgreSQL, configured by <paramref name="configure" />.</summary>
        /// <param name="configure">Delegate that configures the provider options.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// The record table is created by <c>resources provision</c> and verified at host start.
        /// An enlisted call is accepted only on a unit whose Npgsql connection reaches the configured database.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
        public HeadlessIdempotencySetupBuilder UsePostgreSql(Action<PostgreSqlIdempotencyOptions> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new Extension(_Provider, configure));

            return setup;
        }

        /// <summary>
        /// Stores idempotency records in PostgreSQL, configured by <paramref name="configure" /> with access to the
        /// application services.
        /// </summary>
        /// <param name="configure">Delegate that configures the provider options with service resolution.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// The record table is created by <c>resources provision</c> and verified at host start.
        /// An enlisted call is accepted only on a unit whose Npgsql connection reaches the configured database.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
        public HeadlessIdempotencySetupBuilder UsePostgreSql(
            Action<PostgreSqlIdempotencyOptions, IServiceProvider> configure
        )
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new Extension(_Provider, configure));

            return setup;
        }
    }

    private static readonly RelationalIdempotencyProvider _Provider = new(
        PostgreSqlDialect.Instance,
        "Headless.Idempotency.PostgreSql",
        static (factory, connection, cancellationToken) =>
            factory.BeginAsync((NpgsqlConnection)connection, cancellationToken),
        static services => services.AddUnitOfWork(),
        PostgreSqlIdempotencySchemaContribution.Create,
        "octet_length"
    );
}
