// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Features.Sqlite;
using Headless.Sql;
using Headless.Sql.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Headless.Features;

/// <summary>Extension methods that register the SQLite features storage provider.</summary>
public static class SetupFeaturesSqlite
{
    extension(HeadlessFeaturesSetupBuilder setup)
    {
        /// <summary>
        /// Configures SQLite storage by binding <see cref="SqliteFeaturesOptions"/> from the canonical
        /// <see cref="SqliteFeaturesOptions.SectionPath"/> (<c>Headless:Features:Storage:Sqlite</c>) section
        /// when present, and falling back to the connection registered by <c>AddSqliteSql</c> when no connection
        /// string is configured there.
        /// </summary>
        /// <returns>The setup builder for chaining.</returns>
        /// <remarks>
        /// Options resolution throws <see cref="InvalidOperationException"/> when no configuration section is present
        /// and <c>AddSqliteSql</c> was not called or registered another provider's connection.
        /// </remarks>
        public HeadlessFeaturesSetupBuilder UseSqlite()
        {
            setup.RegisterExtension(
                new SqliteFeaturesOptionsExtension(
                    static (options, services) =>
                        services.BindSectionOrSharedSqliteConnection(
                            options,
                            SqliteFeaturesOptions.SectionPath,
                            static o => !string.IsNullOrWhiteSpace(o.ConnectionString),
                            static (o, connectionString) => o.ConnectionString = connectionString
                        ),
                    SqliteFeaturesOptions.SectionPath
                )
            );

            return setup;
        }

        /// <summary>Registers the SQLite features storage provider using <paramref name="connectionString"/>.</summary>
        /// <param name="connectionString">SQLite connection string.</param>
        /// <returns>The same <see cref="HeadlessFeaturesSetupBuilder"/> instance to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="connectionString"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="connectionString"/> is empty or white space.</exception>
        public HeadlessFeaturesSetupBuilder UseSqlite(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);

            return setup.UseSqlite(options => options.ConnectionString = connectionString);
        }

        /// <summary>Registers the SQLite features storage provider, binding options from <paramref name="configuration"/>.</summary>
        /// <param name="configuration">Configuration section to bind to <see cref="SqliteFeaturesOptions"/>.</param>
        /// <returns>The same <see cref="HeadlessFeaturesSetupBuilder"/> instance to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
        public HeadlessFeaturesSetupBuilder UseSqlite(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterExtension(new SqliteFeaturesOptionsExtension(configuration));

            return setup;
        }

        /// <summary>Registers the SQLite features storage provider using a configuration delegate.</summary>
        /// <param name="configure">Delegate that configures <see cref="SqliteFeaturesOptions"/>.</param>
        /// <returns>The same <see cref="HeadlessFeaturesSetupBuilder"/> instance to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessFeaturesSetupBuilder UseSqlite(Action<SqliteFeaturesOptions> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new SqliteFeaturesOptionsExtension(configure));

            return setup;
        }

        /// <summary>Registers the SQLite features storage provider using a configuration delegate with access to the <see cref="IServiceProvider"/>.</summary>
        /// <param name="configure">Delegate that configures <see cref="SqliteFeaturesOptions"/> with service resolution.</param>
        /// <returns>The same <see cref="HeadlessFeaturesSetupBuilder"/> instance to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessFeaturesSetupBuilder UseSqlite(Action<SqliteFeaturesOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new SqliteFeaturesOptionsExtension(configure));

            return setup;
        }
    }

    private sealed class SqliteFeaturesOptionsExtension : IFeaturesStorageOptionsExtension
    {
        private readonly IConfiguration? _configuration;
        private readonly Action<SqliteFeaturesOptions>? _configure;
        private readonly Action<SqliteFeaturesOptions, IServiceProvider>? _configureWithServices;
        private readonly string? _sectionPath;

        public SqliteFeaturesOptionsExtension(IConfiguration configuration)
        {
            _configuration = configuration;
        }

        public SqliteFeaturesOptionsExtension(Action<SqliteFeaturesOptions> configure)
        {
            _configure = configure;
        }

        public SqliteFeaturesOptionsExtension(
            Action<SqliteFeaturesOptions, IServiceProvider> configure,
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
                services.Configure<SqliteFeaturesOptions, SqliteFeaturesOptionsValidator>(_configuration);
            }
            else if (_configure is not null)
            {
                services.Configure<SqliteFeaturesOptions, SqliteFeaturesOptionsValidator>(_configure);
            }
            else
            {
                services.Configure<SqliteFeaturesOptions, SqliteFeaturesOptionsValidator>(_configureWithServices);

                if (_sectionPath is not null)
                {
                    var sectionPath = _sectionPath;
                    services.TrackOptionsConfigurationSection<SqliteFeaturesOptions>(sectionPath);
                    services.AddSingleton<IOptionsChangeTokenSource<SqliteFeaturesOptions>>(sp =>
                        sp.GetService<IConfiguration>() is { } configuration
                            ? new ConfigurationChangeTokenSource<SqliteFeaturesOptions>(
                                Options.DefaultName,
                                configuration.GetSection(sectionPath)
                            )
                            : new NullChangeTokenSource()
                    );
                }
            }

            // SQLite accepts any quoted name and uses the snake_case convention PostgreSQL does.
            RelationalFeaturesStorage.AddServices<SqliteFeaturesOptions>(
                services,
                SqliteDialect.Instance,
                StorageProvider.PostgreSql,
                SqliteFeaturesSchemaContribution.Create
            );
        }
    }

    private sealed class NullChangeTokenSource : IOptionsChangeTokenSource<SqliteFeaturesOptions>, IChangeToken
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
