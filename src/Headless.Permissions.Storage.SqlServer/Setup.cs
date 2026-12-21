// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Permissions.SqlServer;
using Headless.Sql;
using Headless.Sql.SqlServer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Headless.Permissions;

/// <summary>
/// Registers the SQL Server raw-DDL storage provider for Headless Permissions.
/// </summary>
[PublicAPI]
public static class SetupPermissionsSqlServer
{
    extension(HeadlessPermissionsSetupBuilder setup)
    {
        /// <summary>
        /// Configures SQL Server storage by binding <see cref="SqlServerPermissionsOptions"/> from the canonical
        /// <see cref="SqlServerPermissionsOptions.SectionPath"/> (<c>Headless:Permissions:Storage:SqlServer</c>)
        /// section when present, and falling back to the connection registered by <c>AddSqlServerSql</c> when no
        /// connection string is configured there.
        /// </summary>
        /// <returns>The setup builder for chaining.</returns>
        /// <remarks>
        /// Options resolution throws <see cref="InvalidOperationException"/> when no configuration section is present
        /// and <c>AddSqlServerSql</c> was not called or registered another provider's connection.
        /// </remarks>
        public HeadlessPermissionsSetupBuilder UseSqlServer()
        {
            setup.RegisterExtension(
                new SqlServerPermissionsOptionsExtension(
                    static (options, services) =>
                    {
                        var section = services
                            .GetService<IConfiguration>()
                            ?.GetSection(SqlServerPermissionsOptions.SectionPath);
                        var hasSection = section is not null && section.Exists();
                        if (hasSection)
                        {
                            section!.Bind(options);
                        }

                        var hasConnectionStringKey =
                            section?.GetSection(nameof(SqlServerPermissionsOptions.ConnectionString)).Value is not null;

                        if (!hasConnectionStringKey && string.IsNullOrWhiteSpace(options.ConnectionString))
                        {
                            if (services.GetService<ISqlConnectionFactory>() is SqlServerConnectionFactory factory)
                            {
                                options.ConnectionString = factory.GetConnectionString();
                            }
                            else if (!hasSection || services.GetService<ISqlConnectionFactory>() is not null)
                            {
                                options.ConnectionString = services.GetSqlServerConnectionString();
                            }
                        }
                    },
                    SqlServerPermissionsOptions.SectionPath
                )
            );

            return setup;
        }

        /// <summary>
        /// Configures the permissions system to use SQL Server for raw-DDL storage, setting the connection
        /// string directly.
        /// </summary>
        /// <param name="connectionString">The SQL Server connection string.</param>
        public HeadlessPermissionsSetupBuilder UseSqlServer(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);

            return setup.UseSqlServer(options => options.ConnectionString = connectionString);
        }

        /// <summary>
        /// Configures the permissions system to use SQL Server for raw-DDL storage, binding
        /// <see cref="SqlServerPermissionsOptions"/> from <paramref name="configuration"/>.
        /// </summary>
        /// <param name="configuration">
        /// The configuration section to bind into <see cref="SqlServerPermissionsOptions"/>.
        /// </param>
        public HeadlessPermissionsSetupBuilder UseSqlServer(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterExtension(new SqlServerPermissionsOptionsExtension(configuration));

            return setup;
        }

        /// <summary>
        /// Configures the permissions system to use SQL Server for raw-DDL storage, applying
        /// <paramref name="configure"/> to <see cref="SqlServerPermissionsOptions"/>.
        /// </summary>
        /// <param name="configure">Delegate that configures the SQL Server provider options.</param>
        public HeadlessPermissionsSetupBuilder UseSqlServer(Action<SqlServerPermissionsOptions> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new SqlServerPermissionsOptionsExtension(configure));

            return setup;
        }

        /// <summary>
        /// Configures the permissions system to use SQL Server for raw-DDL storage, applying
        /// <paramref name="configure"/> to <see cref="SqlServerPermissionsOptions"/> with access to
        /// resolved services.
        /// </summary>
        /// <param name="configure">
        /// Delegate that configures the SQL Server provider options with access to <see cref="IServiceProvider"/>.
        /// </param>
        public HeadlessPermissionsSetupBuilder UseSqlServer(
            Action<SqlServerPermissionsOptions, IServiceProvider> configure
        )
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new SqlServerPermissionsOptionsExtension(configure));

            return setup;
        }
    }

    private sealed class SqlServerPermissionsOptionsExtension : IPermissionsStorageOptionsExtension
    {
        private readonly IConfiguration? _configuration;
        private readonly Action<SqlServerPermissionsOptions>? _configure;
        private readonly Action<SqlServerPermissionsOptions, IServiceProvider>? _configureWithServices;
        private readonly string? _sectionPath;

        public SqlServerPermissionsOptionsExtension(IConfiguration configuration)
        {
            _configuration = configuration;
        }

        public SqlServerPermissionsOptionsExtension(Action<SqlServerPermissionsOptions> configure)
        {
            _configure = configure;
        }

        public SqlServerPermissionsOptionsExtension(
            Action<SqlServerPermissionsOptions, IServiceProvider> configure,
            string? sectionPath = null
        )
        {
            _configureWithServices = configure;
            _sectionPath = sectionPath;
        }

        public void AddServices(IServiceCollection services)
        {
            if (_configuration is not null)
            {
                services.Configure<SqlServerPermissionsOptions, SqlServerPermissionsOptionsValidator>(_configuration);
            }
            else if (_configure is not null)
            {
                services.Configure<SqlServerPermissionsOptions, SqlServerPermissionsOptionsValidator>(_configure);
            }
            else
            {
                services.Configure<SqlServerPermissionsOptions, SqlServerPermissionsOptionsValidator>(
                    _configureWithServices
                );

                if (_sectionPath is not null)
                {
                    var sectionPath = _sectionPath;
                    services.TrackOptionsConfigurationSection<SqlServerPermissionsOptions>(sectionPath);
                    services.AddSingleton<IOptionsChangeTokenSource<SqlServerPermissionsOptions>>(sp =>
                        sp.GetService<IConfiguration>() is { } configuration
                            ? new ConfigurationChangeTokenSource<SqlServerPermissionsOptions>(
                                Options.DefaultName,
                                configuration.GetSection(sectionPath)
                            )
                            : new NullChangeTokenSource()
                    );
                }
            }

            RelationalPermissionsStorage.AddServices<SqlServerPermissionsOptions>(
                services,
                SqlServerDialect.Instance,
                StorageProvider.SqlServer,
                SqlServerPermissionsSchemaContribution.Create
            );
        }
    }

    private sealed class NullChangeTokenSource : IOptionsChangeTokenSource<SqlServerPermissionsOptions>, IChangeToken
    {
        public string Name => Options.DefaultName;

        public bool HasChanged => false;

        public bool ActiveChangeCallbacks => false;

        public IChangeToken GetChangeToken() => this;

        public IDisposable RegisterChangeCallback(Action<object?> callback, object? state) => EmptyDisposable.Instance;

        private sealed class EmptyDisposable : IDisposable
        {
            public static readonly EmptyDisposable Instance = new();

            public void Dispose() { }
        }
    }
}
