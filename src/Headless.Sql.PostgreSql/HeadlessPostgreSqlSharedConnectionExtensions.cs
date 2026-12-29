// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Checks;
using Headless.Sql.PostgreSql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Headless.Sql;

/// <summary>
/// Reads the connection registered by <c>AddPostgreSqlSql</c>, so a feature's PostgreSQL provider can reuse it
/// instead of repeating the connection string or opening a second connection pool.
/// </summary>
public static class HeadlessPostgreSqlSharedConnectionExtensions
{
    extension(IServiceProvider services)
    {
        /// <summary>
        /// Returns the connection string of the <see cref="NpgsqlConnectionFactory"/> registered by
        /// <c>AddPostgreSqlSql</c>.
        /// </summary>
        /// <returns>The shared PostgreSQL connection string.</returns>
        /// <exception cref="InvalidOperationException">
        /// No <see cref="ISqlConnectionFactory"/> is registered, the registered one is not PostgreSQL's, or it is
        /// backed by an <see cref="NpgsqlDataSource"/> (which does not expose a reusable credential-bearing connection
        /// string; call <c>GetPostgreSqlDataSourceOrConnectionString()</c> or
        /// <see cref="ISqlConnectionFactory.CreateNewConnectionAsync"/> instead).
        /// </exception>
        public string GetPostgreSqlConnectionString()
        {
            Argument.IsNotNull(services);

            return services.GetService<ISqlConnectionFactory>() switch
            {
                NpgsqlConnectionFactory { DataSource: not null } => throw new InvalidOperationException(
                    $"The registered {nameof(NpgsqlConnectionFactory)} is backed by an {nameof(NpgsqlDataSource)} "
                        + "and does not expose a reusable raw connection string. Call "
                        + "GetPostgreSqlDataSourceOrConnectionString() or "
                        + $"{nameof(ISqlConnectionFactory)}.{nameof(ISqlConnectionFactory.CreateNewConnectionAsync)}() "
                        + "instead."
                ),
                NpgsqlConnectionFactory factory => factory.GetConnectionString(),
                null => throw new InvalidOperationException(
                    "No shared PostgreSQL connection is registered. Call "
                        + "services.AddPostgreSqlSql(connectionString), services.AddPostgreSqlSql(dataSource), or "
                        + "services.AddPostgreSqlSqlFromContainer() before using the parameterless "
                        + "UsePostgreSql(), or pass the feature its own connection string."
                ),
                var other => throw new InvalidOperationException(
                    $"The registered {nameof(ISqlConnectionFactory)} is {other.GetType().Name}, not PostgreSQL's "
                        + $"{nameof(NpgsqlConnectionFactory)}. Call services.AddPostgreSqlSql(connectionString), "
                        + "services.AddPostgreSqlSql(dataSource), or services.AddPostgreSqlSqlFromContainer() "
                        + "before using the parameterless UsePostgreSql(), or pass the feature its own connection "
                        + "string."
                ),
            };
        }

        /// <summary>
        /// Returns either the shared <see cref="NpgsqlDataSource"/> or the shared raw connection string registered by
        /// <c>AddPostgreSqlSql</c>.
        /// </summary>
        /// <returns>
        /// A <see cref="PostgreSqlSharedConnection"/> with either <see cref="PostgreSqlSharedConnection.DataSource"/>
        /// or <see cref="PostgreSqlSharedConnection.ConnectionString"/> populated.
        /// </returns>
        /// <exception cref="InvalidOperationException">
        /// No <see cref="ISqlConnectionFactory"/> is registered, or the registered one is not PostgreSQL's.
        /// </exception>
        public PostgreSqlSharedConnection GetPostgreSqlDataSourceOrConnectionString()
        {
            Argument.IsNotNull(services);

            return services.GetService<ISqlConnectionFactory>() switch
            {
                NpgsqlConnectionFactory { DataSource: { } dataSource } => new PostgreSqlSharedConnection
                {
                    DataSource = dataSource,
                },
                NpgsqlConnectionFactory factory => new PostgreSqlSharedConnection
                {
                    ConnectionString = factory.GetConnectionString(),
                },
                null => throw new InvalidOperationException(
                    "No shared PostgreSQL connection is registered. Call "
                        + "services.AddPostgreSqlSql(connectionString), services.AddPostgreSqlSql(dataSource), or "
                        + "services.AddPostgreSqlSqlFromContainer() before using the parameterless "
                        + "UsePostgreSql(), or pass the feature its own connection string."
                ),
                var other => throw new InvalidOperationException(
                    $"The registered {nameof(ISqlConnectionFactory)} is {other.GetType().Name}, not PostgreSQL's "
                        + $"{nameof(NpgsqlConnectionFactory)}. Call services.AddPostgreSqlSql(connectionString), "
                        + "services.AddPostgreSqlSql(dataSource), or services.AddPostgreSqlSqlFromContainer() "
                        + "before using the parameterless UsePostgreSql(), or pass the feature its own connection "
                        + "string."
                ),
            };
        }

        /// <summary>
        /// Binds <paramref name="options"/> from <paramref name="sectionPath"/> when that section exists in
        /// <see cref="IConfiguration"/>, then falls back to <paramref name="tryResolveFallback"/> or the shared
        /// PostgreSQL connection registered by <c>AddPostgreSqlSql</c> when no connection is configured yet.
        /// </summary>
        /// <typeparam name="TOptions">The provider options type.</typeparam>
        /// <param name="options">The options instance to populate.</param>
        /// <param name="sectionPath">The canonical configuration section path.</param>
        /// <param name="hasConnection">Returns <see langword="true"/> when <paramref name="options"/> already specifies a connection.</param>
        /// <param name="setConnectionString">Assigns the resolved shared connection string onto <paramref name="options"/>.</param>
        /// <param name="setDataSource">
        /// Optional callback that assigns the resolved shared <see cref="NpgsqlDataSource"/> onto
        /// <paramref name="options"/> when <c>AddPostgreSqlSql</c> was registered with a data source.
        /// </param>
        /// <param name="tryResolveFallback">
        /// Optional provider-specific fallback (for example resolving an <c>NpgsqlDataSource</c>) evaluated before the
        /// shared <see cref="NpgsqlConnectionFactory"/>.
        /// </param>
        [RequiresUnreferencedCode(
            "Binding configuration reflects over the bound type, and trimming can remove the members it sets."
        )]
        [RequiresDynamicCode(
            "Binding configuration to a generic or collection type can require code generated at runtime."
        )]
        public void BindSectionOrSharedPostgreSqlConnection<TOptions>(
            TOptions options,
            string sectionPath,
            Func<TOptions, bool> hasConnection,
            Action<TOptions, string> setConnectionString,
            Action<TOptions, NpgsqlDataSource>? setDataSource = null,
            Func<TOptions, IServiceProvider, bool>? tryResolveFallback = null
        )
            where TOptions : class
        {
            Argument.IsNotNull(services);
            Argument.IsNotNull(options);
            Argument.IsNotNullOrWhiteSpace(sectionPath);
            Argument.IsNotNull(hasConnection);
            Argument.IsNotNull(setConnectionString);

            var section = services.GetService<IConfiguration>()?.GetSection(sectionPath);
            var hasSection = section is not null && section.Exists();
            if (hasSection)
            {
                section!.Bind(options);
            }

            if (hasConnection(options))
            {
                return;
            }

            if (tryResolveFallback is not null && tryResolveFallback(options, services))
            {
                return;
            }

            if (services.GetService<ISqlConnectionFactory>() is NpgsqlConnectionFactory factory)
            {
                if (factory.DataSource is { } dataSource)
                {
                    if (setDataSource is not null)
                    {
                        setDataSource(options, dataSource);
                    }
                    else
                    {
                        setConnectionString(options, services.GetPostgreSqlConnectionString());
                    }
                }
                else
                {
                    setConnectionString(options, factory.GetConnectionString());
                }
            }
            else if (!hasSection)
            {
                setConnectionString(options, services.GetPostgreSqlConnectionString());
            }
        }
    }
}
