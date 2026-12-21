// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Hosting.Schema;
using Headless.Sequences.SqlServer;
using Headless.Sql;
using Headless.Sql.SqlServer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Headless.Sequences;

/// <summary>Chooses SQL Server as the sequences provider.</summary>
[PublicAPI]
public static class SetupSequencesSqlServer
{
    extension(HeadlessSequencesSetupBuilder setup)
    {
        /// <summary>
        /// Configures SQL Server storage by binding <see cref="SqlServerSequencesOptions"/> from the canonical
        /// <see cref="SqlServerSequencesOptions.SectionPath"/> (<c>Headless:Sequences:SqlServer</c>) section when
        /// present, and falling back to the connection registered by <c>AddSqlServerSql</c> when no connection string
        /// is configured there.
        /// </summary>
        /// <returns>The setup builder for chaining.</returns>
        /// <remarks>
        /// Options resolution throws <see cref="InvalidOperationException"/> when no configuration section is present
        /// and <c>AddSqlServerSql</c> was not called or registered another provider's connection.
        /// </remarks>
        public HeadlessSequencesSetupBuilder UseSqlServer()
        {
            setup.RegisterExtension(
                new SqlServerSequencesOptionsExtension(
                    static (options, services) =>
                    {
                        var section = services
                            .GetService<IConfiguration>()
                            ?.GetSection(SqlServerSequencesOptions.SectionPath);
                        var hasSection = section is not null && section.Exists();
                        if (hasSection)
                        {
                            section!.Bind(options);
                        }

                        if (string.IsNullOrWhiteSpace(options.ConnectionString))
                        {
                            if (services.GetService<ISqlConnectionFactory>() is SqlServerConnectionFactory factory)
                            {
                                options.ConnectionString = factory.GetConnectionString();
                            }
                            else if (!hasSection)
                            {
                                options.ConnectionString = services.GetSqlServerConnectionString();
                            }
                        }
                    },
                    SqlServerSequencesOptions.SectionPath
                )
            );

            return setup;
        }

        /// <summary>Stores counters in SQL Server, in the database named by <paramref name="connectionString" />.</summary>
        /// <param name="connectionString">The SqlClient connection string.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// The counter table is created by <c>resources provision</c> and verified at host start.
        /// A gap-free call is accepted only on a unit whose SqlClient connection reaches this same database.
        /// </remarks>
        /// <exception cref="ArgumentException"><paramref name="connectionString" /> is <see langword="null" /> or whitespace.</exception>
        public HeadlessSequencesSetupBuilder UseSqlServer(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);

            return setup.UseSqlServer(options => options.ConnectionString = connectionString);
        }

        /// <summary>
        /// Stores counters in SQL Server, binding <see cref="SqlServerSequencesOptions" /> from
        /// <paramref name="configuration" />.
        /// </summary>
        /// <param name="configuration">The configuration section bound to the provider options.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// The counter table is created by <c>resources provision</c> and verified at host start.
        /// A gap-free call is accepted only on a unit whose SqlClient connection reaches the configured database.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configuration" /> is <see langword="null" />.</exception>
        public HeadlessSequencesSetupBuilder UseSqlServer(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterExtension(new SqlServerSequencesOptionsExtension(configuration));

            return setup;
        }

        /// <summary>Stores counters in SQL Server, configured by <paramref name="configure" />.</summary>
        /// <param name="configure">Delegate that configures the provider options.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// The counter table is created by <c>resources provision</c> and verified at host start.
        /// A gap-free call is accepted only on a unit whose SqlClient connection reaches the configured database.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
        public HeadlessSequencesSetupBuilder UseSqlServer(Action<SqlServerSequencesOptions> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new SqlServerSequencesOptionsExtension(configure));

            return setup;
        }

        /// <summary>
        /// Stores counters in SQL Server, configured by <paramref name="configure" /> with access to the application
        /// services.
        /// </summary>
        /// <param name="configure">Delegate that configures the provider options with service resolution.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// The counter table is created by <c>resources provision</c> and verified at host start.
        /// A gap-free call is accepted only on a unit whose SqlClient connection reaches the configured database.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
        public HeadlessSequencesSetupBuilder UseSqlServer(Action<SqlServerSequencesOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new SqlServerSequencesOptionsExtension(configure));

            return setup;
        }
    }

    private sealed class SqlServerSequencesOptionsExtension : ISequencesProviderOptionsExtension
    {
        private readonly IConfiguration? _configuration;
        private readonly Action<SqlServerSequencesOptions>? _configure;
        private readonly Action<SqlServerSequencesOptions, IServiceProvider>? _configureWithServices;
        private readonly string? _sectionPath;

        public SqlServerSequencesOptionsExtension(IConfiguration configuration)
        {
            _configuration = configuration;
        }

        public SqlServerSequencesOptionsExtension(Action<SqlServerSequencesOptions> configure)
        {
            _configure = configure;
        }

        public SqlServerSequencesOptionsExtension(
            Action<SqlServerSequencesOptions, IServiceProvider> configure,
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
                services.Configure<SqlServerSequencesOptions, SqlServerSequencesOptionsValidator>(_configuration);
            }
            else if (_configure is not null)
            {
                services.Configure<SqlServerSequencesOptions, SqlServerSequencesOptionsValidator>(_configure);
            }
            else
            {
                services.Configure<SqlServerSequencesOptions, SqlServerSequencesOptionsValidator>(
                    _configureWithServices
                );

                if (_sectionPath is not null)
                {
                    services.TrackOptionsConfigurationSection<SqlServerSequencesOptions>(_sectionPath);
                }
            }

            // The contribution factory reads options at first resolution, so configured names reach the steps.
            services.AddHeadlessSchemaContribution(sp =>
                SqlServerSequencesSchemaContribution.Create(
                    sp.GetRequiredService<IOptions<SqlServerSequencesOptions>>().Value
                )
            );
            // The store waits between deadlock retries on this clock.
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<ISequenceStore>(sp => new RelationalSequenceStore(
                SqlServerDialect.Instance,
                sp.GetRequiredService<IOptions<SqlServerSequencesOptions>>().Value,
                "Headless.Sequences.SqlServer",
                sp.GetRequiredService<TimeProvider>(),
                autocommitIncrement: SqlServerSequenceIncrement.Autocommit
            ));
            services.TryAddSingleton<ISequenceCounterReader>(sp => new RelationalSequenceCounterReader(
                SqlServerDialect.Instance,
                sp.GetRequiredService<IOptions<SqlServerSequencesOptions>>().Value,
                sp.GetRequiredService<TimeProvider>(),
                // LOWER folds non-ASCII letters too; TRANSLATE under the binary key collation maps A-Z alone.
                foldAsciiCase: static column =>
                    $"TRANSLATE({column}, N'ABCDEFGHIJKLMNOPQRSTUVWXYZ', N'abcdefghijklmnopqrstuvwxyz')"
            ));
        }
    }
}
