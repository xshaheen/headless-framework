// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Settings.PostgreSql;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Headless.Settings;

/// <summary>Extension members that configure the PostgreSQL storage backend for the Headless settings feature.</summary>
public static class SetupSettingsPostgreSql
{
    extension(HeadlessSettingsSetupBuilder setup)
    {
        /// <summary>
        /// Configures PostgreSQL storage by binding <see cref="PostgreSqlSettingsOptions"/> from the canonical
        /// <see cref="PostgreSqlSettingsOptions.SectionPath"/> (<c>Headless:Settings:Storage:PostgreSql</c>) section
        /// when present, and falling back to the connection registered by <c>AddPostgreSqlSql</c> when no connection
        /// string is configured there.
        /// </summary>
        /// <returns>The setup builder for chaining.</returns>
        /// <remarks>
        /// Options resolution throws <see cref="InvalidOperationException"/> when no configuration section is present
        /// and <c>AddPostgreSqlSql</c> was not called or registered another provider's connection.
        /// </remarks>
        public HeadlessSettingsSetupBuilder UsePostgreSql()
        {
            setup.RegisterExtension(
                new PostgreSqlSettingsOptionsExtension(
                    static (options, services) =>
                    {
                        var section = services
                            .GetService<IConfiguration>()
                            ?.GetSection(PostgreSqlSettingsOptions.SectionPath);
                        var hasSection = section is not null && section.Exists();
                        if (hasSection)
                        {
                            section!.Bind(options);
                        }

                        var hasConnectionStringKey =
                            section?.GetSection(nameof(PostgreSqlSettingsOptions.ConnectionString)).Value is not null;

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
                    PostgreSqlSettingsOptions.SectionPath
                )
            );

            return setup;
        }

        /// <summary>Configures the settings feature to use PostgreSQL, setting the connection string directly.</summary>
        /// <param name="connectionString">PostgreSQL connection string. Must not be <see langword="null"/>, empty, or white space.</param>
        /// <returns>The same <see cref="HeadlessSettingsSetupBuilder"/> instance to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="connectionString"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="connectionString"/> is empty or white space.</exception>
        public HeadlessSettingsSetupBuilder UsePostgreSql(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);

            return setup.UsePostgreSql(options => options.ConnectionString = connectionString);
        }

        /// <summary>Configures the settings feature to use PostgreSQL, binding options from <paramref name="configuration"/>.</summary>
        /// <param name="configuration">Configuration section to bind to <see cref="PostgreSqlSettingsOptions"/>. Must not be <see langword="null"/>.</param>
        /// <returns>The same <see cref="HeadlessSettingsSetupBuilder"/> instance to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
        public HeadlessSettingsSetupBuilder UsePostgreSql(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterExtension(new PostgreSqlSettingsOptionsExtension(configuration));

            return setup;
        }

        /// <summary>Configures the settings feature to use PostgreSQL, applying <paramref name="configure"/> to the provider options.</summary>
        /// <param name="configure">Delegate used to configure <see cref="PostgreSqlSettingsOptions"/>. Must not be <see langword="null"/>.</param>
        /// <returns>The same <see cref="HeadlessSettingsSetupBuilder"/> instance to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessSettingsSetupBuilder UsePostgreSql(Action<PostgreSqlSettingsOptions> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new PostgreSqlSettingsOptionsExtension(configure));

            return setup;
        }

        /// <summary>Configures the settings feature to use PostgreSQL, applying <paramref name="configure"/> to the provider options with access to the <see cref="IServiceProvider"/>.</summary>
        /// <param name="configure">Delegate used to configure <see cref="PostgreSqlSettingsOptions"/> with service resolution. Must not be <see langword="null"/>.</param>
        /// <returns>The same <see cref="HeadlessSettingsSetupBuilder"/> instance to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessSettingsSetupBuilder UsePostgreSql(Action<PostgreSqlSettingsOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new PostgreSqlSettingsOptionsExtension(configure));

            return setup;
        }
    }

    /// <summary>Wires the PostgreSQL provider services into the DI container when applied to the settings setup builder.</summary>
    private sealed class PostgreSqlSettingsOptionsExtension : ISettingsStorageOptionsExtension
    {
        private readonly IConfiguration? _configuration;
        private readonly Action<PostgreSqlSettingsOptions>? _configure;
        private readonly Action<PostgreSqlSettingsOptions, IServiceProvider>? _configureWithServices;
        private readonly string? _sectionPath;

        public PostgreSqlSettingsOptionsExtension(IConfiguration configuration)
        {
            _configuration = configuration;
        }

        public PostgreSqlSettingsOptionsExtension(Action<PostgreSqlSettingsOptions> configure)
        {
            _configure = configure;
        }

        public PostgreSqlSettingsOptionsExtension(
            Action<PostgreSqlSettingsOptions, IServiceProvider> configure,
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
                services.Configure<PostgreSqlSettingsOptions, PostgreSqlSettingsOptionsValidator>(_configuration);
            }
            else if (_configure is not null)
            {
                services.Configure<PostgreSqlSettingsOptions, PostgreSqlSettingsOptionsValidator>(_configure);
            }
            else
            {
                services.Configure<PostgreSqlSettingsOptions, PostgreSqlSettingsOptionsValidator>(
                    _configureWithServices
                );

                if (_sectionPath is not null)
                {
                    var sectionPath = _sectionPath;
                    services.TrackOptionsConfigurationSection<PostgreSqlSettingsOptions>(sectionPath);
                    services.AddSingleton<IOptionsChangeTokenSource<PostgreSqlSettingsOptions>>(sp =>
                        sp.GetService<IConfiguration>() is { } configuration
                            ? new ConfigurationChangeTokenSource<PostgreSqlSettingsOptions>(
                                Options.DefaultName,
                                configuration.GetSection(sectionPath)
                            )
                            : new NullChangeTokenSource()
                    );
                }
            }

            RelationalSettingsStorage.AddServices<PostgreSqlSettingsOptions>(
                services,
                PostgreSqlDialect.Instance,
                StorageProvider.PostgreSql,
                PostgreSqlSettingsSchemaContribution.Create
            );
        }
    }

    private sealed class NullChangeTokenSource : IOptionsChangeTokenSource<PostgreSqlSettingsOptions>, IChangeToken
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
