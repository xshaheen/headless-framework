// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Features.SqlServer;
using Headless.Sql;
using Headless.Sql.SqlServer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Headless.Features;

/// <summary>Extension methods that register the SQL Server features storage provider.</summary>
[PublicAPI]
public static class SetupFeaturesSqlServer
{
    extension(HeadlessFeaturesSetupBuilder setup)
    {
        /// <summary>
        /// Configures SQL Server storage by binding <see cref="SqlServerFeaturesOptions"/> from the canonical
        /// <see cref="SqlServerFeaturesOptions.SectionPath"/> (<c>Headless:Features:Storage:SqlServer</c>) section
        /// when present, and falling back to the connection registered by <c>AddSqlServerSql</c> when no connection
        /// string is configured there.
        /// </summary>
        /// <returns>The setup builder for chaining.</returns>
        /// <remarks>
        /// Options resolution throws <see cref="InvalidOperationException"/> when no configuration section is present
        /// and <c>AddSqlServerSql</c> was not called or registered another provider's connection.
        /// </remarks>
        public HeadlessFeaturesSetupBuilder UseSqlServer()
        {
            setup.RegisterExtension(
                new SqlServerFeaturesOptionsExtension(
                    static (options, services) =>
                    {
                        var section = services
                            .GetService<IConfiguration>()
                            ?.GetSection(SqlServerFeaturesOptions.SectionPath);
                        var hasSection = section is not null && section.Exists();
                        if (hasSection)
                        {
                            section!.Bind(options);
                        }

                        var hasConnectionStringKey =
                            section?.GetSection(nameof(SqlServerFeaturesOptions.ConnectionString)).Value is not null;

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
                    SqlServerFeaturesOptions.SectionPath
                )
            );

            return setup;
        }

        /// <summary>Registers the SQL Server features storage provider using <paramref name="connectionString"/>.</summary>
        /// <param name="connectionString">SQL Server connection string.</param>
        /// <returns>The same <see cref="HeadlessFeaturesSetupBuilder"/> instance to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="connectionString"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="connectionString"/> is empty or white space.</exception>
        public HeadlessFeaturesSetupBuilder UseSqlServer(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);

            return setup.UseSqlServer(options => options.ConnectionString = connectionString);
        }

        /// <summary>Registers the SQL Server features storage provider, binding options from <paramref name="configuration"/>.</summary>
        /// <param name="configuration">Configuration section to bind to <see cref="SqlServerFeaturesOptions"/>.</param>
        /// <returns>The same <see cref="HeadlessFeaturesSetupBuilder"/> instance to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
        public HeadlessFeaturesSetupBuilder UseSqlServer(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterExtension(new SqlServerFeaturesOptionsExtension(configuration));

            return setup;
        }

        /// <summary>Registers the SQL Server features storage provider using a configuration delegate.</summary>
        /// <param name="configure">Delegate that configures <see cref="SqlServerFeaturesOptions"/>.</param>
        /// <returns>The same <see cref="HeadlessFeaturesSetupBuilder"/> instance to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessFeaturesSetupBuilder UseSqlServer(Action<SqlServerFeaturesOptions> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new SqlServerFeaturesOptionsExtension(configure));

            return setup;
        }

        /// <summary>Registers the SQL Server features storage provider using a configuration delegate with access to the <see cref="IServiceProvider"/>.</summary>
        /// <param name="configure">Delegate that configures <see cref="SqlServerFeaturesOptions"/> with service resolution.</param>
        /// <returns>The same <see cref="HeadlessFeaturesSetupBuilder"/> instance to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessFeaturesSetupBuilder UseSqlServer(Action<SqlServerFeaturesOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new SqlServerFeaturesOptionsExtension(configure));

            return setup;
        }
    }

    /// <summary>Wires the SQL Server provider services into the DI container when applied to the features setup builder.</summary>
    private sealed class SqlServerFeaturesOptionsExtension : IFeaturesStorageOptionsExtension
    {
        private readonly IConfiguration? _configuration;
        private readonly Action<SqlServerFeaturesOptions>? _configure;
        private readonly Action<SqlServerFeaturesOptions, IServiceProvider>? _configureWithServices;
        private readonly string? _sectionPath;

        public SqlServerFeaturesOptionsExtension(IConfiguration configuration)
        {
            _configuration = configuration;
        }

        public SqlServerFeaturesOptionsExtension(Action<SqlServerFeaturesOptions> configure)
        {
            _configure = configure;
        }

        public SqlServerFeaturesOptionsExtension(
            Action<SqlServerFeaturesOptions, IServiceProvider> configure,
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
                services.Configure<SqlServerFeaturesOptions, SqlServerFeaturesOptionsValidator>(_configuration);
            }
            else if (_configure is not null)
            {
                services.Configure<SqlServerFeaturesOptions, SqlServerFeaturesOptionsValidator>(_configure);
            }
            else
            {
                services.Configure<SqlServerFeaturesOptions, SqlServerFeaturesOptionsValidator>(_configureWithServices);

                if (_sectionPath is not null)
                {
                    var sectionPath = _sectionPath;
                    services.TrackOptionsConfigurationSection<SqlServerFeaturesOptions>(sectionPath);
                    services.AddSingleton<IOptionsChangeTokenSource<SqlServerFeaturesOptions>>(sp =>
                        sp.GetService<IConfiguration>() is { } configuration
                            ? new ConfigurationChangeTokenSource<SqlServerFeaturesOptions>(
                                Options.DefaultName,
                                configuration.GetSection(sectionPath)
                            )
                            : new NullChangeTokenSource()
                    );
                }
            }

            RelationalFeaturesStorage.AddServices<SqlServerFeaturesOptions>(
                services,
                SqlServerDialect.Instance,
                StorageProvider.SqlServer,
                SqlServerFeaturesSchemaContribution.Create
            );
        }
    }

    private sealed class NullChangeTokenSource : IOptionsChangeTokenSource<SqlServerFeaturesOptions>, IChangeToken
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
