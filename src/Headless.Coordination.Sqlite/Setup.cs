// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Coordination.Sqlite;
using Headless.Sql;
using Headless.Sql.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Extension = Headless.Coordination.RelationalCoordinationProviderExtension<
    Headless.Coordination.Sqlite.SqliteCoordinationOptions,
    Headless.Coordination.Sqlite.SqliteCoordinationOptionsValidator,
    Headless.Coordination.Sqlite.SqliteCoordinationStorageOptionsValidator
>;

namespace Headless.Coordination;

/// <summary>
/// Extension members on <see cref="HeadlessCoordinationSetupBuilder"/> for selecting SQLite as the
/// coordination backing store.
/// </summary>
[PublicAPI]
public static class SetupCoordinationSqlite
{
    extension(HeadlessCoordinationSetupBuilder setup)
    {
        /// <summary>
        /// Configures SQLite storage by binding <see cref="SqliteCoordinationOptions"/> from the canonical
        /// <see cref="SqliteCoordinationOptions.SectionPath"/> (<c>Headless:Coordination:Sqlite</c>) section when
        /// present, and falling back to the connection registered by <c>AddSqliteSql</c> when no connection string is
        /// configured there.
        /// </summary>
        /// <returns>The setup builder for chaining.</returns>
        /// <remarks>
        /// Options resolution throws <see cref="InvalidOperationException"/> when no configuration section is present
        /// and <c>AddSqliteSql</c> was not called or registered another provider's connection.
        /// </remarks>
        public HeadlessCoordinationSetupBuilder UseSqlite()
        {
            setup.RegisterExtension(
                new Extension(
                    _Provider,
                    static (options, services) =>
                    {
                        var section = services
                            .GetService<IConfiguration>()
                            ?.GetSection(SqliteCoordinationOptions.SectionPath);
                        var hasSection = section is not null && section.Exists();
                        if (hasSection)
                        {
                            section!.Bind(options);
                        }

                        if (string.IsNullOrWhiteSpace(options.ConnectionString))
                        {
                            if (services.GetService<ISqlConnectionFactory>() is SqliteConnectionFactory factory)
                            {
                                options.ConnectionString = factory.GetConnectionString();
                            }
                            else if (!hasSection)
                            {
                                options.ConnectionString = services.GetSqliteConnectionString();
                            }
                        }
                    },
                    SqliteCoordinationOptions.SectionPath
                )
            );

            return setup;
        }

        /// <summary>
        /// Selects SQLite as the coordination backing store using the supplied connection string.
        /// </summary>
        /// <param name="connectionString">The SQLite connection string. Must not be null, empty, or whitespace.</param>
        /// <returns>The same builder for chaining.</returns>
        /// <exception cref="ArgumentException">Thrown when <paramref name="connectionString"/> is empty or whitespace.</exception>
        public HeadlessCoordinationSetupBuilder UseSqlite(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);

            return setup.UseSqlite(options => options.ConnectionString = connectionString);
        }

        /// <summary>
        /// Selects SQLite as the coordination backing store, binding
        /// <see cref="SqliteCoordinationOptions"/> from the supplied <see cref="IConfiguration"/> section.
        /// </summary>
        /// <param name="configuration">The configuration section to bind provider options from.</param>
        /// <returns>The same builder for chaining.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="configuration"/> is <see langword="null"/>.</exception>
        public HeadlessCoordinationSetupBuilder UseSqlite(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterExtension(new Extension(_Provider, configuration));

            return setup;
        }

        /// <summary>
        /// Selects SQLite as the coordination backing store using the supplied options delegate.
        /// </summary>
        /// <param name="configure">Delegate that configures <see cref="SqliteCoordinationOptions"/>.</param>
        /// <returns>The same builder for chaining.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessCoordinationSetupBuilder UseSqlite(Action<SqliteCoordinationOptions> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new Extension(_Provider, configure));

            return setup;
        }

        /// <summary>
        /// Selects SQLite as the coordination backing store using the supplied options delegate with
        /// access to the DI container.
        /// </summary>
        /// <param name="configure">Delegate that configures <see cref="SqliteCoordinationOptions"/> with service-provider access.</param>
        /// <returns>The same builder for chaining.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessCoordinationSetupBuilder UseSqlite(Action<SqliteCoordinationOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new Extension(_Provider, configure));

            return setup;
        }
    }

    private static readonly RelationalCoordinationProvider<SqliteCoordinationOptions> _Provider = new(
        "Sqlite",
        SqliteDialect.Instance,
        static options => SqliteDialect.Instance.CreateConnection(options.ConnectionString),
        SqliteMembershipSchemaContribution.Create
    );
}
