// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Checks;
using Headless.Sql.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Sql;

/// <summary>
/// Reads the connection registered by <c>AddSqliteSql</c>, so a feature's SQLite provider can reuse it
/// instead of repeating the connection string.
/// </summary>
public static class HeadlessSqliteSharedConnectionExtensions
{
    extension(IServiceProvider services)
    {
        /// <summary>
        /// Returns the connection string of the <see cref="SqliteConnectionFactory"/> registered by
        /// <c>AddSqliteSql</c>.
        /// </summary>
        /// <returns>The shared SQLite connection string.</returns>
        /// <exception cref="InvalidOperationException">
        /// No <see cref="ISqlConnectionFactory"/> is registered, or the registered one is not SQLite's. The
        /// provider check keeps another database's connection string from reaching Microsoft.Data.Sqlite, where it would fail
        /// later with a less useful parse error.
        /// </exception>
        public string GetSqliteConnectionString()
        {
            Argument.IsNotNull(services);

            return services.GetService<ISqlConnectionFactory>() switch
            {
                SqliteConnectionFactory factory => factory.GetConnectionString(),
                null => throw new InvalidOperationException(
                    "No shared SQLite connection is registered. Call "
                        + "services.AddSqliteSql(connectionString) before using the parameterless "
                        + "UseSqlite(), or pass the feature its own connection string."
                ),
                var other => throw new InvalidOperationException(
                    $"The registered {nameof(ISqlConnectionFactory)} is {other.GetType().Name}, not SQLite's "
                        + $"{nameof(SqliteConnectionFactory)}. Call services.AddSqliteSql(connectionString) "
                        + "before using the parameterless UseSqlite(), or pass the feature its own connection "
                        + "string."
                ),
            };
        }

        /// <summary>
        /// Binds <paramref name="options"/> from <paramref name="sectionPath"/> when that section exists in
        /// <see cref="IConfiguration"/>, then falls back to the shared SQLite connection registered by
        /// <c>AddSqliteSql</c> when no connection is configured yet.
        /// </summary>
        /// <typeparam name="TOptions">The provider options type.</typeparam>
        /// <param name="options">The options instance to populate.</param>
        /// <param name="sectionPath">The canonical configuration section path.</param>
        /// <param name="hasConnection">Returns <see langword="true"/> when <paramref name="options"/> already specifies a connection.</param>
        /// <param name="setConnectionString">Assigns the resolved shared connection string onto <paramref name="options"/>.</param>
        [RequiresUnreferencedCode(
            "Binding configuration reflects over the bound type, and trimming can remove the members it sets."
        )]
        [RequiresDynamicCode(
            "Binding configuration to a generic or collection type can require code generated at runtime."
        )]
        public void BindSectionOrSharedSqliteConnection<TOptions>(
            TOptions options,
            string sectionPath,
            Func<TOptions, bool> hasConnection,
            Action<TOptions, string> setConnectionString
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

            if (services.GetService<ISqlConnectionFactory>() is SqliteConnectionFactory factory)
            {
                setConnectionString(options, factory.GetConnectionString());
            }
            else if (!hasSection)
            {
                setConnectionString(options, services.GetSqliteConnectionString());
            }
        }
    }
}
