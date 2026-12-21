// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Sql;
using Headless.Sql.SqlServer;
using Headless.Tabular.SqlServer;
using Headless.Tabular.Storage;
using Headless.UnitOfWork;
using Microsoft.Extensions.Configuration;
using Extension = Headless.Tabular.Storage.RelationalTabularProviderExtension<
    Headless.Tabular.SqlServer.SqlServerTabularOptions,
    Headless.Tabular.SqlServer.SqlServerTabularOptionsValidator,
    Headless.Tabular.SqlServer.SqlServerTabularStorageOptionsValidator
>;

namespace Headless.Tabular;

/// <summary>Chooses SQL Server as the tabular import-run ledger provider.</summary>
[PublicAPI]
public static class SetupTabularSqlServer
{
    extension(HeadlessTabularSetupBuilder setup)
    {
        /// <summary>Configures SQL Server ledger storage using the connection registered by <c>AddSqlServerSql</c>.</summary>
        public HeadlessTabularSetupBuilder UseSqlServer() =>
            setup.UseSqlServer(
                (options, services) => options.ConnectionString = services.GetSqlServerConnectionString()
            );

        /// <summary>Stores tabular import runs in the SQL Server database named by <paramref name="connectionString" />.</summary>
        public HeadlessTabularSetupBuilder UseSqlServer(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);
            return setup.UseSqlServer(options => options.ConnectionString = connectionString);
        }

        /// <summary>Stores tabular import runs in SQL Server, binding <see cref="SqlServerTabularOptions" /> from <paramref name="configuration" />.</summary>
        public HeadlessTabularSetupBuilder UseSqlServer(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);
            setup.RegisterExtension(new Extension(_Provider, configuration));
            return setup;
        }

        /// <summary>Stores tabular import runs in SQL Server, configured by <paramref name="configure" />.</summary>
        public HeadlessTabularSetupBuilder UseSqlServer(Action<SqlServerTabularOptions> configure)
        {
            Argument.IsNotNull(configure);
            setup.RegisterExtension(new Extension(_Provider, configure));
            return setup;
        }

        /// <summary>Stores tabular import runs in SQL Server, configured by <paramref name="configure" /> with service access.</summary>
        public HeadlessTabularSetupBuilder UseSqlServer(Action<SqlServerTabularOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);
            setup.RegisterExtension(new Extension(_Provider, configure));
            return setup;
        }
    }

    private static readonly RelationalTabularProvider _Provider = new(
        SqlServerDialect.Instance,
        "Headless.Tabular.SqlServer",
        static services => services.AddUnitOfWork(),
        SqlServerTabularSchemaContribution.Create
    );
}
