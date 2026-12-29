// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Permissions.PostgreSql;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Headless.Permissions;

/// <summary>
/// Registers the PostgreSQL raw-DDL storage provider for Headless Permissions.
/// </summary>
public static class SetupPermissionsPostgreSql
{
    extension(HeadlessPermissionsSetupBuilder setup)
    {
        /// <summary>
        /// Configures PostgreSQL storage by binding <see cref="PostgreSqlPermissionsOptions"/> from the canonical
        /// <see cref="PostgreSqlPermissionsOptions.SectionPath"/> (<c>Headless:Permissions:Storage:PostgreSql</c>)
        /// section when present, and falling back to the connection registered by <c>AddPostgreSqlSql</c> when no
        /// connection string is configured there.
        /// </summary>
        /// <returns>The setup builder for chaining.</returns>
        /// <remarks>
        /// Options resolution throws <see cref="InvalidOperationException"/> when no configuration section is present
        /// and <c>AddPostgreSqlSql</c> was not called or registered another provider's connection.
        /// </remarks>
        public HeadlessPermissionsSetupBuilder UsePostgreSql()
        {
            setup.RegisterExtension(
                new PostgreSqlPermissionsOptionsExtension(
                    static (options, services) =>
                    {
                        var section = services
                            .GetService<IConfiguration>()
                            ?.GetSection(PostgreSqlPermissionsOptions.SectionPath);
                        var hasSection = section is not null && section.Exists();
                        if (hasSection)
                        {
                            section!.Bind(options);
                        }

                        var hasConnectionStringKey =
                            section?.GetSection(nameof(PostgreSqlPermissionsOptions.ConnectionString)).Value
                            is not null;

                        if (
                            options.DataSource is null
                            && !hasConnectionStringKey
                            && string.IsNullOrWhiteSpace(options.ConnectionString)
                        )
                        {
                            if (!hasSection || services.GetService<ISqlConnectionFactory>() is not null)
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
                        }
                    },
                    PostgreSqlPermissionsOptions.SectionPath
                )
            );

            return setup;
        }

        /// <summary>
        /// Configures the permissions system to use PostgreSQL for raw-DDL storage, setting the connection
        /// string directly.
        /// </summary>
        /// <param name="connectionString">The Npgsql connection string for the PostgreSQL database.</param>
        public HeadlessPermissionsSetupBuilder UsePostgreSql(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);

            return setup.UsePostgreSql(options => options.ConnectionString = connectionString);
        }

        /// <summary>
        /// Configures the permissions system to use PostgreSQL for raw-DDL storage, binding
        /// <see cref="PostgreSqlPermissionsOptions"/> from <paramref name="configuration"/>.
        /// </summary>
        /// <param name="configuration">
        /// The configuration section to bind into <see cref="PostgreSqlPermissionsOptions"/>.
        /// </param>
        public HeadlessPermissionsSetupBuilder UsePostgreSql(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterExtension(new PostgreSqlPermissionsOptionsExtension(configuration));

            return setup;
        }

        /// <summary>
        /// Configures the permissions system to use PostgreSQL for raw-DDL storage, applying
        /// <paramref name="configure"/> to <see cref="PostgreSqlPermissionsOptions"/>.
        /// </summary>
        /// <param name="configure">Delegate that configures the PostgreSQL provider options.</param>
        public HeadlessPermissionsSetupBuilder UsePostgreSql(Action<PostgreSqlPermissionsOptions> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new PostgreSqlPermissionsOptionsExtension(configure));

            return setup;
        }

        /// <summary>
        /// Configures the permissions system to use PostgreSQL for raw-DDL storage, applying
        /// <paramref name="configure"/> to <see cref="PostgreSqlPermissionsOptions"/> with access to
        /// resolved services.
        /// </summary>
        /// <param name="configure">
        /// Delegate that configures the PostgreSQL provider options with access to <see cref="IServiceProvider"/>.
        /// </param>
        public HeadlessPermissionsSetupBuilder UsePostgreSql(
            Action<PostgreSqlPermissionsOptions, IServiceProvider> configure
        )
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new PostgreSqlPermissionsOptionsExtension(configure));

            return setup;
        }
    }

    private sealed class PostgreSqlPermissionsOptionsExtension : IPermissionsStorageOptionsExtension
    {
        private readonly IConfiguration? _configuration;
        private readonly Action<PostgreSqlPermissionsOptions>? _configure;
        private readonly Action<PostgreSqlPermissionsOptions, IServiceProvider>? _configureWithServices;
        private readonly string? _sectionPath;

        public PostgreSqlPermissionsOptionsExtension(IConfiguration configuration)
        {
            _configuration = configuration;
        }

        public PostgreSqlPermissionsOptionsExtension(Action<PostgreSqlPermissionsOptions> configure)
        {
            _configure = configure;
        }

        public PostgreSqlPermissionsOptionsExtension(
            Action<PostgreSqlPermissionsOptions, IServiceProvider> configure,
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
                services.Configure<PostgreSqlPermissionsOptions, PostgreSqlPermissionsOptionsValidator>(_configuration);
            }
            else if (_configure is not null)
            {
                services.Configure<PostgreSqlPermissionsOptions, PostgreSqlPermissionsOptionsValidator>(_configure);
            }
            else
            {
                services.Configure<PostgreSqlPermissionsOptions, PostgreSqlPermissionsOptionsValidator>(
                    _configureWithServices
                );

                if (_sectionPath is not null)
                {
                    var sectionPath = _sectionPath;
                    services.TrackOptionsConfigurationSection<PostgreSqlPermissionsOptions>(sectionPath);
                    services.AddSingleton<IOptionsChangeTokenSource<PostgreSqlPermissionsOptions>>(sp =>
                        sp.GetService<IConfiguration>() is { } configuration
                            ? new ConfigurationChangeTokenSource<PostgreSqlPermissionsOptions>(
                                Options.DefaultName,
                                configuration.GetSection(sectionPath)
                            )
                            : new NullChangeTokenSource()
                    );
                }
            }

            RelationalPermissionsStorage.AddServices<PostgreSqlPermissionsOptions>(
                services,
                PostgreSqlDialect.Instance,
                StorageProvider.PostgreSql,
                PostgreSqlPermissionsSchemaContribution.Create
            );
        }
    }

    private sealed class NullChangeTokenSource : IOptionsChangeTokenSource<PostgreSqlPermissionsOptions>, IChangeToken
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
