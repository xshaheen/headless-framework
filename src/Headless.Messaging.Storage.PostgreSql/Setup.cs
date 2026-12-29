// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.Checks;
using Headless.Hosting.Schema;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Storage.PostgreSql;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Headless.UnitOfWork;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Headless.Messaging;

/// <summary>
/// Extension methods for configuring PostgreSQL as the messaging storage backend.
/// </summary>
[SuppressMessage(
    "Naming",
    "CA1708:Identifiers should differ by more than case",
    Justification = "C# 14 extension member blocks emit compiler-generated marker members differing only by case."
)]
public static class SetupMessagingPostgreSql
{
    extension(MessagingSetupBuilder setup)
    {
        /// <summary>
        /// Configures PostgreSQL storage, binding <see cref="PostgreSqlMessagingOptions"/> from the
        /// <see cref="PostgreSqlMessagingOptions.SectionPath"/> (<c>Headless:Messaging:Storage:PostgreSql</c>)
        /// configuration section when <see cref="IConfiguration"/> is registered and falling back to the connection
        /// registered by <c>AddPostgreSqlSql</c> when neither <see cref="PostgreSqlMessagingOptions.ConnectionString"/>
        /// nor <see cref="PostgreSqlMessagingOptions.DataSource"/> is set.
        /// </summary>
        /// <returns>The setup builder for chaining.</returns>
        /// <remarks>
        /// Options resolution throws <see cref="InvalidOperationException"/> when no connection is configured and
        /// <c>AddPostgreSqlSql</c> was not called or registered another provider's connection.
        /// </remarks>
        public MessagingSetupBuilder UsePostgreSql()
        {
            return _AddPostgreSqlStorageCore(setup, services =>
                services
                    .AddOptions<PostgreSqlMessagingOptions, PostgreSqlMessagingOptionsValidator>()
                    .Configure<IServiceProvider>(
                        (options, serviceProvider) =>
                        {
                            serviceProvider
                                .GetService<IConfiguration>()
                                ?.GetSection(PostgreSqlMessagingOptions.SectionPath)
                                .Bind(options);
                        }
                    )
                    .PostConfigure<IServiceProvider>(
                        static (options, serviceProvider) =>
                        {
                            if (options.DataSource is null && options.ConnectionString is null)
                            {
                                var shared = serviceProvider.GetPostgreSqlDataSourceOrConnectionString();

                                if (shared.DataSource is { } dataSource)
                                {
                                    options.DataSource = dataSource;
                                }
                                else
                                {
                                    options.ConnectionString = shared.ConnectionString;
                                }
                            }
                        }
                    )
                    .TrackConfigurationSection(PostgreSqlMessagingOptions.SectionPath)
            );
        }

        /// <summary>Configures PostgreSQL message storage with a connection string.</summary>
        /// <param name="connectionString">The PostgreSQL connection string.</param>
        /// <returns>The setup builder for chaining.</returns>
        /// <exception cref="ArgumentException"><paramref name="connectionString"/> is null or whitespace.</exception>
        public MessagingSetupBuilder UsePostgreSql(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);
            return setup.UsePostgreSql(options => options.ConnectionString = connectionString);
        }

        /// <summary>Configures PostgreSQL message storage from a configuration section.</summary>
        /// <param name="configuration">
        /// Configuration containing <see cref="PostgreSqlMessagingOptions"/> values.
        /// </param>
        /// <returns>The setup builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is null.</exception>
        public MessagingSetupBuilder UsePostgreSql(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);
            return _AddPostgreSqlStorageCore(setup, services =>
                services
                    .AddOptions<PostgreSqlMessagingOptions, PostgreSqlMessagingOptionsValidator>()
                    .BindSection(configuration)
            );
        }

        /// <summary>Configures PostgreSQL message storage with an options action.</summary>
        /// <param name="configure">Action that configures <see cref="PostgreSqlMessagingOptions"/>.</param>
        /// <returns>The setup builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is null.</exception>
        public MessagingSetupBuilder UsePostgreSql(Action<PostgreSqlMessagingOptions> configure)
        {
            Argument.IsNotNull(configure);
            return _AddPostgreSqlStorageCore(setup, services =>
                services.Configure<PostgreSqlMessagingOptions, PostgreSqlMessagingOptionsValidator>(configure)
            );
        }

        /// <summary>Configures PostgreSQL message storage with access to the service provider.</summary>
        /// <param name="configure">
        /// Action that configures <see cref="PostgreSqlMessagingOptions"/> using resolved services.
        /// </param>
        /// <returns>The setup builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is null.</exception>
        public MessagingSetupBuilder UsePostgreSql(Action<PostgreSqlMessagingOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);
            return _AddPostgreSqlStorageCore(setup, services =>
                services.Configure<PostgreSqlMessagingOptions, PostgreSqlMessagingOptionsValidator>(configure)
            );
        }
    }

    extension(OutboxStorageBuilder outbox)
    {
        /// <summary>
        /// Stores this additional outbox's published rows in PostgreSQL, binding
        /// <see cref="PostgreSqlMessagingOptions"/> from the <c>Headless:Messaging:Storage:PostgreSql:{name}</c>
        /// configuration section. Named outboxes read only their own sub-section and never inherit values from the
        /// default section.
        /// </summary>
        /// <returns>The messaging setup builder, for chaining.</returns>
        /// <exception cref="InvalidOperationException">This outbox already has a storage.</exception>
        public MessagingSetupBuilder UsePostgreSql()
        {
            var sectionPath = ConfigurationPath.Combine(PostgreSqlMessagingOptions.SectionPath, outbox.Name);
            return AddPostgreSqlOutboxCore(outbox, options => options.BindSection(sectionPath));
        }

        /// <summary>Stores this additional outbox's published rows in a PostgreSQL database.</summary>
        /// <param name="connectionString">The connection string of the outbox's database.</param>
        /// <returns>The messaging setup builder, for chaining.</returns>
        /// <exception cref="ArgumentException"><paramref name="connectionString"/> is null or whitespace.</exception>
        /// <exception cref="InvalidOperationException">This outbox already has a storage.</exception>
        public MessagingSetupBuilder UsePostgreSql(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);
            return outbox.UsePostgreSql(options => options.ConnectionString = connectionString);
        }

        /// <summary>Stores this additional outbox's published rows in PostgreSQL, configured from a section.</summary>
        /// <param name="configuration">
        /// Configuration containing <see cref="PostgreSqlMessagingOptions"/> values.
        /// </param>
        /// <returns>The messaging setup builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is null.</exception>
        /// <exception cref="InvalidOperationException">This outbox already has a storage.</exception>
        public MessagingSetupBuilder UsePostgreSql(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);
            return AddPostgreSqlOutboxCore(outbox, options => options.BindSection(configuration));
        }

        /// <summary>Stores this additional outbox's published rows in PostgreSQL, configured by a delegate.</summary>
        /// <param name="configure">Action that configures <see cref="PostgreSqlMessagingOptions"/>.</param>
        /// <returns>The messaging setup builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is null.</exception>
        /// <exception cref="InvalidOperationException">This outbox already has a storage.</exception>
        public MessagingSetupBuilder UsePostgreSql(Action<PostgreSqlMessagingOptions> configure)
        {
            Argument.IsNotNull(configure);
            return AddPostgreSqlOutboxCore(outbox, options => options.Configure(configure));
        }

        /// <summary>Stores this additional outbox's published rows in PostgreSQL, configured with resolved services.</summary>
        /// <param name="configure">
        /// Action that configures <see cref="PostgreSqlMessagingOptions"/> using resolved services.
        /// </param>
        /// <returns>The messaging setup builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is null.</exception>
        /// <exception cref="InvalidOperationException">This outbox already has a storage.</exception>
        public MessagingSetupBuilder UsePostgreSql(Action<PostgreSqlMessagingOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);
            return AddPostgreSqlOutboxCore(outbox, options => options.Configure<IServiceProvider>(configure));
        }
    }

    /// <summary>
    /// Registers an additional PostgreSQL outbox whose <see cref="PostgreSqlMessagingOptions"/> live under the
    /// builder's own options name. The EF-context outbox reuses it with options read from the context.
    /// </summary>
    internal static MessagingSetupBuilder AddPostgreSqlOutboxCore(
        OutboxStorageBuilder outbox,
        Action<OptionsBuilder<PostgreSqlMessagingOptions>> configureOptions
    )
    {
        var optionsName = outbox.OptionsName;
        var outboxName = outbox.Name;
        var setup = outbox.UseStorage(serviceProvider =>
        {
            var options = Options.Create(
                serviceProvider.GetRequiredService<IOptionsMonitor<PostgreSqlMessagingOptions>>().Get(optionsName)
            );
            var storageOptions = serviceProvider.GetRequiredService<IOptions<MessagingStorageOptions>>();
            var tableNames = new RelationalStorageTableNames(PostgreSqlDialect.Instance, storageOptions);
            // An additional outbox holds published rows only, and its schema is applied by its own runner so an
            // unreachable outbox database never fails the host's startup.
            var initializer = ActivatorUtilities.CreateInstance<OutboxSchemaInitializer>(
                serviceProvider,
                PostgreSqlMessagingSchemaContribution.CreateOutbox(options.Value, storageOptions.Value),
                tableNames
            );
            var storage = RelationalDataStorage.Create(
                serviceProvider,
                options.Value.ToStorage(),
                tableNames,
                SequentialGuidType.Version7,
                holdsReceived: false
            );

            return new MessagingOutbox(outboxName, storage, initializer);
        });

        // The schema is feature-owned and shared by every outbox, so an outbox on PostgreSQL validates it against
        // PostgreSQL's rules even when the primary storage is another provider.
        setup.Services.AddOptions<MessagingStorageOptions, PostgreSqlMessagingStorageOptionsValidator>();
        var optionsBuilder = setup.Services.AddOptions<PostgreSqlMessagingOptions, PostgreSqlMessagingOptionsValidator>(
            optionsName
        );
        configureOptions(optionsBuilder);
        // The host's deploy script describes every database the host writes to, so it carries the outbox's steps too;
        // the host's runner only exports them, because the outbox's own runner applies them.
        setup.Services.AddHeadlessSchemaContribution(serviceProvider =>
            PostgreSqlMessagingSchemaContribution.CreateOutbox(
                serviceProvider.GetRequiredService<IOptionsMonitor<PostgreSqlMessagingOptions>>().Get(optionsName),
                serviceProvider.GetRequiredService<IOptions<MessagingStorageOptions>>().Value,
                exportOnly: true
            )
        );
        PostgreSqlMessagingStorageHealthCheck.Add(
            setup.Services,
            PostgreSqlMessagingStorageHealthCheck.OutboxCheckName(outboxName),
            serviceProvider =>
                serviceProvider.GetRequiredService<IOptionsMonitor<PostgreSqlMessagingOptions>>().Get(optionsName)
        );

        return setup;
    }

    private static MessagingSetupBuilder _AddPostgreSqlStorageCore(
        MessagingSetupBuilder setup,
        Action<IServiceCollection> configureOptions
    )
    {
        setup.RegisterExtension(
            new PostgreSqlMessagesOptionsExtension(
                configureOptions,
                // Bound from configuration or a delegate, so the switch is known only once the provider is built.
                isTransactionalInboxEnabled: sp =>
                    sp.GetRequiredService<IOptions<PostgreSqlMessagingOptions>>().Value.EnableTransactionalInbox,
                inboxRunnerFactory: _CreateInboxRunner
            )
        );
        return setup;
    }

    private static AdoNetInboxTransactionRunner _CreateInboxRunner(IServiceProvider serviceProvider) =>
        AdoNetInboxTransactionRunner.Create(
            serviceProvider,
            serviceProvider.GetRequiredService<IOptions<PostgreSqlMessagingOptions>>().Value.CreateConnection,
            static (unitOfWorkFactory, connection, transaction) =>
                unitOfWorkFactory.Enlist((NpgsqlConnection)connection, (NpgsqlTransaction)transaction)
        );

    /// <summary>Registers the PostgreSQL storage; the raw and EF-context paths differ only in how the inbox runs.</summary>
    /// <param name="configureOptions">Registers <see cref="PostgreSqlMessagingOptions"/>.</param>
    /// <param name="isTransactionalInboxEnabled">Whether the storage declares the <c>Transactional</c> inbox guarantee.</param>
    /// <param name="inboxRunnerFactory">The attempt runner, or <see langword="null"/> when the path registers none.</param>
    internal sealed class PostgreSqlMessagesOptionsExtension(
        Action<IServiceCollection> configureOptions,
        Func<IServiceProvider, bool> isTransactionalInboxEnabled,
        Func<IServiceProvider, IInboxTransactionRunner>? inboxRunnerFactory
    ) : IMessagesOptionsExtension
    {
        public void AddServices(IServiceCollection services)
        {
            services.AddSingleton(new MessageStorageMarkerService("PostgreSql"));
            services.AddMessagingProviderCapabilities(sp =>
                MessagingProviderCapabilities.Storage(
                    "PostgreSql",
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

            // The schema is feature-owned, so this provider only validates it, once, against PostgreSQL's
            // identifier rules. The EF-context storage path reuses this extension and is validated here too.
            services.AddOptions<MessagingStorageOptions, PostgreSqlMessagingStorageOptionsValidator>();
            configureOptions(services);
            services.AddSingleton<IStorageTableNames>(sp => new RelationalStorageTableNames(
                PostgreSqlDialect.Instance,
                sp.GetRequiredService<IOptions<MessagingStorageOptions>>()
            ));
            services.AddSingleton(sp =>
                RelationalDataStorage.Create(
                    sp,
                    sp.GetRequiredService<IOptions<PostgreSqlMessagingOptions>>().Value.ToStorage(),
                    sp.GetRequiredService<IStorageTableNames>(),
                    SequentialGuidType.Version7
                )
            );
            services.AddSingleton<IDataStorage>(sp => sp.GetRequiredService<RelationalDataStorage>());
            services.AddSingleton<IDeliveryCoordinationResolver>(sp => sp.GetRequiredService<RelationalDataStorage>());
            // The messaging tables are applied by the Headless schema runner from this contribution, before the
            // messaging bootstrapper starts; the provider runs no DDL of its own.
            services.AddHeadlessSchemaContribution(sp =>
                PostgreSqlMessagingSchemaContribution.Create(
                    sp.GetRequiredService<IOptions<PostgreSqlMessagingOptions>>().Value,
                    sp.GetRequiredService<IOptions<MessagingStorageOptions>>().Value
                )
            );
            PostgreSqlMessagingStorageHealthCheck.Add(
                services,
                PostgreSqlMessagingStorageHealthCheck.PrimaryCheckName,
                sp => sp.GetRequiredService<IOptions<PostgreSqlMessagingOptions>>().Value
            );
        }
    }

    private sealed class PostgreSqlMessagingStorageOptionsValidator : AbstractValidator<MessagingStorageOptions>
    {
        public PostgreSqlMessagingStorageOptionsValidator()
        {
            RuleFor(x => x.Schema).IsValidIdentifierFor(StorageProvider.PostgreSql);
        }
    }
}
