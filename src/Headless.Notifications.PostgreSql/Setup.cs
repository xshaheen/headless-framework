// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Notifications.PostgreSql;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Headless.UnitOfWork;
using Microsoft.Extensions.Configuration;
using Extension = Headless.Notifications.RelationalNotificationsProviderExtension<
    Headless.Notifications.PostgreSql.PostgreSqlNotificationsOptions,
    Headless.Notifications.PostgreSql.PostgreSqlNotificationsOptionsValidator,
    Headless.Notifications.PostgreSql.PostgreSqlNotificationsStorageOptionsValidator
>;

namespace Headless.Notifications;

/// <summary>Chooses PostgreSQL as the notification send-ledger storage provider.</summary>
public static class SetupNotificationsPostgreSql
{
    extension(HeadlessNotificationsSetupBuilder setup)
    {
        /// <summary>
        /// Configures PostgreSQL ledger storage using the shared connection registered by <c>AddPostgreSqlSql</c>.
        /// </summary>
        public HeadlessNotificationsSetupBuilder UsePostgreSql()
        {
            return setup.UsePostgreSql(
                (options, services) =>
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
            );
        }

        /// <summary>Stores notification send-ledger rows in PostgreSQL using <paramref name="connectionString"/>.</summary>
        /// <exception cref="ArgumentException"><paramref name="connectionString"/> is <see langword="null"/> or white space.</exception>
        public HeadlessNotificationsSetupBuilder UsePostgreSql(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);

            return setup.UsePostgreSql(options => options.ConnectionString = connectionString);
        }

        /// <summary>Stores notification send-ledger rows in PostgreSQL, binding options from <paramref name="configuration"/>.</summary>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
        public HeadlessNotificationsSetupBuilder UsePostgreSql(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);
            setup.RegisterExtension(new Extension(_Provider, configuration));

            return setup;
        }

        /// <summary>Stores notification send-ledger rows in PostgreSQL, configured by <paramref name="configure"/>.</summary>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessNotificationsSetupBuilder UsePostgreSql(Action<PostgreSqlNotificationsOptions> configure)
        {
            Argument.IsNotNull(configure);
            setup.RegisterExtension(new Extension(_Provider, configure));

            return setup;
        }

        /// <summary>
        /// Stores notification send-ledger rows in PostgreSQL, configured by <paramref name="configure"/> with access
        /// to application services.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessNotificationsSetupBuilder UsePostgreSql(
            Action<PostgreSqlNotificationsOptions, IServiceProvider> configure
        )
        {
            Argument.IsNotNull(configure);
            setup.RegisterExtension(new Extension(_Provider, configure));

            return setup;
        }
    }

    private static readonly RelationalNotificationsProvider _Provider = new(
        PostgreSqlDialect.Instance,
        "Headless.Notifications.PostgreSql",
        static services => services.AddUnitOfWork(),
        PostgreSqlNotificationsSchemaContribution.Create
    );
}
