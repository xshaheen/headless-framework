// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Checks;
using Headless.Idempotency.Sqlite;
using Headless.Sql;
using Headless.Sql.Sqlite;
using Headless.UnitOfWork;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Extension = Headless.Idempotency.RelationalIdempotencyProviderExtension<
    Headless.Idempotency.Sqlite.SqliteIdempotencyOptions,
    Headless.Idempotency.Sqlite.SqliteIdempotencyOptionsValidator,
    Headless.Idempotency.Sqlite.SqliteIdempotencyStorageOptionsValidator
>;

namespace Headless.Idempotency;

/// <summary>Chooses SQLite as the idempotency provider.</summary>
[PublicAPI]
public static class SetupIdempotencySqlite
{
    extension(HeadlessIdempotencySetupBuilder setup)
    {
        /// <summary>
        /// Configures SQLite storage by binding <see cref="SqliteIdempotencyOptions"/> from the canonical
        /// <see cref="SqliteIdempotencyOptions.SectionPath"/> (<c>Headless:Idempotency:Sqlite</c>) section when
        /// present, and falling back to the connection registered by <c>AddSqliteSql</c> when no connection string is
        /// configured there.
        /// </summary>
        /// <returns>The setup builder for chaining.</returns>
        /// <remarks>
        /// Options resolution throws <see cref="InvalidOperationException"/> when no configuration section is present
        /// and <c>AddSqliteSql</c> was not called or registered another provider's connection.
        /// </remarks>
        public HeadlessIdempotencySetupBuilder UseSqlite()
        {
            setup.RegisterExtension(
                new Extension(
                    _Provider,
                    static (options, services) =>
                    {
                        var section = services
                            .GetService<IConfiguration>()
                            ?.GetSection(SqliteIdempotencyOptions.SectionPath);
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
                    SqliteIdempotencyOptions.SectionPath
                )
            );

            return setup;
        }

        /// <summary>
        /// Stores idempotency records in SQLite, in the database named by <paramref name="connectionString" />.
        /// </summary>
        /// <param name="connectionString">The SQLite connection string.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// The record table is created by <c>resources provision</c> and verified at host start.
        /// An enlisted call is accepted only on a unit whose SQLite connection reaches this same database.
        /// </remarks>
        /// <exception cref="ArgumentException"><paramref name="connectionString" /> is <see langword="null" /> or whitespace.</exception>
        public HeadlessIdempotencySetupBuilder UseSqlite(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);

            return setup.UseSqlite(options => options.ConnectionString = connectionString);
        }

        /// <summary>
        /// Stores idempotency records in SQLite, binding <see cref="SqliteIdempotencyOptions" /> from
        /// <paramref name="configuration" />.
        /// </summary>
        /// <param name="configuration">The configuration section bound to the provider options.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// The record table is created by <c>resources provision</c> and verified at host start.
        /// An enlisted call is accepted only on a unit whose SQLite connection reaches the configured database.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configuration" /> is <see langword="null" />.</exception>
        public HeadlessIdempotencySetupBuilder UseSqlite(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterExtension(new Extension(_Provider, configuration));

            return setup;
        }

        /// <summary>Stores idempotency records in SQLite, configured by <paramref name="configure" />.</summary>
        /// <param name="configure">Delegate that configures the provider options.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// The record table is created by <c>resources provision</c> and verified at host start.
        /// An enlisted call is accepted only on a unit whose SQLite connection reaches the configured database.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
        public HeadlessIdempotencySetupBuilder UseSqlite(Action<SqliteIdempotencyOptions> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new Extension(_Provider, configure));

            return setup;
        }

        /// <summary>
        /// Stores idempotency records in SQLite, configured by <paramref name="configure" /> with access to the
        /// application services.
        /// </summary>
        /// <param name="configure">Delegate that configures the provider options with service resolution.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// The record table is created by <c>resources provision</c> and verified at host start.
        /// An enlisted call is accepted only on a unit whose SQLite connection reaches the configured database.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
        public HeadlessIdempotencySetupBuilder UseSqlite(Action<SqliteIdempotencyOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new Extension(_Provider, configure));

            return setup;
        }
    }

    private static readonly RelationalIdempotencyProvider _Provider = new(
        SqliteDialect.Instance,
        "Headless.Idempotency.Sqlite",
        static (factory, connection, cancellationToken) =>
            factory.BeginAsync((SqliteConnection)connection, cancellationToken),
        static services => services.AddUnitOfWork(),
        SqliteIdempotencySchemaContribution.Create,
        "length",
        EnlistedAdmissionRefusal
    );

    /// <summary>
    /// SQLite has no counter outside the transaction, unlike a PostgreSQL or SQL Server sequence: a generation drawn
    /// inside a caller's unit that then rolls back would be drawn again by the next admission, and an attempt still
    /// holding the rolled-back admission could complete the new attempt's record. Autonomous admissions commit before
    /// they return their generation, so they are safe.
    /// </summary>
    internal const string EnlistedAdmissionRefusal =
        "Headless.Idempotency.Sqlite cannot admit a key inside a caller's unit of work: SQLite has no counter that "
        + "survives the caller's rollback, so a rolled-back admission's generation could be issued again to the next "
        + "attempt. Admit through IIdempotentOperations.AdmitAsync, which commits the admission on its own; the unit "
        + "can still complete, release, fence, or set a recovery point of that admission.";
}
