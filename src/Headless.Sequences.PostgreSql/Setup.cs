// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Hosting.Schema;
using Headless.Sequences.PostgreSql;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Headless.Sequences;

/// <summary>Chooses PostgreSQL as the sequences provider.</summary>
[PublicAPI]
public static class SetupSequencesPostgreSql
{
    extension(HeadlessSequencesSetupBuilder setup)
    {
        /// <summary>
        /// Configures PostgreSQL storage by binding <see cref="PostgreSqlSequencesOptions"/> from the canonical
        /// <see cref="PostgreSqlSequencesOptions.SectionPath"/> (<c>Headless:Sequences:PostgreSql</c>) section when
        /// present, and falling back to the connection registered by <c>AddPostgreSqlSql</c> when no connection string
        /// is configured there.
        /// </summary>
        /// <returns>The setup builder for chaining.</returns>
        /// <remarks>
        /// Options resolution throws <see cref="InvalidOperationException"/> when no configuration section is present
        /// and <c>AddPostgreSqlSql</c> was not called or registered another provider's connection.
        /// </remarks>
        public HeadlessSequencesSetupBuilder UsePostgreSql()
        {
            setup.RegisterExtension(
                new PostgreSqlSequencesOptionsExtension(
                    static (options, services) =>
                    {
                        var section = services
                            .GetService<IConfiguration>()
                            ?.GetSection(PostgreSqlSequencesOptions.SectionPath);
                        var hasSection = section is not null && section.Exists();
                        if (hasSection)
                        {
                            section!.Bind(options);
                        }

                        if (string.IsNullOrWhiteSpace(options.ConnectionString))
                        {
                            if (services.GetService<ISqlConnectionFactory>() is NpgsqlConnectionFactory factory)
                            {
                                options.ConnectionString = factory.GetConnectionString();
                            }
                            else if (!hasSection)
                            {
                                options.ConnectionString = services.GetPostgreSqlConnectionString();
                            }
                        }
                    },
                    PostgreSqlSequencesOptions.SectionPath
                )
            );

            return setup;
        }

        /// <summary>Stores counters in PostgreSQL, in the database named by <paramref name="connectionString" />.</summary>
        /// <param name="connectionString">The Npgsql connection string.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// The counter table is created by <c>resources provision</c> and verified at host start.
        /// A gap-free call is accepted only on a unit whose Npgsql connection reaches this same database.
        /// </remarks>
        /// <exception cref="ArgumentException"><paramref name="connectionString" /> is <see langword="null" /> or whitespace.</exception>
        public HeadlessSequencesSetupBuilder UsePostgreSql(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);

            return setup.UsePostgreSql(options => options.ConnectionString = connectionString);
        }

        /// <summary>
        /// Stores counters in PostgreSQL, binding <see cref="PostgreSqlSequencesOptions" /> from
        /// <paramref name="configuration" />.
        /// </summary>
        /// <param name="configuration">The configuration section bound to the provider options.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// The counter table is created by <c>resources provision</c> and verified at host start.
        /// A gap-free call is accepted only on a unit whose Npgsql connection reaches the configured database.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configuration" /> is <see langword="null" />.</exception>
        public HeadlessSequencesSetupBuilder UsePostgreSql(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterExtension(new PostgreSqlSequencesOptionsExtension(configuration));

            return setup;
        }

        /// <summary>Stores counters in PostgreSQL, configured by <paramref name="configure" />.</summary>
        /// <param name="configure">Delegate that configures the provider options.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// The counter table is created by <c>resources provision</c> and verified at host start.
        /// A gap-free call is accepted only on a unit whose Npgsql connection reaches the configured database.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
        public HeadlessSequencesSetupBuilder UsePostgreSql(Action<PostgreSqlSequencesOptions> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new PostgreSqlSequencesOptionsExtension(configure));

            return setup;
        }

        /// <summary>
        /// Stores counters in PostgreSQL, configured by <paramref name="configure" /> with access to the application
        /// services.
        /// </summary>
        /// <param name="configure">Delegate that configures the provider options with service resolution.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// The counter table is created by <c>resources provision</c> and verified at host start.
        /// A gap-free call is accepted only on a unit whose Npgsql connection reaches the configured database.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
        public HeadlessSequencesSetupBuilder UsePostgreSql(
            Action<PostgreSqlSequencesOptions, IServiceProvider> configure
        )
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new PostgreSqlSequencesOptionsExtension(configure));

            return setup;
        }
    }

    private sealed class PostgreSqlSequencesOptionsExtension : ISequencesProviderOptionsExtension
    {
        private readonly IConfiguration? _configuration;
        private readonly Action<PostgreSqlSequencesOptions>? _configure;
        private readonly Action<PostgreSqlSequencesOptions, IServiceProvider>? _configureWithServices;
        private readonly string? _sectionPath;

        public PostgreSqlSequencesOptionsExtension(IConfiguration configuration)
        {
            _configuration = configuration;
        }

        public PostgreSqlSequencesOptionsExtension(Action<PostgreSqlSequencesOptions> configure)
        {
            _configure = configure;
        }

        public PostgreSqlSequencesOptionsExtension(
            Action<PostgreSqlSequencesOptions, IServiceProvider> configure,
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
                services.Configure<PostgreSqlSequencesOptions, PostgreSqlSequencesOptionsValidator>(_configuration);
            }
            else if (_configure is not null)
            {
                services.Configure<PostgreSqlSequencesOptions, PostgreSqlSequencesOptionsValidator>(_configure);
            }
            else
            {
                services.Configure<PostgreSqlSequencesOptions, PostgreSqlSequencesOptionsValidator>(
                    _configureWithServices
                );

                if (_sectionPath is not null)
                {
                    services.TrackOptionsConfigurationSection<PostgreSqlSequencesOptions>(_sectionPath);
                }
            }

            // The contribution factory reads options at first resolution, so configured names reach the steps.
            services.AddHeadlessSchemaContribution(sp =>
                PostgreSqlSequencesSchemaContribution.Create(
                    sp.GetRequiredService<IOptions<PostgreSqlSequencesOptions>>().Value
                )
            );
            // The store waits between deadlock retries on this clock.
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<ISequenceStore>(sp => new RelationalSequenceStore(
                PostgreSqlDialect.Instance,
                sp.GetRequiredService<IOptions<PostgreSqlSequencesOptions>>().Value,
                "Headless.Sequences.PostgreSql",
                sp.GetRequiredService<TimeProvider>(),
                // INSERT … ON CONFLICT DO UPDATE is one statement, so it commits on its own as rendered.
                autocommitIncrement: static upsert => upsert
            ));
            services.TryAddSingleton<ISequenceCounterReader>(sp => new RelationalSequenceCounterReader(
                PostgreSqlDialect.Instance,
                sp.GetRequiredService<IOptions<PostgreSqlSequencesOptions>>().Value,
                sp.GetRequiredService<TimeProvider>()
            ));
        }
    }
}
