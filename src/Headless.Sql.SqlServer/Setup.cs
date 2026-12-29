// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Hosting;
using Headless.Sql.SqlServer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Headless.Sql;

/// <summary>
/// Registration extensions for the SQL Server SQL data-access provider.
/// </summary>
/// <remarks>
/// Both overloads also contribute the <c>sql-sqlserver</c> readiness health check, which runs <c>SELECT 1</c> on a new
/// connection each time health is checked. Remove it with <c>services.RemoveHealthChecks(...)</c>.
/// </remarks>
public static class SetupSqlSqlServer
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers the SQL Server provider: an <see cref="ISqlConnectionFactory"/> bound to
        /// <paramref name="connectionString"/>, the <see cref="IConnectionStringChecker"/> health probe,
        /// and a scoped <see cref="ISqlCurrentConnection"/> that shares one lazily-opened connection per scope.
        /// </summary>
        /// <param name="connectionString">
        /// The SQL Server connection string used for every created connection. Must not be
        /// <see langword="null"/>, empty, or whitespace.
        /// </param>
        /// <returns>The same <paramref name="services"/> collection for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="connectionString"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="connectionString"/> is empty or whitespace.</exception>
        public IServiceCollection AddSqlServerSql(string connectionString)
        {
            Argument.IsNotNull(services);
            Argument.IsNotNullOrWhiteSpace(connectionString);

            services.AddSingleton(new SqlServerConnectionFactory(connectionString));

            return _AddSqlServerSqlCore(services);
        }

        /// <summary>
        /// Registers the SQL Server provider, resolving the connection string from the
        /// <see cref="IServiceProvider"/> at first use. Use this overload when the connection string
        /// depends on other registered services (for example a secrets provider).
        /// </summary>
        /// <param name="connectionStringFactory">
        /// Factory that produces the SQL Server connection string from the resolved service provider.
        /// Must not be <see langword="null"/>.
        /// </param>
        /// <returns>The same <paramref name="services"/> collection for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="connectionStringFactory"/> is <see langword="null"/>.</exception>
        public IServiceCollection AddSqlServerSql(Func<IServiceProvider, string> connectionStringFactory)
        {
            Argument.IsNotNull(services);
            Argument.IsNotNull(connectionStringFactory);

            services.AddSingleton(sp => new SqlServerConnectionFactory(connectionStringFactory(sp)));

            return _AddSqlServerSqlCore(services);
        }
    }

    private static IServiceCollection _AddSqlServerSqlCore(IServiceCollection services)
    {
        services.AddSingleton<ISqlConnectionFactory>(static sp => sp.GetRequiredService<SqlServerConnectionFactory>());
        services.TryAddSingleton<IConnectionStringChecker, SqlServerConnectionStringChecker>();
        services.TryAddScoped<ISqlCurrentConnection, DefaultSqlCurrentConnection>();
        services.AddHeadlessHealthCheck(
            "sql-sqlserver",
            HeadlessHealthCheckResource.Owned(static provider =>
                HeadlessHealthCheckResource.DatabaseKey(
                    "sqlserver",
                    provider.GetService<ISqlConnectionFactory>()?.GetConnectionString()
                )
            ),
            static (provider, cancellationToken) =>
                provider
                    .GetRequiredService<ISqlConnectionFactory>()
                    .PingAsync(
                        provider
                            .GetRequiredService<IOptionsMonitor<HeadlessHealthCheckOptions>>()
                            .Get("sql-sqlserver")
                            .TestCommand
                            ?? "SELECT 1",
                        cancellationToken
                    ),
            HeadlessHealthCheckTags.Database
        );

        return services;
    }
}
