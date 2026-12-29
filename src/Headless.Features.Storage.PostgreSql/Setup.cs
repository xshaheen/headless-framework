// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Features.PostgreSql;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Headless.Features;

/// <summary>Extension methods that register the PostgreSQL features storage provider.</summary>
public static class SetupFeaturesPostgreSql
{
    extension(HeadlessFeaturesSetupBuilder setup)
    {
        /// <summary>
        /// Configures PostgreSQL storage by binding <see cref="PostgreSqlFeaturesOptions"/> from the canonical
        /// <see cref="PostgreSqlFeaturesOptions.SectionPath"/> (<c>Headless:Features:Storage:PostgreSql</c>) section
        /// when present, and falling back to the connection registered by <c>AddPostgreSqlSql</c> when no connection
        /// string is configured there.
        /// </summary>
        /// <returns>The setup builder for chaining.</returns>
        /// <remarks>
        /// Options resolution throws <see cref="InvalidOperationException"/> when no configuration section is present
        /// and <c>AddPostgreSqlSql</c> was not called or registered another provider's connection.
        /// </remarks>
        public HeadlessFeaturesSetupBuilder UsePostgreSql()
        {
            setup.RegisterExtension(
                new PostgreSqlFeaturesOptionsExtension(
                    static (options, services) =>
                    {
                        var section = services
                            .GetService<IConfiguration>()
                            ?.GetSection(PostgreSqlFeaturesOptions.SectionPath);
                        var hasSection = section is not null && section.Exists();
                        if (hasSection)
                        {
                            section!.Bind(options);
                        }

                        var hasConnectionStringKey =
                            section?.GetSection(nameof(PostgreSqlFeaturesOptions.ConnectionString)).Value is not null;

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
                    PostgreSqlFeaturesOptions.SectionPath
                )
            );

            return setup;
        }

        /// <summary>Registers the PostgreSQL features storage provider using <paramref name="connectionString"/>.</summary>
        /// <param name="connectionString">PostgreSQL connection string.</param>
        /// <returns>The same <see cref="HeadlessFeaturesSetupBuilder"/> instance to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="connectionString"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="connectionString"/> is empty or white space.</exception>
        public HeadlessFeaturesSetupBuilder UsePostgreSql(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);

            return setup.UsePostgreSql(options => options.ConnectionString = connectionString);
        }

        /// <summary>Registers the PostgreSQL features storage provider, binding options from <paramref name="configuration"/>.</summary>
        /// <param name="configuration">Configuration section to bind to <see cref="PostgreSqlFeaturesOptions"/>.</param>
        /// <returns>The same <see cref="HeadlessFeaturesSetupBuilder"/> instance to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
        public HeadlessFeaturesSetupBuilder UsePostgreSql(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterExtension(new PostgreSqlFeaturesOptionsExtension(configuration));

            return setup;
        }

        /// <summary>Registers the PostgreSQL features storage provider using a configuration delegate.</summary>
        /// <param name="configure">Delegate that configures <see cref="PostgreSqlFeaturesOptions"/>.</param>
        /// <returns>The same <see cref="HeadlessFeaturesSetupBuilder"/> instance to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessFeaturesSetupBuilder UsePostgreSql(Action<PostgreSqlFeaturesOptions> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new PostgreSqlFeaturesOptionsExtension(configure));

            return setup;
        }

        /// <summary>Registers the PostgreSQL features storage provider using a configuration delegate with access to the <see cref="IServiceProvider"/>.</summary>
        /// <param name="configure">Delegate that configures <see cref="PostgreSqlFeaturesOptions"/> with service resolution.</param>
        /// <returns>The same <see cref="HeadlessFeaturesSetupBuilder"/> instance to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessFeaturesSetupBuilder UsePostgreSql(Action<PostgreSqlFeaturesOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new PostgreSqlFeaturesOptionsExtension(configure));

            return setup;
        }
    }

    /// <summary>Wires the PostgreSQL provider services into the DI container when applied to the features setup builder.</summary>
    private sealed class PostgreSqlFeaturesOptionsExtension : IFeaturesStorageOptionsExtension
    {
        private readonly IConfiguration? _configuration;
        private readonly Action<PostgreSqlFeaturesOptions>? _configure;
        private readonly Action<PostgreSqlFeaturesOptions, IServiceProvider>? _configureWithServices;
        private readonly string? _sectionPath;

        public PostgreSqlFeaturesOptionsExtension(IConfiguration configuration)
        {
            _configuration = configuration;
        }

        public PostgreSqlFeaturesOptionsExtension(Action<PostgreSqlFeaturesOptions> configure)
        {
            _configure = configure;
        }

        public PostgreSqlFeaturesOptionsExtension(
            Action<PostgreSqlFeaturesOptions, IServiceProvider> configure,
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
                services.Configure<PostgreSqlFeaturesOptions, PostgreSqlFeaturesOptionsValidator>(_configuration);
            }
            else if (_configure is not null)
            {
                services.Configure<PostgreSqlFeaturesOptions, PostgreSqlFeaturesOptionsValidator>(_configure);
            }
            else
            {
                services.Configure<PostgreSqlFeaturesOptions, PostgreSqlFeaturesOptionsValidator>(
                    _configureWithServices
                );

                if (_sectionPath is not null)
                {
                    var sectionPath = _sectionPath;
                    services.TrackOptionsConfigurationSection<PostgreSqlFeaturesOptions>(sectionPath);
                    services.AddSingleton<IOptionsChangeTokenSource<PostgreSqlFeaturesOptions>>(sp =>
                        sp.GetService<IConfiguration>() is { } configuration
                            ? new ConfigurationChangeTokenSource<PostgreSqlFeaturesOptions>(
                                Options.DefaultName,
                                configuration.GetSection(sectionPath)
                            )
                            : new NullChangeTokenSource()
                    );
                }
            }

            RelationalFeaturesStorage.AddServices<PostgreSqlFeaturesOptions>(
                services,
                PostgreSqlDialect.Instance,
                StorageProvider.PostgreSql,
                PostgreSqlFeaturesSchemaContribution.Create
            );
        }
    }

    private sealed class NullChangeTokenSource : IOptionsChangeTokenSource<PostgreSqlFeaturesOptions>, IChangeToken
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
