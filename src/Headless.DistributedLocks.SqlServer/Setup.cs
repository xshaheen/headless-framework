// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.Checks;
using Headless.DistributedLocks.SqlServer;
using Headless.Hosting;
using Headless.Hosting.Schema;
using Headless.Sql;
using Headless.Sql.SqlServer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.DistributedLocks;

/// <summary>
/// Extension members on <see cref="HeadlessDistributedLocksSetupBuilder"/> that wire the SQL Server
/// <c>sp_getapplock</c>-backed provider. Use one of the <c>UseSqlServer</c> overloads from within
/// <c>AddHeadlessDistributedLocks</c> to register <see cref="IDistributedLock"/> and
/// <see cref="IDistributedReadWriteLock"/> backed by SQL Server session-scoped application locks.
/// </summary>
[PublicAPI]
public static class SetupDistributedLocksSqlServer
{
    extension(HeadlessDistributedLocksSetupBuilder setup)
    {
        /// <summary>
        /// Configures SQL Server storage by binding <see cref="SqlServerDistributedLockOptions"/> from the canonical
        /// <see cref="SqlServerDistributedLockOptions.SectionPath"/> (<c>Headless:DistributedLocks:SqlServer</c>)
        /// section when present, and falling back to the connection registered by <c>AddSqlServerSql</c> when no
        /// connection string is configured there.
        /// </summary>
        /// <returns>The setup builder for chaining.</returns>
        /// <remarks>
        /// Options resolution throws <see cref="InvalidOperationException"/> when no configuration section is present
        /// and <c>AddSqlServerSql</c> was not called or registered another provider's connection.
        /// </remarks>
        public HeadlessDistributedLocksSetupBuilder UseSqlServer()
        {
            setup.RegisterExtension(
                new SqlServerDistributedLocksOptionsExtension(
                    static (options, services) =>
                    {
                        var section = services
                            .GetService<IConfiguration>()
                            ?.GetSection(SqlServerDistributedLockOptions.SectionPath);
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
                    SqlServerDistributedLockOptions.SectionPath
                )
            );

            return setup;
        }

        /// <summary>
        /// Registers the SQL Server distributed-lock provider using the supplied connection string.
        /// </summary>
        /// <param name="connectionString">
        /// A SQL Server connection string. Must not be <see langword="null"/>, empty, or whitespace.
        /// </param>
        /// <returns>The same <paramref name="setup"/> builder for chaining.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="connectionString"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException">Thrown when <paramref name="connectionString"/> is empty or whitespace.</exception>
        public HeadlessDistributedLocksSetupBuilder UseSqlServer(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);

            return setup.UseSqlServer(options => options.ConnectionString = connectionString);
        }

        /// <summary>
        /// Registers the SQL Server distributed-lock provider and binds <see cref="SqlServerDistributedLockOptions"/>
        /// from the supplied <see cref="IConfiguration"/> section.
        /// </summary>
        /// <param name="configuration">
        /// Configuration section to bind into <see cref="SqlServerDistributedLockOptions"/>. Must not be <see langword="null"/>.
        /// </param>
        /// <returns>The same <paramref name="setup"/> builder for chaining.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="configuration"/> is <see langword="null"/>.</exception>
        public HeadlessDistributedLocksSetupBuilder UseSqlServer(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterExtension(new SqlServerDistributedLocksOptionsExtension(configuration));

            return setup;
        }

        /// <summary>
        /// Registers the SQL Server distributed-lock provider and configures <see cref="SqlServerDistributedLockOptions"/>
        /// using the supplied delegate.
        /// </summary>
        /// <param name="configure">
        /// Delegate that configures <see cref="SqlServerDistributedLockOptions"/>. Must not be <see langword="null"/>.
        /// </param>
        /// <returns>The same <paramref name="setup"/> builder for chaining.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessDistributedLocksSetupBuilder UseSqlServer(Action<SqlServerDistributedLockOptions> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new SqlServerDistributedLocksOptionsExtension(configure));

            return setup;
        }

        /// <summary>
        /// Registers the SQL Server distributed-lock provider and configures <see cref="SqlServerDistributedLockOptions"/>
        /// using the supplied delegate that also receives the <see cref="IServiceProvider"/>.
        /// </summary>
        /// <param name="configure">
        /// Delegate that configures <see cref="SqlServerDistributedLockOptions"/> with access to the DI container.
        /// Must not be <see langword="null"/>.
        /// </param>
        /// <returns>The same <paramref name="setup"/> builder for chaining.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessDistributedLocksSetupBuilder UseSqlServer(
            Action<SqlServerDistributedLockOptions, IServiceProvider> configure
        )
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new SqlServerDistributedLocksOptionsExtension(configure));

            return setup;
        }
    }

    private sealed class SqlServerDistributedLocksOptionsExtension : IDistributedLocksOptionsExtension
    {
        private readonly IConfiguration? _configuration;
        private readonly Action<SqlServerDistributedLockOptions>? _configure;
        private readonly Action<SqlServerDistributedLockOptions, IServiceProvider>? _configureWithServices;
        private readonly string? _sectionPath;

        public SqlServerDistributedLocksOptionsExtension(IConfiguration configuration)
        {
            _configuration = configuration;
        }

        public SqlServerDistributedLocksOptionsExtension(Action<SqlServerDistributedLockOptions> configure)
        {
            _configure = configure;
        }

        public SqlServerDistributedLocksOptionsExtension(
            Action<SqlServerDistributedLockOptions, IServiceProvider> configure,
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
                services.Configure<SqlServerDistributedLockOptions, SqlServerDistributedLockOptionsValidator>(
                    _configuration
                );
            }
            else if (_configure is not null)
            {
                services.Configure<SqlServerDistributedLockOptions, SqlServerDistributedLockOptionsValidator>(
                    _configure
                );
            }
            else
            {
                services.Configure<SqlServerDistributedLockOptions, SqlServerDistributedLockOptionsValidator>(
                    _configureWithServices
                );

                if (_sectionPath is not null)
                {
                    services.TrackOptionsConfigurationSection<SqlServerDistributedLockOptions>(_sectionPath);
                }
            }

            _AddSqlServerDistributedLocksCore(services);
        }
    }

    private static IServiceCollection _AddSqlServerDistributedLocksCore(IServiceCollection services)
    {
        services.AddOptions<DistributedLocksStorageOptions, SqlServerDistributedLocksStorageOptionsValidator>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddHeadlessGuidGenerator();
        services.TryAddSingleton<SqlServerConnectionScopedLockStorage>();
        services.TryAddSingleton<IConnectionScopedLockStorage>(sp =>
            sp.GetRequiredService<SqlServerConnectionScopedLockStorage>()
        );
        // The unit-of-work feature behind unit.TransactionLocks; resolved by GetFeature on a host that also registered
        // a unit-of-work provider, inert otherwise.
        services.TryAddSingleton<IUnitOfWorkTransactionLocks, SqlServerUnitOfWorkTransactionLocks>();
        // The contribution factory reads options at first resolution, so EnableFencing keeps its contract: false
        // means the host never verifies the fence sequence, which nothing then reads.
        services.AddHeadlessSchemaContribution(sp =>
            SqlServerDistributedLocksSchemaContribution.Create(
                sp.GetRequiredService<IOptions<SqlServerDistributedLockOptions>>().Value,
                sp.GetRequiredService<IOptions<DistributedLocksStorageOptions>>().Value
            )
        );
        services.AddSingletonOptionValue<DistributedLockOptions>();

        // The storage issues sp_getapplock with a zero @LockTimeout (one non-blocking attempt per call), so a
        // contended acquire is paced entirely by the provider's own retry loop. That loop's only delay is this
        // signal's WaitAsync, and SQL Server has no cheap cross-process release channel to push a wake through:
        // the in-process polling signal is the correct fit. It wakes a same-process waiter the moment the holder
        // releases and otherwise honours the jittered ~100ms polling fallback, instead of spinning the loop with
        // no delay and hammering the connection pool.
        services.TryAddSingleton<IReleaseSignal>(sp => new PollingReleaseSignal(sp.GetRequiredService<TimeProvider>()));

        services.TryAddSingleton(sp => new ConnectionScopedDistributedLock(
            sp.GetRequiredService<IConnectionScopedLockStorage>(),
            sp.GetRequiredService<IReleaseSignal>(),
            sp.GetRequiredService<DistributedLockOptions>(),
            sp.GetRequiredService<IGuidGenerator>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<ConnectionScopedDistributedLock>>()
        ));

        services.TryAddSingleton<IDistributedLock>(sp => sp.GetRequiredService<ConnectionScopedDistributedLock>());
        services.TryAddSingleton<IDistributedReadWriteLock, ConnectionScopedReadWriteLock>();

        return services;
    }

    private sealed class SqlServerDistributedLocksStorageOptionsValidator
        : AbstractValidator<DistributedLocksStorageOptions>
    {
        public SqlServerDistributedLocksStorageOptionsValidator()
        {
            RuleFor(x => x.Schema).IsValidIdentifierFor(StorageProvider.SqlServer);
        }
    }
}
