// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Headless.Checks;
using Microsoft.Data.Sqlite;

namespace Headless.Sql.Sqlite;

/// <summary>
/// The SQLite dialect: snake_case names, one database write lock in place of row locks, and instants stored as
/// fixed-width UTC text.
/// </summary>
/// <remarks>
/// <para>
/// SQLite admits one writer per database file and has no row locks, so the dialect's locking shapes rest on that write
/// lock. <c>Microsoft.Data.Sqlite</c> begins every transaction with <c>BEGIN IMMEDIATE</c> unless asked for a deferred
/// one, so a store's transaction holds the write lock from its first statement: every statement in it already runs
/// after any other writer has finished, which is the guarantee a row lock gives on the other engines. The locking read
/// also opens with a no-op write, so a deferred caller transaction takes the write lock there instead of reading first
/// and failing later with <c>SQLITE_BUSY</c> when it upgrades. A claim or batch delete never meets a row another
/// transaction holds, so there is nothing to skip.
/// </para>
/// <para>
/// Instants are stored as text in one fixed shape, <c>yyyy-MM-dd HH:mm:ss.ffffff+00:00</c>, always UTC and always six
/// fractional digits, so text comparison and ordering are instant comparison and ordering, and
/// <c>Microsoft.Data.Sqlite</c> reads the value back as a <see cref="DateTimeOffset" />. A bound instant is converted
/// to UTC and truncated to the microsecond. Duration arithmetic runs on integer microseconds, because SQLite's date
/// functions keep only milliseconds.
/// </para>
/// <para>
/// The database clock is SQLite's <c>'now'</c>, which the engine computes inside the statement from the clock of the
/// host that runs it, at millisecond resolution, and holds fixed for the whole statement. Every process that opens a
/// SQLite file must run on the host that holds it (file locking does not work across a network file system), so they
/// all read the same clock.
/// </para>
/// </remarks>
public sealed class SqliteDialect : ISqlDialect
{
    /// <summary>The engine clock, padded from SQLite's milliseconds to the stored microsecond shape.</summary>
    private const string _Clock = "(strftime('%Y-%m-%d %H:%M:%f', 'now') || '000+00:00')";

    private const string _InstantFormat = "yyyy-MM-dd HH:mm:ss.ffffff";
    private const string _UtcSuffix = "+00:00";

    private SqliteDialect() { }

    /// <summary>Gets the dialect. It is stateless.</summary>
    public static SqliteDialect Instance { get; } = new();

    public string DisplayName => "SQLite";

    public TimeSpan TimestampPrecision => TimeSpan.FromMicroseconds(1);

    public Type ConnectionType => typeof(SqliteConnection);

    public Type TransactionType => typeof(SqliteTransaction);

    public DbConnection CreateConnection(string connectionString)
    {
        return new SqliteConnection(connectionString);
    }

    public string Name(string pascalName)
    {
        // "PK_FencingLeases" -> "pk_fencing_leases": each underscore-separated part converted on its own.
        return string.Join(
            '_',
            pascalName.Split('_').Select(static part => JsonNamingPolicy.SnakeCaseLower.ConvertName(part))
        );
    }

    public string Quote(string identifier)
    {
        return $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    /// <inheritdoc />
    /// <remarks>
    /// SQLite has no schemas (its <c>schema.table</c> names an attached database file), so the schema becomes a
    /// prefix of the name: <c>headless</c> and <c>fencing_leases</c> make <c>"headless_fencing_leases"</c>. Objects
    /// of different schemas still never collide.
    /// </remarks>
    public string Qualify(string schema, string identifier)
    {
        return Quote(QualifiedName(schema, identifier));
    }

    /// <summary>Returns the unquoted name <see cref="Qualify" /> quotes, for DDL that names an index or a constraint.</summary>
    /// <param name="schema">The schema, which becomes the name's prefix.</param>
    /// <param name="identifier">The object's name within the schema.</param>
    public static string QualifiedName(string schema, string identifier)
    {
        return $"{schema}_{identifier}";
    }

    /// <inheritdoc />
    /// <remarks>
    /// SQLite has no sequence objects. <paramref name="qualifiedSequence" /> names a one-row table (<c>id</c> 1 and
    /// <c>value</c>, the last value issued), and the expression reads the value after it. Reading does not advance it:
    /// the DDL of the table that stores the drawn value must add triggers that raise the sequence row to every value
    /// written, which keeps the draw and the advance in one statement under the database write lock. One statement
    /// therefore draws one value, however many rows it writes.
    /// </remarks>
    public string NextSequenceValue(string qualifiedSequence)
    {
        return $"(SELECT value + 1 FROM {qualifiedSequence} WHERE id = 1)";
    }

    public string ShiftByDuration(string instant, string parameter, bool subtract = false)
    {
        return _ShiftMicros(instant, $"{(subtract ? '-' : '+')} @{parameter}");
    }

    public string BooleanLiteral(bool value)
    {
        // Booleans are stored as 0 and 1, the form AddParameter binds.
        return value ? "1" : "0";
    }

    public string NewGuid()
    {
        // A random version-4 identifier in the stored form (upper-case text), drawn again for each row: randomblob and
        // random are not constant within a statement.
        return "(hex(randomblob(4)) || '-' || hex(randomblob(2)) || '-4' || substr(hex(randomblob(2)), 2) || '-' "
            + "|| substr('89AB', 1 + (abs(random()) % 4), 1) || substr(hex(randomblob(2)), 2) || '-' "
            + "|| hex(randomblob(6)))";
    }

    public string ShiftBySeconds(string instant, string seconds)
    {
        return _ShiftMicros(instant, $"+ ({seconds}) * 1000000");
    }

    public string NextChangeMarker(string previous)
    {
        // Instants are fixed-shape UTC text, so text comparison is instant comparison.
        return $"CASE WHEN {SqlDialectTokens.Now} > {previous} THEN {SqlDialectTokens.Now} ELSE {_ShiftMicros(previous, "+ 1")} END";
    }

    public string Limit(string limitParameter, string? offsetParameter = null)
    {
        return offsetParameter is null
            ? $"LIMIT @{limitParameter}"
            : $"LIMIT @{limitParameter} OFFSET @{offsetParameter}";
    }

    /// <inheritdoc />
    /// <remarks>
    /// SQLite's <c>LIKE</c> ignores case for ASCII letters only: without the ICU extension, <c>É</c> does not match
    /// <c>é</c>.
    /// </remarks>
    public string LikeIgnoringCase(string expression, string patternParameter)
    {
        return $"{expression} LIKE @{patternParameter} ESCAPE '\\'";
    }

    public string StartsWithOrdinal(string expression, string prefixParameter)
    {
        Argument.IsNotNullOrWhiteSpace(expression);
        Argument.IsNotNullOrWhiteSpace(prefixParameter);

        // SQLite LIKE ignores ASCII case; BINARY >= + substr keeps exact ordinal matching even on NOCASE columns and
        // lets a default BINARY B-tree index seek from the prefix lower bound.
        return $"({expression} COLLATE BINARY >= @{prefixParameter} AND substr({expression}, 1, length(@{prefixParameter})) = @{prefixParameter})";
    }

    public string JsonText(string jsonExpression, string keyParameter)
    {
        Argument.IsNotNullOrWhiteSpace(jsonExpression);
        Argument.IsNotNullOrWhiteSpace(keyParameter);

        return $"json_extract({jsonExpression}, '$.\"' || replace(replace(@{keyParameter}, '\\', '\\\\'), '\"', '\\\"') || '\"')";
    }

    /// <inheritdoc />
    /// <remarks>
    /// A plain read outside a transaction takes no write lock, so it reads the last committed rows while a writer
    /// holds the database. Under the default rollback journal it can still wait for the instant a writer commits; WAL
    /// mode removes that wait.
    /// </remarks>
    public string ReadWithoutWaiting(string table)
    {
        return table;
    }

    /// <inheritdoc />
    /// <remarks>SQLite locks the whole database, not rows, so no table reference changes what a read holds.</remarks>
    public string ReadWithoutHoldingLock(string table)
    {
        return table;
    }

    public void AddDuration(DbCommand command, string parameter, TimeSpan duration)
    {
        command.Parameters.Add(
            new SqliteParameter(parameter, SqliteType.Integer) { Value = duration.Ticks / TimeSpan.TicksPerMicrosecond }
        );
    }

    public void AddParameter(DbCommand command, string parameter, SqlColumnType type, object? value)
    {
        command.Parameters.Add(
            new SqliteParameter(parameter, _StorageType(type.Kind)) { Value = _ToStorage(value) ?? DBNull.Value }
        );
    }

    public string KeysetAfter(IReadOnlyList<string> columns, IReadOnlyList<string> parameters)
    {
        return $"({string.Join(", ", columns)}) > ({string.Join(", ", parameters.Select(static p => "@" + p))})";
    }

    public string InList(string expression, string parameter, SqlColumnType elementType)
    {
        _EnsureListable(elementType);

        // The list travels as one JSON array; json_each yields its elements already in their stored form.
        return $"{expression} IN (SELECT value FROM json_each(@{parameter}))";
    }

    public void AddListParameter<T>(
        DbCommand command,
        string parameter,
        SqlColumnType elementType,
        IReadOnlyCollection<T> values
    )
    {
        command.Parameters.Add(CreateListParameter(parameter, elementType, values));
    }

    public DbParameter CreateListParameter<T>(
        string parameter,
        SqlColumnType elementType,
        IReadOnlyCollection<T> values
    )
    {
        Argument.IsNotNull(values);
        _EnsureListable(elementType);

        return new SqliteParameter(parameter, SqliteType.Text)
        {
            Value = _Json(writer =>
            {
                foreach (var value in values)
                {
                    _WriteElement(writer, value);
                }
            }),
        };
    }

    public string InTuples(
        IReadOnlyList<string> expressions,
        string parameter,
        IReadOnlyList<SqlColumnType> elementTypes
    )
    {
        _ValidateTuples(expressions, elementTypes);
        var columns = string.Join(
            ", ",
            Enumerable
                .Range(0, elementTypes.Count)
                .Select(i => string.Create(CultureInfo.InvariantCulture, $"value ->> {i}"))
        );

        // Each row is one JSON array read back by position, so a row's values are matched together.
        return $"({string.Join(", ", expressions)}) IN (SELECT {columns} FROM json_each(@{parameter}))";
    }

    public IReadOnlyList<DbParameter> CreateTupleListParameters(
        string parameter,
        IReadOnlyList<SqlColumnType> elementTypes,
        IReadOnlyCollection<IReadOnlyList<object>> rows
    )
    {
        _ValidateTupleRows(elementTypes, rows);

        return
        [
            new SqliteParameter(parameter, SqliteType.Text)
            {
                Value = _Json(writer =>
                {
                    foreach (var row in rows)
                    {
                        writer.WriteStartArray();

                        foreach (var value in row)
                        {
                            _WriteElement(writer, value);
                        }

                        writer.WriteEndArray();
                    }
                }),
            },
        ];
    }

    public string Render(SqlLockedRead statement)
    {
        // The no-op write takes the database write lock now, as the other engines take the row lock here; inside a
        // transaction begun IMMEDIATE (the driver's default) it is already held and this changes nothing.
        var column = statement.Key[0].Column;

        return $"""
            UPDATE {statement.Table} SET {column} = {column} WHERE 0;
            SELECT {string.Join(", ", statement.Columns)}
            FROM {statement.Table}
            WHERE {_Key(statement.Key, alias: null)}{_And(statement.KeyPredicate)};
            """;
    }

    public string Render(SqlFencedTransition statement)
    {
        var fence = _Clocked(statement.Fence);

        if (statement.Set is null)
        {
            return $"""
                SELECT EXISTS (SELECT 1 FROM {statement.Table} WHERE {_Key(statement.Key, alias: null)} AND ({fence}));
                """;
        }

        // The UPDATE is its own guard: its WHERE carries the fence, so the check and the write are one decision on one
        // clock value. changes() in the next statement reports it.
        return $"""
            UPDATE {statement.Table}
            SET {_Clocked(statement.Set)}
            WHERE {_Key(statement.Key, alias: null)} AND ({fence});
            {_AppliedAndReturning(statement.Table, statement.Key, statement.Returning)}
            """;
    }

    public string Render(SqlInsertIfAbsent statement)
    {
        var columns = statement.Key.Select(static k => k.Column).Concat(statement.Columns);
        var values = statement.Key.Select(static k => "@" + k.Parameter).Concat(statement.Values.Select(_Clocked));

        return $"""
            INSERT INTO {statement.Table} ({string.Join(", ", columns)})
            SELECT {string.Join(", ", values)}
            WHERE NOT EXISTS (
                SELECT 1 FROM {statement.Table} WHERE {_Key(statement.Key, alias: null)}{_And(statement.KeyPredicate)}
            );
            {_AppliedAndReturning(statement.Table, statement.Key, statement.Returning, statement.KeyPredicate)}
            """;
    }

    public string Render(SqlInsertListIfAbsent statement)
    {
        _EnsureListable(statement.ListType);
        var columns = string.Join(
            ", ",
            statement.SharedKey.Select(static k => k.Column).Append(statement.ListKey.Column)
        );
        var shared = string.Concat(statement.SharedKey.Select(static k => $"@{k.Parameter}, "));

        // Without a WHERE clause, SQLite parses the ON of an upsert after a SELECT as a join constraint.
        return $"""
            INSERT INTO {statement.Table} ({columns})
            SELECT {shared}item.value
            FROM json_each(@{statement.ListKey.Parameter}) AS item
            WHERE 1
            ON CONFLICT ({columns}) DO NOTHING;
            """;
    }

    public string Render(SqlClaimNext statement)
    {
        var keys = string.Join(", ", statement.KeyColumns);

        return $"""
            UPDATE {statement.Table}
            SET {_Clocked(statement.Set)}
            WHERE ({keys}) IN (
                SELECT {keys}
                FROM {statement.Table}
                WHERE {_Clocked(statement.Filter)}
                ORDER BY {string.Join(", ", statement.OrderBy)}
                LIMIT {(statement.BatchSizeParameter is null ? "1" : "@" + statement.BatchSizeParameter)}
            )
            RETURNING {string.Join(", ", statement.Returning)};
            """;
    }

    public string Render(SqlDeleteBatch statement)
    {
        var keys = string.Join(", ", statement.KeyColumns);

        return $"""
            DELETE FROM {statement.Table}
            WHERE ({keys}) IN (
                SELECT {keys}
                FROM {statement.Table}
                WHERE {_Clocked(statement.Filter)}
                LIMIT @{statement.BatchSizeParameter}
            );
            """;
    }

    public string Render(SqlUpsert statement)
    {
        var columns = statement.Key.Select(static k => k.Column).Concat(statement.Columns);
        var values = statement.Key.Select(static k => "@" + k.Parameter).Concat(statement.Values.Select(_Clocked));
        var guard = statement.Guard is null ? "" : $" AND ({_Stored(_Clocked(statement.Guard))})";
        var returning = statement.Returning.Count == 0 ? "" : ", " + string.Join(", ", statement.Returning);

        // RETURNING cannot tell an upsert's insert from its update, so the two branches are separate statements, each
        // reporting its own outcome, and the decision row is the first row any of them returns: the update's, else the
        // insert's, else the refusal. The write lock the transaction holds keeps another writer out between them.
        return $"""
            UPDATE {statement.Table} AS stored
            SET {_Stored(_Clocked(statement.Set))}
            WHERE {_Key(statement.Key, "stored")}{guard}
            RETURNING {(int)SqlUpsertOutcome.Updated}{returning};
            INSERT INTO {statement.Table} ({string.Join(", ", columns)})
            SELECT {string.Join(", ", values)}
            WHERE NOT EXISTS (SELECT 1 FROM {statement.Table} WHERE {_Key(statement.Key, alias: null)})
            RETURNING {(int)SqlUpsertOutcome.Inserted}{returning};
            SELECT {(int)SqlUpsertOutcome.Refused};
            """;
    }

    public string Render(SqlClockedStatement statement)
    {
        return _Clocked(statement.Sql);
    }

    public string Render(SqlInsert statement)
    {
        return $"""
            INSERT INTO {statement.Table} ({string.Join(", ", statement.Columns)})
            VALUES ({string.Join(", ", statement.Values.Select(_Clocked))})
            RETURNING {string.Join(", ", statement.Returning)};
            """;
    }

    /// <inheritdoc />
    /// <remarks>
    /// SQLite has no row locks, so nothing is skipped: the no-op write takes the database write lock (already held in a
    /// transaction begun <c>IMMEDIATE</c>), which keeps every other writer out until this transaction ends.
    /// </remarks>
    public string Render(SqlLockBatch statement)
    {
        var column = _OrderColumn(statement.OrderBy[0]);

        return $"""
            UPDATE {statement.Table} SET {column} = {column} WHERE 0;
            SELECT {_Clocked(string.Join(", ", statement.Columns))}
            FROM {statement.Table}
            WHERE {_Clocked(statement.Filter)}
            ORDER BY {string.Join(", ", statement.OrderBy)}
            LIMIT @{statement.BatchSizeParameter};
            """;
    }

    /// <inheritdoc />
    /// <remarks>
    /// SQLite has no named locks. A transaction begun <c>IMMEDIATE</c>, the driver's default, already holds the
    /// database write lock, which serializes every holder of every name, so the statement only names the resource. A
    /// deferred transaction gets no lock from it.
    /// </remarks>
    public string Render(SqlTransactionLock statement)
    {
        Argument.IsNotNull(statement);
        Argument.IsNotEmpty(statement.ResourceParameters);

        return $"SELECT {string.Join(", ", statement.ResourceParameters.Select(static parameter => "@" + parameter))} WHERE 0;";
    }

    public SqlErrorKind Classify(Exception exception)
    {
        return exception switch
        {
            SqliteException e => e.SqliteErrorCode switch
            {
                SqliteErrors.Constraint
                    when e.SqliteExtendedErrorCode
                        is SqliteErrors.ConstraintPrimaryKey
                            or SqliteErrors.ConstraintUnique => SqlErrorKind.UniqueViolation,
                // The write lock was taken after this transaction's read snapshot: only a fresh transaction can write.
                SqliteErrors.Busy when e.SqliteExtendedErrorCode == SqliteErrors.BusySnapshot =>
                    SqlErrorKind.SerializationConflict,
                SqliteErrors.Busy or SqliteErrors.Locked => SqlErrorKind.LockTimeout,
                // SQLite reports an existing object only through the message of a generic error.
                SqliteErrors.Error when e.Message.Contains("already exists", StringComparison.Ordinal) =>
                    SqlErrorKind.DuplicateObject,
                _ => SqlErrorKind.None,
            },
            _ when SqliteErrors.IsCompletedTransaction(exception) => SqlErrorKind.TransactionAborted,
            _ => SqlErrorKind.None,
        };
    }

    /// <summary>
    /// Moves an instant in the stored text shape by an integer number of microseconds (<paramref name="delta" /> is a
    /// signed term such as <c>+ @p</c>), through integer microseconds and back. Integer division truncates toward zero,
    /// so a negative total (an instant before 1970) borrows one second for its non-negative fraction.
    /// </summary>
    private static string _ShiftMicros(string instant, string delta)
    {
        var micros =
            $"(unixepoch(substr({instant}, 1, 19)) * 1000000 + CAST(substr({instant}, 21, 6) AS INTEGER) {delta})";

        return $"(strftime('%Y-%m-%d %H:%M:%S', {micros} / 1000000 - ({micros} % 1000000 < 0), 'unixepoch') || '.' || printf('%06d', ({micros} % 1000000 + 1000000) % 1000000) || '{_UtcSuffix}')";
    }

    /// <summary>Converts a bound value to the form its column stores.</summary>
    private static object? _ToStorage(object? value)
    {
        return value switch
        {
            null or DBNull => null,
            DateTimeOffset instant => _Instant(instant),
            // Upper-case text, the form EF Core's SQLite provider writes, so either can read the other's rows.
            Guid id => id.ToString("D").ToUpperInvariant(),
            bool flag => flag ? 1L : 0L,
            ReadOnlyMemory<byte> bytes => SqlBinaryValue.ToArray(bytes),
            _ => value,
        };
    }

    private static string _Instant(DateTimeOffset instant)
    {
        return instant.UtcDateTime.ToString(_InstantFormat, CultureInfo.InvariantCulture) + _UtcSuffix;
    }

    private static void _WriteElement(Utf8JsonWriter writer, object? value)
    {
        switch (_ToStorage(value))
        {
            case string text:
                writer.WriteStringValue(text);

                break;
            case long number:
                writer.WriteNumberValue(number);

                break;
            case int number:
                writer.WriteNumberValue(number);

                break;
            case short number:
                writer.WriteNumberValue(number);

                break;
            case var other:
                throw new ArgumentException(
                    $"A list parameter cannot hold a {other?.GetType().Name ?? "null"} value.",
                    nameof(value)
                );
        }
    }

    private static string _Json(Action<Utf8JsonWriter> writeElements)
    {
        var buffer = new ArrayBufferWriter<byte>();

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            writeElements(writer);
            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static SqliteType _StorageType(SqlColumnKind kind)
    {
        return kind switch
        {
            SqlColumnKind.KeyText
            or SqlColumnKind.Text
            or SqlColumnKind.Timestamp
            or SqlColumnKind.Guid
            or SqlColumnKind.Json => SqliteType.Text,
            SqlColumnKind.Int16 or SqlColumnKind.Int32 or SqlColumnKind.Int64 or SqlColumnKind.Boolean =>
                SqliteType.Integer,
            SqlColumnKind.Binary => SqliteType.Blob,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown column kind."),
        };
    }

    private static string _AppliedAndReturning(
        string table,
        IReadOnlyList<SqlKeyColumn> key,
        IReadOnlyList<string> returning,
        string? keyPredicate = null
    )
    {
        // changes() reports the statement before this one. The re-read runs under the write lock the batch holds.
        var columns = returning.Count == 0 ? "" : ", " + string.Join(", ", returning.Select(static c => "t." + c));

        return $"""
            SELECT changes() > 0{columns}
            FROM (SELECT 1) AS x
            LEFT JOIN {table} AS t ON changes() > 0 AND {_Key(key, "t")}{_And(keyPredicate)};
            """;
    }

    private static string _And(string? predicate)
    {
        return predicate is null ? "" : $" AND ({predicate})";
    }

    private static string _OrderColumn(string orderBy)
    {
        // An ORDER BY entry may carry a direction; the no-op write needs the bare column.
        foreach (var direction in (string[])[" ASC", " DESC"])
        {
            if (orderBy.EndsWith(direction, StringComparison.OrdinalIgnoreCase))
            {
                return orderBy[..^direction.Length].TrimEnd();
            }
        }

        return orderBy;
    }

    private static string _Clocked(string fragment)
    {
        return fragment.Replace(SqlDialectTokens.Now, _Clock, StringComparison.Ordinal);
    }

    private static string _Stored(string fragment)
    {
        return fragment.Replace(SqlDialectTokens.Stored, "stored", StringComparison.Ordinal);
    }

    private static string _Key(IReadOnlyList<SqlKeyColumn> key, string? alias)
    {
        var prefix = alias is null ? "" : alias + ".";

        return string.Join(" AND ", key.Select(k => $"{prefix}{k.Column} = @{k.Parameter}"));
    }

    private static void _EnsureListable(SqlColumnType elementType)
    {
        if (elementType.Kind is SqlColumnKind.Binary or SqlColumnKind.Json)
        {
            throw new ArgumentException("A list parameter cannot hold binary or JSON values.", nameof(elementType));
        }
    }

    private static void _ValidateTuples(IReadOnlyList<string> expressions, IReadOnlyList<SqlColumnType> elementTypes)
    {
        if (expressions.Count < 2 || expressions.Count != elementTypes.Count)
        {
            throw new ArgumentException(
                "A tuple list needs at least two expressions and one element type per expression.",
                nameof(elementTypes)
            );
        }

        foreach (var type in elementTypes)
        {
            _EnsureListable(type);
        }
    }

    private static void _ValidateTupleRows(
        IReadOnlyList<SqlColumnType> elementTypes,
        IReadOnlyCollection<IReadOnlyList<object>> rows
    )
    {
        Argument.IsNotNull(elementTypes);
        Argument.IsNotNull(rows);

        if (elementTypes.Count < 2)
        {
            throw new ArgumentException("A tuple list needs at least two element types.", nameof(elementTypes));
        }

        foreach (var type in elementTypes)
        {
            _EnsureListable(type);
        }

        foreach (var row in rows)
        {
            if (row is null || row.Count != elementTypes.Count || row.Any(static value => value is null))
            {
                throw new ArgumentException("Every tuple row needs one non-null value per element type.", nameof(rows));
            }
        }
    }
}
