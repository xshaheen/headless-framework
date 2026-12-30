// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Headless.Tabular.Imports.PostgreSql;
using Headless.Tabular.Storage;
using Headless.UnitOfWork;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Extension = Headless.Tabular.Storage.RelationalTabularProviderExtension<
    Headless.Tabular.Imports.PostgreSql.PostgreSqlTabularOptions,
    Headless.Tabular.Imports.PostgreSql.PostgreSqlTabularOptionsValidator,
    Headless.Tabular.Imports.PostgreSql.PostgreSqlTabularStorageOptionsValidator
>;

namespace Headless.Tabular;

/// <summary>Chooses PostgreSQL as the tabular import-run ledger provider.</summary>
public static class SetupTabularImportsPostgreSql
{
    extension(HeadlessTabularImportsSetupBuilder setup)
    {
        /// <summary>Configures PostgreSQL ledger storage using the connection registered by <c>AddPostgreSqlSql</c>.</summary>
        public HeadlessTabularImportsSetupBuilder UsePostgreSql() =>
            setup.UsePostgreSql(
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

        /// <summary>Stores tabular import runs in the PostgreSQL database named by <paramref name="connectionString" />.</summary>
        public HeadlessTabularImportsSetupBuilder UsePostgreSql(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);
            return setup.UsePostgreSql(options => options.ConnectionString = connectionString);
        }

        /// <summary>Stores tabular import runs in PostgreSQL, binding <see cref="PostgreSqlTabularOptions" /> from <paramref name="configuration" />.</summary>
        public HeadlessTabularImportsSetupBuilder UsePostgreSql(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);
            setup.RegisterExtension(new Extension(_Provider, configuration));
            return setup;
        }

        /// <summary>Stores tabular import runs in PostgreSQL, configured by <paramref name="configure" />.</summary>
        public HeadlessTabularImportsSetupBuilder UsePostgreSql(Action<PostgreSqlTabularOptions> configure)
        {
            Argument.IsNotNull(configure);
            setup.RegisterExtension(new Extension(_Provider, configure));
            return setup;
        }

        /// <summary>Stores tabular import runs in PostgreSQL, configured by <paramref name="configure" /> with service access.</summary>
        public HeadlessTabularImportsSetupBuilder UsePostgreSql(
            Action<PostgreSqlTabularOptions, IServiceProvider> configure
        )
        {
            Argument.IsNotNull(configure);
            setup.RegisterExtension(new Extension(_Provider, configure));
            return setup;
        }
    }

    private static readonly RelationalTabularProvider _Provider = new(
        PostgreSqlDialect.Instance,
        "Headless.Tabular.Imports.PostgreSql",
        static services => services.AddUnitOfWork(),
        PostgreSqlTabularSchemaContribution.Create,
        static (factory, connection, transaction) =>
            factory.Enlist((NpgsqlConnection)connection, (NpgsqlTransaction)transaction)
    );
}
