// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Notifications.SqlServer;
using Headless.Sql;
using Headless.Sql.SqlServer;
using Headless.UnitOfWork;
using Microsoft.Extensions.Configuration;
using Extension = Headless.Notifications.RelationalNotificationsProviderExtension<
    Headless.Notifications.SqlServer.SqlServerNotificationsOptions,
    Headless.Notifications.SqlServer.SqlServerNotificationsOptionsValidator,
    Headless.Notifications.SqlServer.SqlServerNotificationsStorageOptionsValidator
>;

namespace Headless.Notifications;

/// <summary>Chooses SQL Server as the notification send-ledger storage provider.</summary>
public static class SetupNotificationsSqlServer
{
    extension(HeadlessNotificationsSetupBuilder setup)
    {
        /// <summary>
        /// Configures SQL Server ledger storage using the shared connection registered by <c>AddSqlServerSql</c>.
        /// </summary>
        public HeadlessNotificationsSetupBuilder UseSqlServer()
        {
            return setup.UseSqlServer(
                (options, services) => options.ConnectionString = services.GetSqlServerConnectionString()
            );
        }

        /// <summary>Stores notification send-ledger rows in SQL Server using <paramref name="connectionString"/>.</summary>
        /// <exception cref="ArgumentException"><paramref name="connectionString"/> is <see langword="null"/> or white space.</exception>
        public HeadlessNotificationsSetupBuilder UseSqlServer(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);

            return setup.UseSqlServer(options => options.ConnectionString = connectionString);
        }

        /// <summary>Stores notification send-ledger rows in SQL Server, binding options from <paramref name="configuration"/>.</summary>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
        public HeadlessNotificationsSetupBuilder UseSqlServer(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);
            setup.RegisterExtension(new Extension(_Provider, configuration));

            return setup;
        }

        /// <summary>Stores notification send-ledger rows in SQL Server, configured by <paramref name="configure"/>.</summary>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessNotificationsSetupBuilder UseSqlServer(Action<SqlServerNotificationsOptions> configure)
        {
            Argument.IsNotNull(configure);
            setup.RegisterExtension(new Extension(_Provider, configure));

            return setup;
        }

        /// <summary>
        /// Stores notification send-ledger rows in SQL Server, configured by <paramref name="configure"/> with access
        /// to application services.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessNotificationsSetupBuilder UseSqlServer(
            Action<SqlServerNotificationsOptions, IServiceProvider> configure
        )
        {
            Argument.IsNotNull(configure);
            setup.RegisterExtension(new Extension(_Provider, configure));

            return setup;
        }
    }

    private static readonly RelationalNotificationsProvider _Provider = new(
        SqlServerDialect.Instance,
        "Headless.Notifications.SqlServer",
        static services => services.AddUnitOfWork(),
        SqlServerNotificationsSchemaContribution.Create,
        SqlServerNotificationsSchemaContribution.ReferenceSeekSource
    );
}
