// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Permissions.Sqlite;
using Headless.Sql;
using Headless.Sql.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Headless.Permissions;

/// <summary>Registers the SQLite storage provider for Headless Permissions.</summary>
public static class SetupPermissionsSqlite
{
    extension(HeadlessPermissionsSetupBuilder setup)
    {
        /// <summary>
        /// Configures SQLite storage by binding <see cref="SqlitePermissionsOptions"/> from the canonical
        /// <see cref="SqlitePermissionsOptions.SectionPath"/> (<c>Headless:Permissions:Storage:Sqlite</c>)
        /// section when present, and falling back to the connection registered by <c>AddSqliteSql</c> when no
        /// connection string is configured there.
        /// </summary>
        /// <returns>The setup builder for chaining.</returns>
        /// <remarks>
        /// Options resolution throws <see cref="InvalidOperationException"/> when no configuration section is present
        /// and <c>AddSqliteSql</c> was not called or registered another provider's connection.
        /// </remarks>
        public HeadlessPermissionsSetupBuilder UseSqlite()
        {
            setup.RegisterExtension(
                new SqlitePermissionsOptionsExtension(
                    static (options, services) =>
                        services.BindSectionOrSharedSqliteConnection(
                            options,
                            SqlitePermissionsOptions.SectionPath,
                            static o => !string.IsNullOrWhiteSpace(o.ConnectionString),
                            static (o, connectionString) => o.ConnectionString = connectionString
                        ),
                    SqlitePermissionsOptions.SectionPath
                )
            );

            return setup;
        }

        /// <summary>Configures the permissions system to use SQLite, setting the connection string directly.</summary>
        /// <param name="connectionString">The SQLite connection string.</param>
        public HeadlessPermissionsSetupBuilder UseSqlite(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);

            return setup.UseSqlite(options => options.ConnectionString = connectionString);
        }

        /// <summary>Configures the permissions system to use SQLite, binding <see cref="SqlitePermissionsOptions"/> from <paramref name="configuration"/>.</summary>
        /// <param name="configuration">The configuration section to bind into <see cref="SqlitePermissionsOptions"/>.</param>
        public HeadlessPermissionsSetupBuilder UseSqlite(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterExtension(new SqlitePermissionsOptionsExtension(configuration));

            return setup;
        }

        /// <summary>Configures the permissions system to use SQLite, applying <paramref name="configure"/> to <see cref="SqlitePermissionsOptions"/>.</summary>
        /// <param name="configure">Delegate that configures the SQLite provider options.</param>
        public HeadlessPermissionsSetupBuilder UseSqlite(Action<SqlitePermissionsOptions> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new SqlitePermissionsOptionsExtension(configure));

            return setup;
        }

        /// <summary>Configures the permissions system to use SQLite, applying <paramref name="configure"/> to <see cref="SqlitePermissionsOptions"/> with access to resolved services.</summary>
        /// <param name="configure">Delegate that configures the SQLite provider options with access to <see cref="IServiceProvider"/>.</param>
        public HeadlessPermissionsSetupBuilder UseSqlite(Action<SqlitePermissionsOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new SqlitePermissionsOptionsExtension(configure));

            return setup;
        }
    }

    private sealed class SqlitePermissionsOptionsExtension : IPermissionsStorageOptionsExtension
    {
        private readonly IConfiguration? _configuration;
        private readonly Action<SqlitePermissionsOptions>? _configure;
        private readonly Action<SqlitePermissionsOptions, IServiceProvider>? _configureWithServices;
        private readonly string? _sectionPath;

        public SqlitePermissionsOptionsExtension(IConfiguration configuration)
        {
            _configuration = configuration;
        }

        public SqlitePermissionsOptionsExtension(Action<SqlitePermissionsOptions> configure)
        {
            _configure = configure;
        }

        public SqlitePermissionsOptionsExtension(
            Action<SqlitePermissionsOptions, IServiceProvider> configure,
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
                services.Configure<SqlitePermissionsOptions, SqlitePermissionsOptionsValidator>(_configuration);
            }
            else if (_configure is not null)
            {
                services.Configure<SqlitePermissionsOptions, SqlitePermissionsOptionsValidator>(_configure);
            }
            else
            {
                services.Configure<SqlitePermissionsOptions, SqlitePermissionsOptionsValidator>(_configureWithServices);

                if (_sectionPath is not null)
                {
                    var sectionPath = _sectionPath;
                    services.TrackOptionsConfigurationSection<SqlitePermissionsOptions>(sectionPath);
                    services.AddSingleton<IOptionsChangeTokenSource<SqlitePermissionsOptions>>(sp =>
                        sp.GetService<IConfiguration>() is { } configuration
                            ? new ConfigurationChangeTokenSource<SqlitePermissionsOptions>(
                                Options.DefaultName,
                                configuration.GetSection(sectionPath)
                            )
                            : new NullChangeTokenSource()
                    );
                }
            }

            // SQLite accepts any quoted name and uses the snake_case convention PostgreSQL does.
            RelationalPermissionsStorage.AddServices<SqlitePermissionsOptions>(
                services,
                SqliteDialect.Instance,
                StorageProvider.PostgreSql,
                SqlitePermissionsSchemaContribution.Create
            );
        }
    }

    private sealed class NullChangeTokenSource : IOptionsChangeTokenSource<SqlitePermissionsOptions>, IChangeToken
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
