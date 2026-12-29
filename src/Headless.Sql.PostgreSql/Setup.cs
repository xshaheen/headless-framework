// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Hosting;
using Headless.Sql.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Headless.Sql;

/// <summary>
/// Registration extensions for the PostgreSQL SQL data-access provider.
/// </summary>
/// <remarks>
/// Every overload also contributes the <c>sql-postgresql</c> readiness health check, which runs <c>SELECT 1</c> on a new
/// connection each time health is checked. Remove it with <c>services.RemoveHealthChecks(...)</c>.
/// </remarks>
public static class SetupSqlPostgreSql
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers the PostgreSQL provider: an <see cref="ISqlConnectionFactory"/> bound to
        /// <paramref name="connectionString"/>, the <see cref="IConnectionStringChecker"/> health probe,
        /// and a scoped <see cref="ISqlCurrentConnection"/> that shares one lazily-opened connection per scope.
        /// </summary>
        /// <param name="connectionString">
        /// The Npgsql connection string used for every created connection. Must not be
        /// <see langword="null"/>, empty, or whitespace.
        /// </param>
        /// <returns>The same <paramref name="services"/> collection for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="connectionString"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="connectionString"/> is empty or whitespace.</exception>
        public IServiceCollection AddPostgreSqlSql(string connectionString)
        {
            Argument.IsNotNull(services);
            Argument.IsNotNullOrWhiteSpace(connectionString);

            services.AddSingleton<ISqlConnectionFactory>(new NpgsqlConnectionFactory(connectionString));

            return _AddPostgreSqlSqlCore(services);
        }

        /// <summary>
        /// Registers the PostgreSQL provider, resolving the connection string from the
        /// <see cref="IServiceProvider"/> at first use. Use this overload when the connection string
        /// depends on other registered services (for example a secrets provider).
        /// </summary>
        /// <param name="connectionStringFactory">
        /// Factory that produces the Npgsql connection string from the resolved service provider.
        /// Must not be <see langword="null"/>.
        /// </param>
        /// <returns>The same <paramref name="services"/> collection for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="connectionStringFactory"/> is <see langword="null"/>.</exception>
        public IServiceCollection AddPostgreSqlSql(Func<IServiceProvider, string> connectionStringFactory)
        {
            Argument.IsNotNull(services);
            Argument.IsNotNull(connectionStringFactory);

            services.AddSingleton<ISqlConnectionFactory>(sp => new NpgsqlConnectionFactory(
                connectionStringFactory(sp)
            ));

            return _AddPostgreSqlSqlCore(services);
        }

        /// <summary>
        /// Registers the PostgreSQL provider over a caller-owned <see cref="NpgsqlDataSource"/> so raw Headless
        /// stores, schema checks, and EF Core share one connection pool and one set of type mappers and auth callbacks.
        /// </summary>
        /// <param name="dataSource">
        /// The <see cref="NpgsqlDataSource"/> used for every created connection. Headless does not take ownership of
        /// <paramref name="dataSource"/> and will not dispose it when the service provider is disposed.
        /// </param>
        /// <returns>The same <paramref name="services"/> collection for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="dataSource"/> is <see langword="null"/>.</exception>
        public IServiceCollection AddPostgreSqlSql(NpgsqlDataSource dataSource)
        {
            Argument.IsNotNull(services);
            Argument.IsNotNull(dataSource);

            services.AddSingleton<ISqlConnectionFactory>(new NpgsqlConnectionFactory(dataSource));

            return _AddPostgreSqlSqlCore(services);
        }

        /// <summary>
        /// Registers the PostgreSQL provider over a caller-owned <see cref="NpgsqlDataSource"/> resolved from the
        /// <see cref="IServiceProvider"/> on first use.
        /// </summary>
        /// <param name="dataSourceFactory">
        /// Factory that returns the <see cref="NpgsqlDataSource"/> to share. Headless does not take ownership of the
        /// returned data source and will not dispose it.
        /// </param>
        /// <returns>The same <paramref name="services"/> collection for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="dataSourceFactory"/> is <see langword="null"/>.</exception>
        public IServiceCollection AddPostgreSqlSql(Func<IServiceProvider, NpgsqlDataSource> dataSourceFactory)
        {
            Argument.IsNotNull(services);
            Argument.IsNotNull(dataSourceFactory);

            services.AddSingleton<ISqlConnectionFactory>(sp => new NpgsqlConnectionFactory(dataSourceFactory(sp)));

            return _AddPostgreSqlSqlCore(services);
        }

        /// <summary>
        /// Registers the PostgreSQL provider using the <see cref="NpgsqlDataSource"/> already registered in the DI
        /// container (for example via <c>AddNpgsqlDataSource</c> or Aspire).
        /// </summary>
        /// <returns>The same <paramref name="services"/> collection for chaining.</returns>
        /// <remarks>
        /// Resolution of <see cref="ISqlConnectionFactory"/> throws <see cref="InvalidOperationException"/> when no
        /// <see cref="NpgsqlDataSource"/> is registered in the container. Headless does not take ownership of the
        /// resolved data source.
        /// </remarks>
        public IServiceCollection AddPostgreSqlSqlFromContainer()
        {
            Argument.IsNotNull(services);

            services.AddSingleton<ISqlConnectionFactory>(static sp =>
            {
                var dataSource = sp.GetService<NpgsqlDataSource>()
                    ?? throw new InvalidOperationException(
                        $"No {nameof(NpgsqlDataSource)} is registered in the DI container. Register an "
                            + $"{nameof(NpgsqlDataSource)} (for example via AddNpgsqlDataSource) before resolving "
                            + $"{nameof(ISqlConnectionFactory)}, or call AddPostgreSqlSql(dataSource) / "
                            + "AddPostgreSqlSql(connectionString)."
                    );

                return new NpgsqlConnectionFactory(dataSource);
            });

            return _AddPostgreSqlSqlCore(services);
        }
    }

    private static IServiceCollection _AddPostgreSqlSqlCore(IServiceCollection services)
    {
        services.TryAddSingleton<IConnectionStringChecker, NpgsqlConnectionStringChecker>();
        services.TryAddScoped<ISqlCurrentConnection, DefaultSqlCurrentConnection>();
        services.AddHeadlessHealthCheck(
            "sql-postgresql",
            HeadlessHealthCheckResource.Owned(static provider =>
            {
                var factory = provider.GetService<ISqlConnectionFactory>();

                if (factory is NpgsqlConnectionFactory npgsqlFactory)
                {
                    using var connection = npgsqlFactory.CreateUnopenedConnection();

                    return HeadlessHealthCheckResource.DatabaseKey("postgresql", connection.ConnectionString);
                }

                return HeadlessHealthCheckResource.DatabaseKey("postgresql", factory?.GetConnectionString());
            }),
            static (provider, cancellationToken) =>
                provider
                    .GetRequiredService<ISqlConnectionFactory>()
                    .PingAsync(
                        provider
                            .GetRequiredService<IOptionsMonitor<HeadlessHealthCheckOptions>>()
                            .Get("sql-postgresql")
                            .TestCommand
                            ?? "SELECT 1",
                        cancellationToken
                    ),
            HeadlessHealthCheckTags.Database
        );

        return services;
    }
}
