// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Hosting.Schema;
using Headless.Sequences.Sqlite;
using Headless.Sql;
using Headless.Sql.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Headless.Sequences;

/// <summary>Chooses SQLite as the sequences provider.</summary>
[PublicAPI]
public static class SetupSequencesSqlite
{
    extension(HeadlessSequencesSetupBuilder setup)
    {
        /// <summary>
        /// Configures SQLite storage by binding <see cref="SqliteSequencesOptions"/> from the canonical
        /// <see cref="SqliteSequencesOptions.SectionPath"/> (<c>Headless:Sequences:Sqlite</c>) section when present,
        /// and falling back to the connection registered by <c>AddSqliteSql</c> when no connection string is
        /// configured there.
        /// </summary>
        /// <returns>The setup builder for chaining.</returns>
        /// <remarks>
        /// Options resolution throws <see cref="InvalidOperationException"/> when no configuration section is present
        /// and <c>AddSqliteSql</c> was not called or registered another provider's connection.
        /// </remarks>
        public HeadlessSequencesSetupBuilder UseSqlite()
        {
            setup.RegisterExtension(
                new SqliteSequencesOptionsExtension(
                    static (options, services) =>
                    {
                        var section = services
                            .GetService<IConfiguration>()
                            ?.GetSection(SqliteSequencesOptions.SectionPath);
                        var hasSection = section is not null && section.Exists();
                        if (hasSection)
                        {
                            section!.Bind(options);
                        }

                        if (string.IsNullOrWhiteSpace(options.ConnectionString))
                        {
                            if (services.GetService<ISqlConnectionFactory>() is SqliteConnectionFactory factory)
                            {
                                options.ConnectionString = factory.GetConnectionString();
                            }
                            else if (!hasSection)
                            {
                                options.ConnectionString = services.GetSqliteConnectionString();
                            }
                        }
                    },
                    SqliteSequencesOptions.SectionPath
                )
            );

            return setup;
        }

        /// <summary>Stores counters in SQLite, in the database named by <paramref name="connectionString" />.</summary>
        /// <param name="connectionString">The SQLite connection string.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// The counter table is created by <c>resources provision</c> and verified at host start.
        /// A gap-free call is accepted only on a unit whose SQLite connection reaches this same database.
        /// </remarks>
        /// <exception cref="ArgumentException"><paramref name="connectionString" /> is <see langword="null" /> or whitespace.</exception>
        public HeadlessSequencesSetupBuilder UseSqlite(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);

            return setup.UseSqlite(options => options.ConnectionString = connectionString);
        }

        /// <summary>
        /// Stores counters in SQLite, binding <see cref="SqliteSequencesOptions" /> from
        /// <paramref name="configuration" />.
        /// </summary>
        /// <param name="configuration">The configuration section bound to the provider options.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// The counter table is created by <c>resources provision</c> and verified at host start.
        /// A gap-free call is accepted only on a unit whose SQLite connection reaches the configured database.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configuration" /> is <see langword="null" />.</exception>
        public HeadlessSequencesSetupBuilder UseSqlite(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterExtension(new SqliteSequencesOptionsExtension(configuration));

            return setup;
        }

        /// <summary>Stores counters in SQLite, configured by <paramref name="configure" />.</summary>
        /// <param name="configure">Delegate that configures the provider options.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// The counter table is created by <c>resources provision</c> and verified at host start.
        /// A gap-free call is accepted only on a unit whose SQLite connection reaches the configured database.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
        public HeadlessSequencesSetupBuilder UseSqlite(Action<SqliteSequencesOptions> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new SqliteSequencesOptionsExtension(configure));

            return setup;
        }

        /// <summary>
        /// Stores counters in SQLite, configured by <paramref name="configure" /> with access to the application
        /// services.
        /// </summary>
        /// <param name="configure">Delegate that configures the provider options with service resolution.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// The counter table is created by <c>resources provision</c> and verified at host start.
        /// A gap-free call is accepted only on a unit whose SQLite connection reaches the configured database.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
        public HeadlessSequencesSetupBuilder UseSqlite(Action<SqliteSequencesOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new SqliteSequencesOptionsExtension(configure));

            return setup;
        }
    }

    private sealed class SqliteSequencesOptionsExtension : ISequencesProviderOptionsExtension
    {
        private readonly IConfiguration? _configuration;
        private readonly Action<SqliteSequencesOptions>? _configure;
        private readonly Action<SqliteSequencesOptions, IServiceProvider>? _configureWithServices;
        private readonly string? _sectionPath;

        public SqliteSequencesOptionsExtension(IConfiguration configuration)
        {
            _configuration = configuration;
        }

        public SqliteSequencesOptionsExtension(Action<SqliteSequencesOptions> configure)
        {
            _configure = configure;
        }

        public SqliteSequencesOptionsExtension(
            Action<SqliteSequencesOptions, IServiceProvider> configure,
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
                services.Configure<SqliteSequencesOptions, SqliteSequencesOptionsValidator>(_configuration);
            }
            else if (_configure is not null)
            {
                services.Configure<SqliteSequencesOptions, SqliteSequencesOptionsValidator>(_configure);
            }
            else
            {
                services.Configure<SqliteSequencesOptions, SqliteSequencesOptionsValidator>(_configureWithServices);

                if (_sectionPath is not null)
                {
                    services.TrackOptionsConfigurationSection<SqliteSequencesOptions>(_sectionPath);
                }
            }

            // The contribution factory reads options at first resolution, so configured names reach the steps.
            services.AddHeadlessSchemaContribution(sp =>
                SqliteSequencesSchemaContribution.Create(
                    sp.GetRequiredService<IOptions<SqliteSequencesOptions>>().Value
                )
            );
            // The store waits between deadlock retries on this clock.
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<ISequenceStore>(sp => new RelationalSequenceStore(
                SqliteDialect.Instance,
                sp.GetRequiredService<IOptions<SqliteSequencesOptions>>().Value,
                "Headless.Sequences.Sqlite",
                sp.GetRequiredService<TimeProvider>(),
                guardIncrementOverflow: true
            ));
            services.TryAddSingleton<ISequenceCounterReader>(sp => new RelationalSequenceCounterReader(
                SqliteDialect.Instance,
                sp.GetRequiredService<IOptions<SqliteSequencesOptions>>().Value,
                sp.GetRequiredService<TimeProvider>()
            ));
        }
    }
}
