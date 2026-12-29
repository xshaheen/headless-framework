// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog.PostgreSql;
using Headless.Checks;
using Headless.Hosting;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Headless.AuditLog;

public static class SetupAuditLogPostgreSql
{
    /// <summary>
    /// The <see cref="IResourceProvisioner.Kind" /> of the monthly audit-log partitions, which
    /// <c>resources provision -k</c> selects. The audit-log table itself is a <c>Schema</c> resource.
    /// </summary>
    public const string PartitionsResourceKind = "AuditLogPartitions";

    extension(HeadlessAuditLogSetupBuilder setup)
    {
        /// <summary>
        /// Configures PostgreSQL storage by binding <see cref="PostgreSqlAuditLogOptions"/> from the canonical
        /// <see cref="PostgreSqlAuditLogOptions.SectionPath"/> (<c>Headless:AuditLog:Storage:PostgreSql</c>) section
        /// when present, and falling back to the connection registered by <c>AddPostgreSqlSql</c> when no connection
        /// string is configured there.
        /// </summary>
        /// <returns>The setup builder for chaining.</returns>
        /// <remarks>
        /// Options resolution throws <see cref="InvalidOperationException"/> when no configuration section is present
        /// and <c>AddPostgreSqlSql</c> was not called or registered another provider's connection.
        /// </remarks>
        public HeadlessAuditLogSetupBuilder UsePostgreSql()
        {
            setup.RegisterExtension(
                new PostgreSqlAuditLogOptionsExtension(
                    static (options, services) =>
                    {
                        var section = services
                            .GetService<IConfiguration>()
                            ?.GetSection(PostgreSqlAuditLogOptions.SectionPath);
                        var hasSection = section is not null && section.Exists();
                        if (hasSection)
                        {
                            section!.Bind(options);
                        }

                        var hasConnectionStringKey =
                            section?.GetSection(nameof(PostgreSqlAuditLogOptions.ConnectionString)).Value is not null;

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
                    PostgreSqlAuditLogOptions.SectionPath
                )
            );

            return setup;
        }

        /// <summary>
        /// Configures the audit log to persist entries to PostgreSql using the provided
        /// connection string.
        /// </summary>
        /// <param name="connectionString">Npgsql connection string. Must not be <see langword="null"/> or whitespace.</param>
        /// <exception cref="ArgumentException"><paramref name="connectionString"/> is <see langword="null"/> or whitespace.</exception>
        public HeadlessAuditLogSetupBuilder UsePostgreSql(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);

            return setup.UsePostgreSql(options => options.ConnectionString = connectionString);
        }

        /// <summary>
        /// Configures the audit log to persist entries to PostgreSql, binding
        /// <see cref="PostgreSqlAuditLogOptions"/> from the specified <paramref name="configuration"/>.
        /// </summary>
        /// <param name="configuration">Configuration section to bind to <see cref="PostgreSqlAuditLogOptions"/>. Must not be <see langword="null"/>.</param>
        /// <remarks>
        /// The deployment creates the schema and table with <c>resources provision</c> (serialized with
        /// <c>pg_advisory_xact_lock</c> across replicas), and a host start verifies them. Audit rows
        /// are written via batched <c>INSERT … VALUES</c> statements (up to 500 rows per command).
        /// When an <see cref="IAmbientDbTransactionAccessor"/> is registered and the calling
        /// <c>DbContext</c> has an open <c>NpgsqlTransaction</c>, writes enroll atomically in
        /// that transaction; otherwise <see cref="AuditLogOptions.MissingTransactionStrategy"/> decides whether
        /// they commit on a separate connection or throw.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
        public HeadlessAuditLogSetupBuilder UsePostgreSql(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterExtension(new PostgreSqlAuditLogOptionsExtension(configuration));

            return setup;
        }

        /// <summary>
        /// Configures the audit log to persist entries to PostgreSql, applying the specified
        /// options delegate to <see cref="PostgreSqlAuditLogOptions"/>.
        /// </summary>
        /// <param name="configure">Delegate that configures the provider options.</param>
        /// <remarks>
        /// The deployment creates the schema and table with <c>resources provision</c> (serialized with
        /// <c>pg_advisory_xact_lock</c> across replicas), and a host start verifies them. Audit rows
        /// are written via batched <c>INSERT … VALUES</c> statements (up to 500 rows per command).
        /// When an <see cref="IAmbientDbTransactionAccessor"/> is registered and the calling
        /// <c>DbContext</c> has an open <c>NpgsqlTransaction</c>, writes enroll atomically in
        /// that transaction; otherwise <see cref="AuditLogOptions.MissingTransactionStrategy"/> decides whether
        /// they commit on a separate connection or throw.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessAuditLogSetupBuilder UsePostgreSql(Action<PostgreSqlAuditLogOptions> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new PostgreSqlAuditLogOptionsExtension(configure));

            return setup;
        }

        /// <summary>
        /// Configures the audit log to persist entries to PostgreSql, applying the specified
        /// options delegate to <see cref="PostgreSqlAuditLogOptions"/> with access to the
        /// resolved <see cref="IServiceProvider"/>.
        /// </summary>
        /// <param name="configure">Delegate that configures the provider options with service resolution.</param>
        /// <remarks>
        /// The deployment creates the schema and table with <c>resources provision</c> (serialized with
        /// <c>pg_advisory_xact_lock</c> across replicas), and a host start verifies them. Audit rows
        /// are written via batched <c>INSERT … VALUES</c> statements (up to 500 rows per command).
        /// When an <see cref="IAmbientDbTransactionAccessor"/> is registered and the calling
        /// <c>DbContext</c> has an open <c>NpgsqlTransaction</c>, writes enroll atomically in
        /// that transaction; otherwise <see cref="AuditLogOptions.MissingTransactionStrategy"/> decides whether
        /// they commit on a separate connection or throw.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessAuditLogSetupBuilder UsePostgreSql(Action<PostgreSqlAuditLogOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new PostgreSqlAuditLogOptionsExtension(configure));

            return setup;
        }
    }

    private sealed class PostgreSqlAuditLogOptionsExtension : IAuditLogStorageOptionsExtension
    {
        private readonly IConfiguration? _configuration;
        private readonly Action<PostgreSqlAuditLogOptions>? _configure;
        private readonly Action<PostgreSqlAuditLogOptions, IServiceProvider>? _configureWithServices;
        private readonly string? _sectionPath;

        public PostgreSqlAuditLogOptionsExtension(IConfiguration configuration)
        {
            _configuration = configuration;
        }

        public PostgreSqlAuditLogOptionsExtension(Action<PostgreSqlAuditLogOptions> configure)
        {
            _configure = configure;
        }

        public PostgreSqlAuditLogOptionsExtension(
            Action<PostgreSqlAuditLogOptions, IServiceProvider> configure,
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
                services.Configure<PostgreSqlAuditLogOptions, PostgreSqlAuditLogOptionsValidator>(_configuration);
            }
            else if (_configure is not null)
            {
                services.Configure<PostgreSqlAuditLogOptions, PostgreSqlAuditLogOptionsValidator>(_configure);
            }
            else
            {
                services.Configure<PostgreSqlAuditLogOptions, PostgreSqlAuditLogOptionsValidator>(
                    _configureWithServices
                );

                if (_sectionPath is not null)
                {
                    var sectionPath = _sectionPath;
                    services.TrackOptionsConfigurationSection<PostgreSqlAuditLogOptions>(sectionPath);
                    services.AddSingleton<IOptionsChangeTokenSource<PostgreSqlAuditLogOptions>>(sp =>
                        sp.GetService<IConfiguration>() is { } configuration
                            ? new ConfigurationChangeTokenSource<PostgreSqlAuditLogOptions>(
                                Options.DefaultName,
                                configuration.GetSection(sectionPath)
                            )
                            : new NullChangeTokenSource()
                    );
                }
            }

            RelationalAuditLogStorage.AddServices<PostgreSqlAuditLogOptions>(
                services,
                PostgreSqlDialect.Instance,
                new RelationalAuditLogProvider(
                    StorageProvider.PostgreSql,
                    AuditLogJsonColumnType.Jsonb,
                    [AuditLogJsonColumnType.Jsonb, AuditLogJsonColumnType.Json],
                    $"{nameof(AuditLogStorageOptions.JsonColumnType)} must be Jsonb or Json for the PostgreSql audit-log provider.",
                    PostgreSqlAuditLogSchemaContribution.PurgeStatements
                ),
                PostgreSqlAuditLogSchemaContribution.Create
            );
            services.TryAddSingleton(typeof(IAuditLogPartitions<>), typeof(PostgreSqlAuditLogPartitions<>));
            services.AddResourceProvisionerSource<PostgreSqlAuditLogPartitionsProvisionerSource>();
        }
    }

    private sealed class NullChangeTokenSource : IOptionsChangeTokenSource<PostgreSqlAuditLogOptions>, IChangeToken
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
