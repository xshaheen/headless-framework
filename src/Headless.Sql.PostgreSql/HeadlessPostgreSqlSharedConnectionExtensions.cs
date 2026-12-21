// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Sql.PostgreSql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Sql;

/// <summary>
/// Reads the connection registered by <c>AddPostgreSqlSql</c>, so a feature's PostgreSQL provider can reuse it
/// instead of repeating the connection string.
/// </summary>
[PublicAPI]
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
        /// No <see cref="ISqlConnectionFactory"/> is registered, or the registered one is not PostgreSQL's. The
        /// provider check keeps another database's connection string from reaching Npgsql, where it would fail
        /// later with a less useful parse error.
        /// </exception>
        public string GetPostgreSqlConnectionString()
        {
            Argument.IsNotNull(services);

            return services.GetService<ISqlConnectionFactory>() switch
            {
                NpgsqlConnectionFactory factory => factory.GetConnectionString(),
                null => throw new InvalidOperationException(
                    "No shared PostgreSQL connection is registered. Call "
                        + "services.AddPostgreSqlSql(connectionString) before using the parameterless "
                        + "UsePostgreSql(), or pass the feature its own connection string."
                ),
                var other => throw new InvalidOperationException(
                    $"The registered {nameof(ISqlConnectionFactory)} is {other.GetType().Name}, not PostgreSQL's "
                        + $"{nameof(NpgsqlConnectionFactory)}. Call services.AddPostgreSqlSql(connectionString) "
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
        /// <param name="tryResolveFallback">
        /// Optional provider-specific fallback (for example resolving an <c>NpgsqlDataSource</c>) evaluated before the
        /// shared <see cref="NpgsqlConnectionFactory"/>.
        /// </param>
        public void BindSectionOrSharedPostgreSqlConnection<TOptions>(
            TOptions options,
            string sectionPath,
            Func<TOptions, bool> hasConnection,
            Action<TOptions, string> setConnectionString,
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
                setConnectionString(options, factory.GetConnectionString());
            }
            else if (!hasSection)
            {
                setConnectionString(options, services.GetPostgreSqlConnectionString());
            }
        }
    }
}
