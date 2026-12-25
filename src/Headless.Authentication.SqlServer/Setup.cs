// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication.SqlServer;
using Headless.Checks;
using Headless.Hosting;
using Headless.Hosting.Schema;
using Headless.Sql;
using Headless.Sql.SqlServer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Headless.Authentication;

/// <summary>Chooses SQL Server as the authentication challenge and session store.</summary>
[PublicAPI]
public static class SetupAuthenticationSqlServer
{
    private const string _PackageName = "Headless.Authentication.SqlServer";

    extension(HeadlessAuthenticationSetupBuilder setup)
    {
        /// <summary>
        /// Stores authentication challenges and sessions in the database registered by <c>AddSqlServerSql</c>.
        /// </summary>
        public HeadlessAuthenticationSetupBuilder UseSqlServer()
        {
            return setup.UseSqlServer(
                (options, services) => options.ConnectionString = services.GetSqlServerConnectionString()
            );
        }

        /// <summary>Stores authentication challenges and sessions in SQL Server using <paramref name="connectionString"/>.</summary>
        public HeadlessAuthenticationSetupBuilder UseSqlServer(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);

            return setup.UseSqlServer(options => options.ConnectionString = connectionString);
        }

        /// <summary>Stores authentication challenges and sessions in SQL Server, bound from <paramref name="configuration"/>.</summary>
        public HeadlessAuthenticationSetupBuilder UseSqlServer(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterStorageExtension(new SqlServerStorageOptionsExtension(configuration));
            return setup;
        }

        /// <summary>Stores authentication challenges and sessions in SQL Server, configured by <paramref name="configure"/>.</summary>
        public HeadlessAuthenticationSetupBuilder UseSqlServer(Action<SqlServerAuthenticationOptions> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterStorageExtension(new SqlServerStorageOptionsExtension(configure));
            return setup;
        }

        /// <summary>
        /// Stores authentication challenges and sessions in SQL Server, configured by <paramref name="configure"/> with
        /// service access.
        /// </summary>
        public HeadlessAuthenticationSetupBuilder UseSqlServer(
            Action<SqlServerAuthenticationOptions, IServiceProvider> configure
        )
        {
            Argument.IsNotNull(configure);

            setup.RegisterStorageExtension(new SqlServerStorageOptionsExtension(configure));
            return setup;
        }
    }

    private sealed class SqlServerStorageOptionsExtension : IAuthenticationProviderOptionsExtension
    {
        private readonly IConfiguration? _configuration;
        private readonly Action<SqlServerAuthenticationOptions>? _configure;
        private readonly Action<SqlServerAuthenticationOptions, IServiceProvider>? _configureWithServices;

        public SqlServerStorageOptionsExtension(IConfiguration configuration) => _configuration = configuration;

        public SqlServerStorageOptionsExtension(Action<SqlServerAuthenticationOptions> configure) =>
            _configure = configure;

        public SqlServerStorageOptionsExtension(Action<SqlServerAuthenticationOptions, IServiceProvider> configure) =>
            _configureWithServices = configure;

        public void AddServices(IServiceCollection services)
        {
            if (_configuration is not null)
            {
                services.Configure<SqlServerAuthenticationOptions, SqlServerAuthenticationOptionsValidator>(
                    _configuration
                );
            }
            else if (_configure is not null)
            {
                services.Configure<SqlServerAuthenticationOptions, SqlServerAuthenticationOptionsValidator>(_configure);
            }
            else
            {
                services.Configure<SqlServerAuthenticationOptions, SqlServerAuthenticationOptionsValidator>(
                    _configureWithServices
                );
            }

            services.AddHeadlessSchemaContribution(sp =>
                SqlServerAuthenticationSchemaContribution.Create(
                    sp.GetRequiredService<IOptions<SqlServerAuthenticationOptions>>().Value
                )
            );
            services.TryAddSingleton<IChallengeStore>(sp => new RelationalChallengeStore(
                SqlServerDialect.Instance,
                sp.GetRequiredService<IOptions<SqlServerAuthenticationOptions>>().Value,
                sp.GetRequiredService<TimeProvider>(),
                _PackageName
            ));
            services.TryAddSingleton<ISessionStore>(sp => new RelationalSessionStore(
                SqlServerDialect.Instance,
                sp.GetRequiredService<IOptions<SqlServerAuthenticationOptions>>().Value,
                sp.GetRequiredService<TimeProvider>(),
                _PackageName
            ));
            services.TryAddSingleton<ITotpStore>(sp => new RelationalTotpStore(
                SqlServerDialect.Instance,
                sp.GetRequiredService<IOptions<SqlServerAuthenticationOptions>>().Value,
                sp.GetRequiredService<TimeProvider>(),
                _PackageName
            ));
        }
    }
}
