// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Settings.SqlServer;
using Headless.Sql;
using Headless.Sql.SqlServer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Headless.Settings;

/// <summary>Extension members that configure the SQL Server storage backend for the Headless settings feature.</summary>
[PublicAPI]
public static class SetupSettingsSqlServer
{
    extension(HeadlessSettingsSetupBuilder setup)
    {
        /// <summary>
        /// Configures SQL Server storage by binding <see cref="SqlServerSettingsOptions"/> from the canonical
        /// <see cref="SqlServerSettingsOptions.SectionPath"/> (<c>Headless:Settings:Storage:SqlServer</c>) section
        /// when present, and falling back to the connection registered by <c>AddSqlServerSql</c> when no connection
        /// string is configured there.
        /// </summary>
        /// <returns>The setup builder for chaining.</returns>
        /// <remarks>
        /// Options resolution throws <see cref="InvalidOperationException"/> when no configuration section is present
        /// and <c>AddSqlServerSql</c> was not called or registered another provider's connection.
        /// </remarks>
        public HeadlessSettingsSetupBuilder UseSqlServer()
        {
            setup.RegisterExtension(
                new SqlServerSettingsOptionsExtension(
                    static (options, services) =>
                    {
                        var section = services
                            .GetService<IConfiguration>()
                            ?.GetSection(SqlServerSettingsOptions.SectionPath);
                        var hasSection = section is not null && section.Exists();
                        if (hasSection)
                        {
                            section!.Bind(options);
                        }

                        var hasConnectionStringKey =
                            section?.GetSection(nameof(SqlServerSettingsOptions.ConnectionString)).Value is not null;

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
                    SqlServerSettingsOptions.SectionPath
                )
            );

            return setup;
        }

        /// <summary>Configures the settings feature to use SQL Server, setting the connection string directly.</summary>
        /// <param name="connectionString">SQL Server connection string. Must not be <see langword="null"/>, empty, or white space.</param>
        /// <returns>The same <see cref="HeadlessSettingsSetupBuilder"/> instance to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="connectionString"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="connectionString"/> is empty or white space.</exception>
        public HeadlessSettingsSetupBuilder UseSqlServer(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);

            return setup.UseSqlServer(options => options.ConnectionString = connectionString);
        }

        /// <summary>Configures the settings feature to use SQL Server, binding options from <paramref name="configuration"/>.</summary>
        /// <param name="configuration">Configuration section to bind to <see cref="SqlServerSettingsOptions"/>. Must not be <see langword="null"/>.</param>
        /// <returns>The same <see cref="HeadlessSettingsSetupBuilder"/> instance to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
        public HeadlessSettingsSetupBuilder UseSqlServer(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterExtension(new SqlServerSettingsOptionsExtension(configuration));

            return setup;
        }

        /// <summary>Configures the settings feature to use SQL Server, applying <paramref name="configure"/> to the provider options.</summary>
        /// <param name="configure">Delegate used to configure <see cref="SqlServerSettingsOptions"/>. Must not be <see langword="null"/>.</param>
        /// <returns>The same <see cref="HeadlessSettingsSetupBuilder"/> instance to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessSettingsSetupBuilder UseSqlServer(Action<SqlServerSettingsOptions> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new SqlServerSettingsOptionsExtension(configure));

            return setup;
        }

        /// <summary>Configures the settings feature to use SQL Server, applying <paramref name="configure"/> to the provider options with access to the <see cref="IServiceProvider"/>.</summary>
        /// <param name="configure">Delegate used to configure <see cref="SqlServerSettingsOptions"/> with service resolution. Must not be <see langword="null"/>.</param>
        /// <returns>The same <see cref="HeadlessSettingsSetupBuilder"/> instance to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessSettingsSetupBuilder UseSqlServer(Action<SqlServerSettingsOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new SqlServerSettingsOptionsExtension(configure));

            return setup;
        }
    }

    /// <summary>Wires the SQL Server provider services into the DI container when applied to the settings setup builder.</summary>
    private sealed class SqlServerSettingsOptionsExtension : ISettingsStorageOptionsExtension
    {
        private readonly IConfiguration? _configuration;
        private readonly Action<SqlServerSettingsOptions>? _configure;
        private readonly Action<SqlServerSettingsOptions, IServiceProvider>? _configureWithServices;
        private readonly string? _sectionPath;

        public SqlServerSettingsOptionsExtension(IConfiguration configuration)
        {
            _configuration = configuration;
        }

        public SqlServerSettingsOptionsExtension(Action<SqlServerSettingsOptions> configure)
        {
            _configure = configure;
        }

        public SqlServerSettingsOptionsExtension(
            Action<SqlServerSettingsOptions, IServiceProvider> configure,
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
                services.Configure<SqlServerSettingsOptions, SqlServerSettingsOptionsValidator>(_configuration);
            }
            else if (_configure is not null)
            {
                services.Configure<SqlServerSettingsOptions, SqlServerSettingsOptionsValidator>(_configure);
            }
            else
            {
                services.Configure<SqlServerSettingsOptions, SqlServerSettingsOptionsValidator>(_configureWithServices);

                if (_sectionPath is not null)
                {
                    var sectionPath = _sectionPath;
                    services.TrackOptionsConfigurationSection<SqlServerSettingsOptions>(sectionPath);
                    services.AddSingleton<IOptionsChangeTokenSource<SqlServerSettingsOptions>>(sp =>
                        sp.GetService<IConfiguration>() is { } configuration
                            ? new ConfigurationChangeTokenSource<SqlServerSettingsOptions>(
                                Options.DefaultName,
                                configuration.GetSection(sectionPath)
                            )
                            : new NullChangeTokenSource()
                    );
                }
            }

            RelationalSettingsStorage.AddServices<SqlServerSettingsOptions>(
                services,
                SqlServerDialect.Instance,
                StorageProvider.SqlServer,
                SqlServerSettingsSchemaContribution.Create
            );
        }
    }

    private sealed class NullChangeTokenSource : IOptionsChangeTokenSource<SqlServerSettingsOptions>, IChangeToken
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
