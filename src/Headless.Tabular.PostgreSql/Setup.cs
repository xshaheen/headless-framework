// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Headless.Tabular.PostgreSql;
using Headless.Tabular.Storage;
using Headless.UnitOfWork;
using Microsoft.Extensions.Configuration;
using Extension = Headless.Tabular.Storage.RelationalTabularProviderExtension<
    Headless.Tabular.PostgreSql.PostgreSqlTabularOptions,
    Headless.Tabular.PostgreSql.PostgreSqlTabularOptionsValidator,
    Headless.Tabular.PostgreSql.PostgreSqlTabularStorageOptionsValidator
>;

namespace Headless.Tabular;

/// <summary>Chooses PostgreSQL as the tabular import-run ledger provider.</summary>
[PublicAPI]
public static class SetupTabularPostgreSql
{
    extension(HeadlessTabularSetupBuilder setup)
    {
        /// <summary>Configures PostgreSQL ledger storage using the connection registered by <c>AddPostgreSqlSql</c>.</summary>
        public HeadlessTabularSetupBuilder UsePostgreSql() =>
            setup.UsePostgreSql(
                (options, services) => options.ConnectionString = services.GetPostgreSqlConnectionString()
            );

        /// <summary>Stores tabular import runs in the PostgreSQL database named by <paramref name="connectionString" />.</summary>
        public HeadlessTabularSetupBuilder UsePostgreSql(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);
            return setup.UsePostgreSql(options => options.ConnectionString = connectionString);
        }

        /// <summary>Stores tabular import runs in PostgreSQL, binding <see cref="PostgreSqlTabularOptions" /> from <paramref name="configuration" />.</summary>
        public HeadlessTabularSetupBuilder UsePostgreSql(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);
            setup.RegisterExtension(new Extension(_Provider, configuration));
            return setup;
        }

        /// <summary>Stores tabular import runs in PostgreSQL, configured by <paramref name="configure" />.</summary>
        public HeadlessTabularSetupBuilder UsePostgreSql(Action<PostgreSqlTabularOptions> configure)
        {
            Argument.IsNotNull(configure);
            setup.RegisterExtension(new Extension(_Provider, configure));
            return setup;
        }

        /// <summary>Stores tabular import runs in PostgreSQL, configured by <paramref name="configure" /> with service access.</summary>
        public HeadlessTabularSetupBuilder UsePostgreSql(Action<PostgreSqlTabularOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);
            setup.RegisterExtension(new Extension(_Provider, configure));
            return setup;
        }
    }

    private static readonly RelationalTabularProvider _Provider = new(
        PostgreSqlDialect.Instance,
        "Headless.Tabular.PostgreSql",
        static services => services.AddUnitOfWork(),
        PostgreSqlTabularSchemaContribution.Create
    );
}
