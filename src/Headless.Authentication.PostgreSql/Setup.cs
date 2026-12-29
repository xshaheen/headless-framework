// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication.PostgreSql;
using Headless.Checks;
using Headless.Hosting;
using Headless.Hosting.Schema;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Headless.Authentication;

/// <summary>Chooses PostgreSQL as the authentication challenge and session store.</summary>
public static class SetupAuthenticationPostgreSql
{
    private const string _PackageName = "Headless.Authentication.PostgreSql";

    extension(HeadlessAuthenticationSetupBuilder setup)
    {
        /// <summary>
        /// Stores authentication challenges and sessions in the database registered by <c>AddPostgreSqlSql</c>.
        /// </summary>
        public HeadlessAuthenticationSetupBuilder UsePostgreSql()
        {
            return setup.UsePostgreSql(
                (options, services) =>
                {
                    var shared = services.GetPostgreSqlDataSourceOrConnectionString();

                    if (shared.DataSource is { } dataSource)
                    {
                        options.DataSource = dataSource;
                    }
                    else
                    {
                        options.ConnectionString = shared.ConnectionString!;
                    }
                }
            );
        }

        /// <summary>Stores authentication challenges and sessions in PostgreSQL using <paramref name="connectionString"/>.</summary>
        public HeadlessAuthenticationSetupBuilder UsePostgreSql(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);

            return setup.UsePostgreSql(options => options.ConnectionString = connectionString);
        }

        /// <summary>Stores authentication challenges and sessions in PostgreSQL, bound from <paramref name="configuration"/>.</summary>
        public HeadlessAuthenticationSetupBuilder UsePostgreSql(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterStorageExtension(new PostgreSqlStorageOptionsExtension(configuration));
            return setup;
        }

        /// <summary>Stores authentication challenges and sessions in PostgreSQL, configured by <paramref name="configure"/>.</summary>
        public HeadlessAuthenticationSetupBuilder UsePostgreSql(Action<PostgreSqlAuthenticationOptions> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterStorageExtension(new PostgreSqlStorageOptionsExtension(configure));
            return setup;
        }

        /// <summary>
        /// Stores authentication challenges and sessions in PostgreSQL, configured by <paramref name="configure"/> with
        /// service access.
        /// </summary>
        public HeadlessAuthenticationSetupBuilder UsePostgreSql(
            Action<PostgreSqlAuthenticationOptions, IServiceProvider> configure
        )
        {
            Argument.IsNotNull(configure);

            setup.RegisterStorageExtension(new PostgreSqlStorageOptionsExtension(configure));
            return setup;
        }
    }

    private sealed class PostgreSqlStorageOptionsExtension : IAuthenticationProviderOptionsExtension
    {
        private readonly IConfiguration? _configuration;
        private readonly Action<PostgreSqlAuthenticationOptions>? _configure;
        private readonly Action<PostgreSqlAuthenticationOptions, IServiceProvider>? _configureWithServices;

        public PostgreSqlStorageOptionsExtension(IConfiguration configuration) => _configuration = configuration;

        public PostgreSqlStorageOptionsExtension(Action<PostgreSqlAuthenticationOptions> configure) =>
            _configure = configure;

        public PostgreSqlStorageOptionsExtension(Action<PostgreSqlAuthenticationOptions, IServiceProvider> configure) =>
            _configureWithServices = configure;

        public void AddServices(IServiceCollection services)
        {
            if (_configuration is not null)
            {
                services.Configure<PostgreSqlAuthenticationOptions, PostgreSqlAuthenticationOptionsValidator>(
                    _configuration
                );
            }
            else if (_configure is not null)
            {
                services.Configure<PostgreSqlAuthenticationOptions, PostgreSqlAuthenticationOptionsValidator>(
                    _configure
                );
            }
            else
            {
                services.Configure<PostgreSqlAuthenticationOptions, PostgreSqlAuthenticationOptionsValidator>(
                    _configureWithServices
                );
            }

            services.AddHeadlessSchemaContribution(sp =>
                PostgreSqlAuthenticationSchemaContribution.Create(
                    sp.GetRequiredService<IOptions<PostgreSqlAuthenticationOptions>>().Value
                )
            );
            services.TryAddSingleton<IChallengeStore>(sp => new RelationalChallengeStore(
                PostgreSqlDialect.Instance,
                sp.GetRequiredService<IOptions<PostgreSqlAuthenticationOptions>>().Value,
                sp.GetRequiredService<TimeProvider>(),
                _PackageName
            ));
            services.TryAddSingleton<ISessionStore>(sp => new RelationalSessionStore(
                PostgreSqlDialect.Instance,
                sp.GetRequiredService<IOptions<PostgreSqlAuthenticationOptions>>().Value,
                sp.GetRequiredService<TimeProvider>(),
                _PackageName
            ));
            services.TryAddSingleton<ITotpStore>(sp => new RelationalTotpStore(
                PostgreSqlDialect.Instance,
                sp.GetRequiredService<IOptions<PostgreSqlAuthenticationOptions>>().Value,
                sp.GetRequiredService<TimeProvider>(),
                _PackageName
            ));
        }
    }
}
