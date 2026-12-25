// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.Checks;
using Headless.DistributedLocks.SqlServer;
using Headless.Hosting;
using Headless.Hosting.Schema;
using Headless.Sql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.DistributedLocks;

/// <summary>
/// Extension members that wire the SQL Server <c>sp_getapplock</c>-backed provider on
/// <see cref="HeadlessDistributedLocksSetupBuilder"/> and standalone transaction-scoped unit-of-work locks on
/// <see cref="IServiceCollection"/>.
/// </summary>
[PublicAPI]
[SuppressMessage(
    "Naming",
    "CA1708:Identifiers should differ by more than case",
    Justification = "C# 14 extension member blocks emit compiler-generated marker members differing only by case."
)]
public static class SetupDistributedLocksSqlServer
{
    private static readonly ServiceDescriptor _StandaloneBinding = ServiceDescriptor.Singleton<
        IConfigureOptions<SqlServerDistributedLockOptions>
    >(static sp => new ConfigureNamedOptions<SqlServerDistributedLockOptions>(Options.DefaultName, options =>
        sp.GetService<IConfiguration>()?.GetSection(SqlServerDistributedLockOptions.SectionPath).Bind(options)
    ));

    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers the SQL Server <c>unit.TransactionLocks</c> feature (<see cref="IUnitOfWorkTransactionLocks"/>)
        /// without making SQL Server the host's <see cref="IDistributedLock"/> provider.
        /// </summary>
        /// <remarks>
        /// Standalone registration binds <see cref="SqlServerDistributedLockOptions.SectionPath"/> when present.
        /// The unit supplies the connection, so no connection string is required.
        /// Use this when the host runs another <see cref="IDistributedLock"/> provider (such as Redis or InMemory) or
        /// none at all, and needs transaction-scoped SQL Server application locks on its units of work. It registers
        /// no connection factory, no release signal, and no fence-sequence schema contribution. Safe to call alongside
        /// <c>UseSqlServer</c> in either order (keeps one singleton feature and shares any
        /// <see cref="SqlServerDistributedLockOptions.KeyPrefix"/> and
        /// <see cref="SqlServerDistributedLockOptions.CommandTimeout"/> configured on the provider). Throws
        /// <see cref="InvalidOperationException"/> if another <see cref="IUnitOfWorkTransactionLocks"/> provider (such
        /// as PostgreSQL) is already registered.
        /// </remarks>
        /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
        /// <exception cref="ArgumentNullException">
        /// Thrown when <paramref name="services"/> is <see langword="null"/>.
        /// </exception>
        /// <exception cref="InvalidOperationException">
        /// Thrown when a different <see cref="IUnitOfWorkTransactionLocks"/> implementation is already registered.
        /// </exception>
        public IServiceCollection AddHeadlessSqlServerTransactionLocks()
        {
            Argument.IsNotNull(services);

            // A provider registered earlier owns the options, and a second call has nothing to add.
            if (_TryAddTransactionLocks(services))
            {
                services.Add(_StandaloneBinding);
                services.TrackOptionsConfigurationSection<SqlServerDistributedLockOptions>(
                    SqlServerDistributedLockOptions.SectionPath
                );
            }

            return services;
        }
    }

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
                        services.BindSectionOrSharedSqlServerConnection(
                            options,
                            SqlServerDistributedLockOptions.SectionPath,
                            static o => !string.IsNullOrWhiteSpace(o.ConnectionString),
                            static (o, connectionString) => o.ConnectionString = connectionString
                        ),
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
            // UseSqlServer owns the options in either registration order. Its explicit overloads skip the section.
            if (services.Remove(_StandaloneBinding))
            {
                services.UntrackOptionsConfigurationSection<SqlServerDistributedLockOptions>(
                    SqlServerDistributedLockOptions.SectionPath
                );
            }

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

    /// <summary>
    /// Registers the feature behind <c>unit.TransactionLocks</c>, and returns <see langword="false"/> when it already is.
    /// </summary>
    private static bool _TryAddTransactionLocks(IServiceCollection services)
    {
        var existing = services.FirstOrDefault(static descriptor =>
            !descriptor.IsKeyedService && descriptor.ServiceType == typeof(IUnitOfWorkTransactionLocks)
        );

        if (existing is not null)
        {
            if (existing.ImplementationType == typeof(SqlServerUnitOfWorkTransactionLocks))
            {
                return false;
            }

            var registered = existing.ImplementationType?.Name
                ?? existing.ImplementationInstance?.GetType().Name
                ?? "a custom provider";

            throw new InvalidOperationException(
                $"A transaction-scoped lock provider ({registered}) is already registered. Register only one "
                    + "provider for unit.TransactionLocks."
            );
        }

        // Validate the transaction-lock subset without adding SqlServerDistributedLockOptionsValidator, which
        // requires a ConnectionString that standalone transaction locks do not use.
        services
            .AddOptions<SqlServerDistributedLockOptions>()
            .Validate(
                static options => !string.IsNullOrWhiteSpace(options.KeyPrefix),
                $"{nameof(SqlServerDistributedLockOptions)}.{nameof(SqlServerDistributedLockOptions.KeyPrefix)} must not be empty."
            )
            .Validate(
                static options =>
                    options.CommandTimeout > TimeSpan.Zero && options.CommandTimeout <= TimeSpan.FromMinutes(10),
                $"{nameof(SqlServerDistributedLockOptions)}.{nameof(SqlServerDistributedLockOptions.CommandTimeout)} must be greater than zero and at most 10 minutes."
            )
            .ValidateOnStart();

        services.AddSingleton<IUnitOfWorkTransactionLocks, SqlServerUnitOfWorkTransactionLocks>();

        return true;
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
        _TryAddTransactionLocks(services);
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
