// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Reflection;
using Xunit;

namespace Headless.Testing.Database.Internal;

internal static class DatabaseResetSupport
{
    private const string _MicrosoftSqlExceptionTypeName = "Microsoft.Data.SqlClient.SqlException";
    private const string _SystemSqlExceptionTypeName = "System.Data.SqlClient.SqlException";
    private const string _MicrosoftSqliteExceptionTypeName = "Microsoft.Data.Sqlite.SqliteException";
    private const string _SystemSqliteExceptionTypeName = "System.Data.SQLite.SQLiteException";

    private static readonly ConcurrentDictionary<Type, PropertyInfo?> _InnerConnectionProperties = new();
    private static readonly ConcurrentDictionary<Type, PropertyInfo?> _SqlErrorsProperties = new();
    private static readonly ConcurrentDictionary<Type, PropertyInfo?> _NumberProperties = new();
    private static readonly ConcurrentDictionary<Type, PropertyInfo?> _SqliteErrorCodeProperties = new();
    private static readonly ConcurrentDictionary<Type, PropertyInfo?> _SystemSqliteErrorCodeProperties = new();

    public static CancellationToken ResolveCancellationToken(CancellationToken cancellationToken)
    {
        if (cancellationToken.CanBeCanceled)
        {
            return cancellationToken;
        }

        return TestContext.Current?.CancellationToken ?? CancellationToken.None;
    }

    public static DatabaseResetEngine ResolveEngine(DbConnection connection, DatabaseResetEngine configuredEngine)
    {
        if (configuredEngine != DatabaseResetEngine.Auto)
        {
            return configuredEngine;
        }

        var detected = _DetectEngine(connection, depth: 0);

        if (detected is not null)
        {
            return detected.Value;
        }

        throw new NotSupportedException(
            $"Could not detect a supported database engine from connection type '{connection.GetType().FullName}'. "
                + $"Supported engines are PostgreSQL, SQL Server, and SQLite. Set {nameof(DatabaseResetOptions)}.{nameof(DatabaseResetOptions.Engine)} "
                + "explicitly when using a custom DbConnection wrapper."
        );
    }

    private static DatabaseResetEngine? _DetectEngine(DbConnection connection, int depth)
    {
        for (var type = connection.GetType(); type is not null && type != typeof(DbConnection); type = type.BaseType)
        {
            var fullName = type.FullName;

            if (fullName is null)
            {
                continue;
            }

            if (
                fullName.StartsWith("Npgsql.", StringComparison.Ordinal)
                || string.Equals(type.Name, "NpgsqlConnection", StringComparison.Ordinal)
            )
            {
                return DatabaseResetEngine.PostgreSql;
            }

            if (
                string.Equals(fullName, "Microsoft.Data.SqlClient.SqlConnection", StringComparison.Ordinal)
                || string.Equals(fullName, "System.Data.SqlClient.SqlConnection", StringComparison.Ordinal)
            )
            {
                return DatabaseResetEngine.SqlServer;
            }

            if (
                string.Equals(fullName, "Microsoft.Data.Sqlite.SqliteConnection", StringComparison.Ordinal)
                || string.Equals(fullName, "System.Data.SQLite.SQLiteConnection", StringComparison.Ordinal)
            )
            {
                return DatabaseResetEngine.Sqlite;
            }
        }

        // Unwrap common decorator/profiler connections (e.g., InnerConnection, WrappedConnection) up to 4 levels deep.
        if (depth < 4)
        {
            var innerProp = _InnerConnectionProperties.GetOrAdd(connection.GetType(), static t =>
                t.GetProperty("InnerConnection", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?? t.GetProperty(
                    "WrappedConnection",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic
                )
            );

            if (innerProp?.GetValue(connection) is DbConnection inner && !ReferenceEquals(inner, connection))
            {
                return _DetectEngine(inner, depth + 1);
            }
        }

        return null;
    }

    public static void ApplyCommandTimeout(DbCommand command, TimeSpan? timeout)
    {
        if (timeout is { } value)
        {
            command.CommandTimeout =
                value.TotalSeconds >= int.MaxValue ? int.MaxValue : Math.Max(1, (int)Math.Ceiling(value.TotalSeconds));
        }
    }

    public static List<DatabaseTable> FilterTables(
        IReadOnlyList<DatabaseTable> discoveredTables,
        DatabaseResetOptions options,
        IReadOnlyList<DatabaseTable> preservedTables,
        StringComparer comparer,
        bool ignoreSchema
    )
    {
        HashSet<string>? includedSchemas =
            !ignoreSchema && options.SchemasToInclude.Count > 0
                ? new HashSet<string>(options.SchemasToInclude, comparer)
                : null;

        HashSet<string>? excludedSchemas =
            !ignoreSchema && options.SchemasToExclude.Count > 0
                ? new HashSet<string>(options.SchemasToExclude, comparer)
                : null;

        var preservedAnySchema = new HashSet<string>(comparer);
        var preservedQualified = new HashSet<(string Schema, string Name)>(new QualifiedTableComparer(comparer));

        foreach (var preserved in preservedTables)
        {
            if (string.IsNullOrWhiteSpace(preserved.Name))
            {
                throw new ArgumentException(
                    "TablesToPreserve cannot contain an uninitialized default DatabaseTable.",
                    nameof(options)
                );
            }

            if (ignoreSchema || preserved.Schema is null)
            {
                preservedAnySchema.Add(preserved.Name);
            }
            else
            {
                preservedQualified.Add((preserved.Schema, preserved.Name));
            }
        }

        var tableFilter = options.TableFilter;
        var result = new List<DatabaseTable>(discoveredTables.Count);

        foreach (var table in discoveredTables)
        {
            if (!ignoreSchema && table.Schema is not null)
            {
                if (excludedSchemas is not null && excludedSchemas.Contains(table.Schema))
                {
                    continue;
                }

                if (includedSchemas is not null && !includedSchemas.Contains(table.Schema))
                {
                    continue;
                }
            }

            if (preservedAnySchema.Contains(table.Name))
            {
                continue;
            }

            if (!ignoreSchema && table.Schema is not null && preservedQualified.Contains((table.Schema, table.Name)))
            {
                continue;
            }

            if (tableFilter is not null && !tableFilter(table))
            {
                continue;
            }

            result.Add(table);
        }

        return result;
    }

    public static bool IsRetryableLockFault(Exception exception)
    {
        if (exception is OperationCanceledException)
        {
            return false;
        }

        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is OperationCanceledException)
            {
                return false;
            }

            if (current is not DbException dbException)
            {
                continue;
            }

            // PostgreSQL 40P01 = deadlock_detected.
            if (string.Equals(dbException.SqlState, "40P01", StringComparison.Ordinal))
            {
                return true;
            }

            var typeName = dbException.GetType().FullName;

            if (
                string.Equals(typeName, _MicrosoftSqlExceptionTypeName, StringComparison.Ordinal)
                || string.Equals(typeName, _SystemSqlExceptionTypeName, StringComparison.Ordinal)
            )
            {
                if (_HasSqlServerDeadlock(dbException))
                {
                    return true;
                }
            }
            else if (string.Equals(typeName, _MicrosoftSqliteExceptionTypeName, StringComparison.Ordinal))
            {
                var errorCode = _ReadIntProperty(dbException, _SqliteErrorCodeProperties, "SqliteErrorCode");

                // 5 = SQLITE_BUSY, 6 = SQLITE_LOCKED.
                if (errorCode is 5 or 6)
                {
                    return true;
                }
            }
            else if (string.Equals(typeName, _SystemSqliteExceptionTypeName, StringComparison.Ordinal))
            {
                var errorCode = _ReadIntProperty(dbException, _SystemSqliteErrorCodeProperties, "ErrorCode");

                // 5 = SQLITE_BUSY, 6 = SQLITE_LOCKED.
                if (errorCode is 5 or 6)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool _HasSqlServerDeadlock(DbException exception)
    {
        // SQL Server error 1205 = transaction was deadlocked on lock resources and chosen as the deadlock victim.
        const int sqlServerDeadlockNumber = 1205;

        if (
            _SqlErrorsProperties.GetOrAdd(exception.GetType(), static t => t.GetProperty("Errors"))?.GetValue(exception)
            is IEnumerable errors
        )
        {
            var sawAny = false;

            foreach (var error in errors)
            {
                if (error is null)
                {
                    continue;
                }

                sawAny = true;

                if (_ReadIntProperty(error, _NumberProperties, "Number") == sqlServerDeadlockNumber)
                {
                    return true;
                }
            }

            if (sawAny)
            {
                return false;
            }
        }

        return _ReadIntProperty(exception, _NumberProperties, "Number") == sqlServerDeadlockNumber;
    }

    private static int? _ReadIntProperty(
        object instance,
        ConcurrentDictionary<Type, PropertyInfo?> cache,
        string propertyName
    )
    {
        return cache
                .GetOrAdd(instance.GetType(), static (t, name) => t.GetProperty(name), propertyName)
                ?.GetValue(instance) as int?;
    }

    private sealed class QualifiedTableComparer(StringComparer comparer)
        : IEqualityComparer<(string Schema, string Name)>
    {
        public bool Equals((string Schema, string Name) x, (string Schema, string Name) y) =>
            comparer.Equals(x.Schema, y.Schema) && comparer.Equals(x.Name, y.Name);

        public int GetHashCode((string Schema, string Name) obj) =>
            HashCode.Combine(comparer.GetHashCode(obj.Schema), comparer.GetHashCode(obj.Name));
    }
}
