// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.Checks;
using Headless.Hosting.Schema;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Storage.SqlServer;
using Headless.Sql;
using Headless.Sql.SqlServer;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Messaging;

[PublicAPI]
[SuppressMessage(
    "Naming",
    "CA1708:Identifiers should differ by more than case",
    Justification = "C# 14 extension member blocks emit compiler-generated marker members differing only by case."
)]
public static class SetupMessagingSqlServer
{
    extension(MessagingSetupBuilder setup)
    {
        /// <summary>
        /// Configures SQL Server storage, binding <see cref="SqlServerMessagingOptions"/> from the
        /// <see cref="SqlServerMessagingOptions.SectionPath"/> (<c>Headless:Messaging:Storage:SqlServer</c>)
        /// configuration section when <see cref="IConfiguration"/> is registered and falling back to the connection
        /// registered by <c>AddSqlServerSql</c> when <see cref="SqlServerMessagingOptions.ConnectionString"/> is not
        /// set.
        /// </summary>
        /// <returns>The setup builder for chaining.</returns>
        /// <remarks>
        /// Options resolution throws <see cref="InvalidOperationException"/> when no connection is configured and
        /// <c>AddSqlServerSql</c> was not called or registered another provider's connection.
        /// </remarks>
        public MessagingSetupBuilder UseSqlServer()
        {
            return _AddSqlServerStorageCore(setup, services =>
                services
                    .AddOptions<SqlServerMessagingOptions, SqlServerMessagingOptionsValidator>()
                    .Configure<IServiceProvider>(
                        (options, serviceProvider) =>
                        {
                            serviceProvider
                                .GetService<IConfiguration>()
                                ?.GetSection(SqlServerMessagingOptions.SectionPath)
                                .Bind(options);
                        }
                    )
                    .PostConfigure<IServiceProvider>(
                        static (options, serviceProvider) =>
                        {
                            options.ConnectionString ??= serviceProvider.GetSqlServerConnectionString();
                        }
                    )
                    .TrackConfigurationSection(SqlServerMessagingOptions.SectionPath)
            );
        }

        /// <summary>Configures SQL Server message storage with a connection string.</summary>
        /// <param name="connectionString">The SQL Server connection string.</param>
        /// <returns>The setup builder for chaining.</returns>
        /// <exception cref="ArgumentException"><paramref name="connectionString"/> is null or whitespace.</exception>
        public MessagingSetupBuilder UseSqlServer(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);
            return setup.UseSqlServer(options => options.ConnectionString = connectionString);
        }

        /// <summary>Configures SQL Server message storage from a configuration section.</summary>
        /// <param name="configuration">Configuration containing <see cref="SqlServerMessagingOptions"/> values.</param>
        /// <returns>The setup builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is null.</exception>
        public MessagingSetupBuilder UseSqlServer(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);
            return _AddSqlServerStorageCore(setup, services =>
                services
                    .AddOptions<SqlServerMessagingOptions, SqlServerMessagingOptionsValidator>()
                    .BindSection(configuration)
            );
        }

        /// <summary>Configures SQL Server message storage with an options action.</summary>
        /// <param name="configure">Action that configures <see cref="SqlServerMessagingOptions"/>.</param>
        /// <returns>The setup builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is null.</exception>
        public MessagingSetupBuilder UseSqlServer(Action<SqlServerMessagingOptions> configure)
        {
            Argument.IsNotNull(configure);
            return _AddSqlServerStorageCore(setup, services =>
                services.Configure<SqlServerMessagingOptions, SqlServerMessagingOptionsValidator>(configure)
            );
        }

        /// <summary>Configures SQL Server message storage with access to the service provider.</summary>
        /// <param name="configure">
        /// Action that configures <see cref="SqlServerMessagingOptions"/> using resolved services.
        /// </param>
        /// <returns>The setup builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is null.</exception>
        public MessagingSetupBuilder UseSqlServer(Action<SqlServerMessagingOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);
            return _AddSqlServerStorageCore(setup, services =>
                services.Configure<SqlServerMessagingOptions, SqlServerMessagingOptionsValidator>(configure)
            );
        }
    }

    extension(OutboxStorageBuilder outbox)
    {
        /// <summary>
        /// Stores this additional outbox's published rows in SQL Server, binding
        /// <see cref="SqlServerMessagingOptions"/> from the <c>Headless:Messaging:Storage:SqlServer:{name}</c>
        /// configuration section. Named outboxes read only their own sub-section and never inherit values from the
        /// default section.
        /// </summary>
        /// <returns>The messaging setup builder, for chaining.</returns>
        /// <exception cref="InvalidOperationException">This outbox already has a storage.</exception>
        public MessagingSetupBuilder UseSqlServer()
        {
            var sectionPath = ConfigurationPath.Combine(SqlServerMessagingOptions.SectionPath, outbox.Name);
            return AddSqlServerOutboxCore(outbox, options => options.BindSection(sectionPath));
        }

        /// <summary>Stores this additional outbox's published rows in a SQL Server database.</summary>
        /// <param name="connectionString">The connection string of the outbox's database.</param>
        /// <returns>The messaging setup builder, for chaining.</returns>
        /// <exception cref="ArgumentException"><paramref name="connectionString"/> is null or whitespace.</exception>
        /// <exception cref="InvalidOperationException">This outbox already has a storage.</exception>
        public MessagingSetupBuilder UseSqlServer(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);
            return outbox.UseSqlServer(options => options.ConnectionString = connectionString);
        }

        /// <summary>Stores this additional outbox's published rows in SQL Server, configured from a section.</summary>
        /// <param name="configuration">Configuration containing <see cref="SqlServerMessagingOptions"/> values.</param>
        /// <returns>The messaging setup builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is null.</exception>
        /// <exception cref="InvalidOperationException">This outbox already has a storage.</exception>
        public MessagingSetupBuilder UseSqlServer(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);
            return AddSqlServerOutboxCore(outbox, options => options.BindSection(configuration));
        }

        /// <summary>Stores this additional outbox's published rows in SQL Server, configured by a delegate.</summary>
        /// <param name="configure">Action that configures <see cref="SqlServerMessagingOptions"/>.</param>
        /// <returns>The messaging setup builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is null.</exception>
        /// <exception cref="InvalidOperationException">This outbox already has a storage.</exception>
        public MessagingSetupBuilder UseSqlServer(Action<SqlServerMessagingOptions> configure)
        {
            Argument.IsNotNull(configure);
            return AddSqlServerOutboxCore(outbox, options => options.Configure(configure));
        }

        /// <summary>Stores this additional outbox's published rows in SQL Server, configured with resolved services.</summary>
        /// <param name="configure">
        /// Action that configures <see cref="SqlServerMessagingOptions"/> using resolved services.
        /// </param>
        /// <returns>The messaging setup builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is null.</exception>
        /// <exception cref="InvalidOperationException">This outbox already has a storage.</exception>
        public MessagingSetupBuilder UseSqlServer(Action<SqlServerMessagingOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);
            return AddSqlServerOutboxCore(outbox, options => options.Configure<IServiceProvider>(configure));
        }
    }

    /// <summary>
    /// Registers an additional SQL Server outbox whose <see cref="SqlServerMessagingOptions"/> live under the builder's
    /// own options name. The EF-context outbox reuses it with options read from the context.
    /// </summary>
    internal static MessagingSetupBuilder AddSqlServerOutboxCore(
        OutboxStorageBuilder outbox,
        Action<OptionsBuilder<SqlServerMessagingOptions>> configureOptions
    )
    {
        var optionsName = outbox.OptionsName;
        var outboxName = outbox.Name;
        var setup = outbox.UseStorage(serviceProvider =>
        {
            var options = Options.Create(
                serviceProvider.GetRequiredService<IOptionsMonitor<SqlServerMessagingOptions>>().Get(optionsName)
            );
            var storageOptions = serviceProvider.GetRequiredService<IOptions<MessagingStorageOptions>>();
            var tableNames = new RelationalStorageTableNames(SqlServerDialect.Instance, storageOptions);
            // An additional outbox holds published rows only, and its schema is applied by its own runner so an
            // unreachable outbox database never fails the host's startup.
            var initializer = ActivatorUtilities.CreateInstance<OutboxSchemaInitializer>(
                serviceProvider,
                SqlServerMessagingSchemaContribution.CreateOutbox(options.Value, storageOptions.Value),
                tableNames
            );
            var storage = RelationalDataStorage.Create(
                serviceProvider,
                options.Value.ToStorage(),
                tableNames,
                SequentialGuidType.SqlServer,
                holdsReceived: false
            );

            return new MessagingOutbox(outboxName, storage, initializer);
        });

        // The schema is feature-owned and shared by every outbox, so an outbox on SQL Server validates it against
        // SQL Server's rules even when the primary storage is another provider.
        setup.Services.AddOptions<MessagingStorageOptions, SqlServerMessagingStorageOptionsValidator>();
        var optionsBuilder = setup.Services.AddOptions<SqlServerMessagingOptions, SqlServerMessagingOptionsValidator>(
            optionsName
        );
        configureOptions(optionsBuilder);
        // The host's deploy script describes every database the host writes to, so it carries the outbox's steps too;
        // the host's runner only exports them, because the outbox's own runner applies them.
        setup.Services.AddHeadlessSchemaContribution(serviceProvider =>
            SqlServerMessagingSchemaContribution.CreateOutbox(
                serviceProvider.GetRequiredService<IOptionsMonitor<SqlServerMessagingOptions>>().Get(optionsName),
                serviceProvider.GetRequiredService<IOptions<MessagingStorageOptions>>().Value,
                exportOnly: true
            )
        );
        SqlServerMessagingStorageHealthCheck.Add(
            setup.Services,
            SqlServerMessagingStorageHealthCheck.OutboxCheckName(outboxName),
            serviceProvider =>
                serviceProvider.GetRequiredService<IOptionsMonitor<SqlServerMessagingOptions>>().Get(optionsName)
        );

        return setup;
    }

    private static MessagingSetupBuilder _AddSqlServerStorageCore(
        MessagingSetupBuilder setup,
        Action<IServiceCollection> configureOptions
    )
    {
        setup.RegisterExtension(
            new SqlServerMessagesOptionsExtension(
                configureOptions,
                // Bound from configuration or a delegate, so the switch is known only once the provider is built.
                isTransactionalInboxEnabled: sp =>
                    sp.GetRequiredService<IOptions<SqlServerMessagingOptions>>().Value.EnableTransactionalInbox,
                inboxRunnerFactory: _CreateInboxRunner
            )
        );
        return setup;
    }

    private static AdoNetInboxTransactionRunner _CreateInboxRunner(IServiceProvider serviceProvider) =>
        AdoNetInboxTransactionRunner.Create(
            serviceProvider,
            serviceProvider.GetRequiredService<IOptions<SqlServerMessagingOptions>>().Value.CreateConnection,
            static (unitOfWorkFactory, connection, transaction) =>
                unitOfWorkFactory.Enlist((SqlConnection)connection, (SqlTransaction)transaction)
        );

    /// <summary>Registers the SQL Server storage; the raw and EF-context paths differ only in how the inbox runs.</summary>
    /// <param name="configureOptions">Registers <see cref="SqlServerMessagingOptions"/>.</param>
    /// <param name="isTransactionalInboxEnabled">Whether the storage declares the <c>Transactional</c> inbox guarantee.</param>
    /// <param name="inboxRunnerFactory">The attempt runner, or <see langword="null"/> when the path registers none.</param>
    internal sealed class SqlServerMessagesOptionsExtension(
        Action<IServiceCollection> configureOptions,
        Func<IServiceProvider, bool> isTransactionalInboxEnabled,
        Func<IServiceProvider, IInboxTransactionRunner>? inboxRunnerFactory
    ) : IMessagesOptionsExtension
    {
        public void AddServices(IServiceCollection services)
        {
            services.AddSingleton(new MessageStorageMarkerService("SqlServer"));
            services.AddMessagingProviderCapabilities(sp =>
                MessagingProviderCapabilities.Storage(
                    "SqlServer",
                    [MessageLane.Bus, MessageLane.Queue],
                    supportsDelayedScheduling: true,
                    inboxGuarantee: isTransactionalInboxEnabled(sp)
                        ? InboxGuarantee.Transactional
                        : InboxGuarantee.Durable
                )
            );

            if (inboxRunnerFactory is not null)
            {
                services.AddScoped(inboxRunnerFactory);
            }

            // The schema is feature-owned, so this provider only validates it, once, against SQL Server's
            // identifier rules. The EF-context storage path reuses this extension and is validated here too.
            services.AddOptions<MessagingStorageOptions, SqlServerMessagingStorageOptionsValidator>();
            configureOptions(services);
            services.AddSingleton<IStorageTableNames>(sp => new RelationalStorageTableNames(
                SqlServerDialect.Instance,
                sp.GetRequiredService<IOptions<MessagingStorageOptions>>()
            ));
            services.AddSingleton(sp =>
                RelationalDataStorage.Create(
                    sp,
                    sp.GetRequiredService<IOptions<SqlServerMessagingOptions>>().Value.ToStorage(),
                    sp.GetRequiredService<IStorageTableNames>(),
                    SequentialGuidType.SqlServer
                )
            );
            services.AddSingleton<IDataStorage>(sp => sp.GetRequiredService<RelationalDataStorage>());
            services.AddSingleton<IDeliveryCoordinationResolver>(sp => sp.GetRequiredService<RelationalDataStorage>());
            // The messaging tables are applied by the Headless schema runner from this contribution, before the
            // messaging bootstrapper starts; the provider runs no DDL of its own.
            services.AddHeadlessSchemaContribution(sp =>
                SqlServerMessagingSchemaContribution.Create(
                    sp.GetRequiredService<IOptions<SqlServerMessagingOptions>>().Value,
                    sp.GetRequiredService<IOptions<MessagingStorageOptions>>().Value
                )
            );
            SqlServerMessagingStorageHealthCheck.Add(
                services,
                SqlServerMessagingStorageHealthCheck.PrimaryCheckName,
                sp => sp.GetRequiredService<IOptions<SqlServerMessagingOptions>>().Value
            );
        }
    }

    private sealed class SqlServerMessagingStorageOptionsValidator : AbstractValidator<MessagingStorageOptions>
    {
        public SqlServerMessagingStorageOptionsValidator()
        {
            RuleFor(x => x.Schema).IsValidIdentifierFor(StorageProvider.SqlServer);
        }
    }
}
