// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Settings.Sqlite;
using Headless.Sql;
using Headless.Sql.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Headless.Settings;

/// <summary>Extension members that configure the SQLite storage backend for the Headless settings feature.</summary>
public static class SetupSettingsSqlite
{
    extension(HeadlessSettingsSetupBuilder setup)
    {
        /// <summary>
        /// Configures SQLite storage by binding <see cref="SqliteSettingsOptions"/> from the canonical
        /// <see cref="SqliteSettingsOptions.SectionPath"/> (<c>Headless:Settings:Storage:Sqlite</c>) section
        /// when present, and falling back to the connection registered by <c>AddSqliteSql</c> when no connection
        /// string is configured there.
        /// </summary>
        /// <returns>The setup builder for chaining.</returns>
        /// <remarks>
        /// Options resolution throws <see cref="InvalidOperationException"/> when no configuration section is present
        /// and <c>AddSqliteSql</c> was not called or registered another provider's connection.
        /// </remarks>
        public HeadlessSettingsSetupBuilder UseSqlite()
        {
            setup.RegisterExtension(
                new SqliteSettingsOptionsExtension(
                    static (options, services) =>
                        services.BindSectionOrSharedSqliteConnection(
                            options,
                            SqliteSettingsOptions.SectionPath,
                            static o => !string.IsNullOrWhiteSpace(o.ConnectionString),
                            static (o, connectionString) => o.ConnectionString = connectionString
                        ),
                    SqliteSettingsOptions.SectionPath
                )
            );

            return setup;
        }

        /// <summary>Configures the settings feature to use SQLite, setting the connection string directly.</summary>
        /// <param name="connectionString">SQLite connection string. Must not be <see langword="null"/>, empty, or white space.</param>
        /// <returns>The same <see cref="HeadlessSettingsSetupBuilder"/> instance to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="connectionString"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="connectionString"/> is empty or white space.</exception>
        public HeadlessSettingsSetupBuilder UseSqlite(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);

            return setup.UseSqlite(options => options.ConnectionString = connectionString);
        }

        /// <summary>Configures the settings feature to use SQLite, binding options from <paramref name="configuration"/>.</summary>
        /// <param name="configuration">Configuration section to bind to <see cref="SqliteSettingsOptions"/>. Must not be <see langword="null"/>.</param>
        /// <returns>The same <see cref="HeadlessSettingsSetupBuilder"/> instance to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
        public HeadlessSettingsSetupBuilder UseSqlite(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterExtension(new SqliteSettingsOptionsExtension(configuration));

            return setup;
        }

        /// <summary>Configures the settings feature to use SQLite, applying <paramref name="configure"/> to the provider options.</summary>
        /// <param name="configure">Delegate used to configure <see cref="SqliteSettingsOptions"/>. Must not be <see langword="null"/>.</param>
        /// <returns>The same <see cref="HeadlessSettingsSetupBuilder"/> instance to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessSettingsSetupBuilder UseSqlite(Action<SqliteSettingsOptions> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new SqliteSettingsOptionsExtension(configure));

            return setup;
        }

        /// <summary>Configures the settings feature to use SQLite, applying <paramref name="configure"/> to the provider options with access to the <see cref="IServiceProvider"/>.</summary>
        /// <param name="configure">Delegate used to configure <see cref="SqliteSettingsOptions"/> with service resolution. Must not be <see langword="null"/>.</param>
        /// <returns>The same <see cref="HeadlessSettingsSetupBuilder"/> instance to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessSettingsSetupBuilder UseSqlite(Action<SqliteSettingsOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new SqliteSettingsOptionsExtension(configure));

            return setup;
        }
    }

    private sealed class SqliteSettingsOptionsExtension : ISettingsStorageOptionsExtension
    {
        private readonly IConfiguration? _configuration;
        private readonly Action<SqliteSettingsOptions>? _configure;
        private readonly Action<SqliteSettingsOptions, IServiceProvider>? _configureWithServices;
        private readonly string? _sectionPath;

        public SqliteSettingsOptionsExtension(IConfiguration configuration)
        {
            _configuration = configuration;
        }

        public SqliteSettingsOptionsExtension(Action<SqliteSettingsOptions> configure)
        {
            _configure = configure;
        }

        public SqliteSettingsOptionsExtension(
            Action<SqliteSettingsOptions, IServiceProvider> configure,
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
                services.Configure<SqliteSettingsOptions, SqliteSettingsOptionsValidator>(_configuration);
            }
            else if (_configure is not null)
            {
                services.Configure<SqliteSettingsOptions, SqliteSettingsOptionsValidator>(_configure);
            }
            else
            {
                services.Configure<SqliteSettingsOptions, SqliteSettingsOptionsValidator>(_configureWithServices);

                if (_sectionPath is not null)
                {
                    var sectionPath = _sectionPath;
                    services.TrackOptionsConfigurationSection<SqliteSettingsOptions>(sectionPath);
                    services.AddSingleton<IOptionsChangeTokenSource<SqliteSettingsOptions>>(sp =>
                        sp.GetService<IConfiguration>() is { } configuration
                            ? new ConfigurationChangeTokenSource<SqliteSettingsOptions>(
                                Options.DefaultName,
                                configuration.GetSection(sectionPath)
                            )
                            : new NullChangeTokenSource()
                    );
                }
            }

            // SQLite accepts any quoted name and uses the snake_case convention PostgreSQL does.
            RelationalSettingsStorage.AddServices<SqliteSettingsOptions>(
                services,
                SqliteDialect.Instance,
                StorageProvider.PostgreSql,
                SqliteSettingsSchemaContribution.Create
            );
        }
    }

    private sealed class NullChangeTokenSource : IOptionsChangeTokenSource<SqliteSettingsOptions>, IChangeToken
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
