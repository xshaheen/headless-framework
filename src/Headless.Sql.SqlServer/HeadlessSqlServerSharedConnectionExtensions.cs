// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Checks;
using Headless.Sql.SqlServer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Sql;

/// <summary>
/// Reads the connection registered by <c>AddSqlServerSql</c>, so a feature's SQL Server provider can reuse it
/// instead of repeating the connection string.
/// </summary>
public static class HeadlessSqlServerSharedConnectionExtensions
{
    extension(IServiceProvider services)
    {
        /// <summary>
        /// Returns the connection string of the <see cref="SqlServerConnectionFactory"/> registered by
        /// <c>AddSqlServerSql</c>.
        /// </summary>
        /// <returns>The shared SQL Server connection string.</returns>
        /// <exception cref="InvalidOperationException">
        /// No <see cref="ISqlConnectionFactory"/> is registered, or the registered one is not SQL Server's. The
        /// provider check keeps another database's connection string from reaching SqlClient, where it would fail
        /// later with a less useful parse error.
        /// </exception>
        public string GetSqlServerConnectionString()
        {
            Argument.IsNotNull(services);

            return services.GetService<ISqlConnectionFactory>() switch
            {
                SqlServerConnectionFactory factory => factory.GetConnectionString(),
                null => throw new InvalidOperationException(
                    "No shared SQL Server connection is registered. Call "
                        + "services.AddSqlServerSql(connectionString) before using the parameterless "
                        + "UseSqlServer(), or pass the feature its own connection string."
                ),
                var other => throw new InvalidOperationException(
                    $"The registered {nameof(ISqlConnectionFactory)} is {other.GetType().Name}, not SQL Server's "
                        + $"{nameof(SqlServerConnectionFactory)}. Call services.AddSqlServerSql(connectionString) "
                        + "before using the parameterless UseSqlServer(), or pass the feature its own connection "
                        + "string."
                ),
            };
        }

        /// <summary>
        /// Binds <paramref name="options"/> from <paramref name="sectionPath"/> when that section exists in
        /// <see cref="IConfiguration"/>, then falls back to the shared SQL Server connection registered by
        /// <c>AddSqlServerSql</c> when no connection is configured yet.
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
        public void BindSectionOrSharedSqlServerConnection<TOptions>(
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

            if (services.GetService<ISqlConnectionFactory>() is SqlServerConnectionFactory factory)
            {
                setConnectionString(options, factory.GetConnectionString());
            }
            else if (!hasSection)
            {
                setConnectionString(options, services.GetSqlServerConnectionString());
            }
        }
    }
}
