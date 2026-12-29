// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Headless.Checks;
using Microsoft.Data.SqlClient;

namespace Headless.Sql.SqlServer;

/// <summary>The SQL Server dialect: PascalCase names, <c>_BIN2</c> key collation, and a clock variable.</summary>
/// <remarks>
/// <para>
/// <c>SYSUTCDATETIME()</c> is evaluated once when a statement starts, before it waits on any lock, so a statement
/// that decides on the clock never reads it inline: the clock is captured into <c>@now</c> in a statement of its own,
/// after the locking read has waited out any other holder.
/// </para>
/// <para>
/// Row locks on existing rows use <c>UPDLOCK, ROWLOCK</c>, which keeps the lock to the end of the transaction without
/// taking serializable key-range locks. <see cref="SqlLockedRead" /> adds <c>HOLDLOCK</c> only when
/// <see cref="SqlLockedRead.LockAbsentKey" /> is set. Absent-key writes (<see cref="SqlUpsert" />,
/// <see cref="SqlInsertIfAbsent" />, and <see cref="SqlInsertListIfAbsent" />) avoid <c>HOLDLOCK</c> range locks—which
/// deadlock concurrent transactions writing disjoint keys across rollbacks—and instead serialize absent-key inserts
/// through a transaction-owned <c>sp_getapplock</c> hashed from the table, key definition, and key values. Claims and
/// batch deletes skip locked rows with <c>READPAST</c>, plus <c>READCOMMITTEDLOCK</c> so they behave the same whether
/// or not the database runs read committed snapshot isolation (<c>READPAST</c> is refused under a snapshot read, and
/// the hint is the default otherwise).
/// </para>
/// </remarks>
public sealed class SqlServerDialect : ISqlDialect
{
    private const string _Clock = "DECLARE @now datetimeoffset(7) = TODATETIMEOFFSET(SYSUTCDATETIME(), 0);";
    private const string _KeyCollation = "Latin1_General_100_BIN2";
    private const string _SkipLocked = "UPDLOCK, READPAST, ROWLOCK, READCOMMITTEDLOCK";

    private SqlServerDialect() { }

    /// <summary>Gets the dialect. It is stateless.</summary>
    public static SqlServerDialect Instance { get; } = new();

    public string DisplayName => "SQL Server";

    public TimeSpan TimestampPrecision => TimeSpan.FromTicks(1);

    public Type ConnectionType => typeof(SqlConnection);

    public Type TransactionType => typeof(SqlTransaction);

    public DbConnection CreateConnection(string connectionString)
    {
        return new SqlConnection(connectionString);
    }

    public string Name(string pascalName)
    {
        return pascalName;
    }

    public string Quote(string identifier)
    {
        return $"[{identifier.Replace("]", "]]", StringComparison.Ordinal)}]";
    }

    public string Qualify(string schema, string identifier)
    {
        return $"{Quote(schema)}.{Quote(identifier)}";
    }

    public string NextSequenceValue(string qualifiedSequence)
    {
        return $"NEXT VALUE FOR {qualifiedSequence}";
    }

    public string ShiftByDuration(string instant, string parameter, bool subtract = false)
    {
        // One DATEADD per unit: a single DATEADD takes an int, which overflows in nanoseconds after about two seconds
        // and in seconds after about 68 years.
        var sign = subtract ? "-" : "";

        return $"DATEADD(nanosecond, {sign}@{parameter}Nanoseconds, DATEADD(second, {sign}@{parameter}Seconds, DATEADD(day, {sign}@{parameter}Days, {instant})))";
    }

    public string BooleanLiteral(bool value)
    {
        return value ? "1" : "0";
    }

    public string NewGuid()
    {
        return "NEWID()";
    }

    public string ShiftBySeconds(string instant, string seconds)
    {
        return $"DATEADD(second, CONVERT(int, {seconds}), {instant})";
    }

    public string NextChangeMarker(string previous)
    {
        // datetimeoffset(7) counts 100-nanosecond ticks. A CASE rather than GREATEST, which needs SQL Server 2022.
        return $"CASE WHEN {SqlDialectTokens.Now} > {previous} THEN {SqlDialectTokens.Now} ELSE DATEADD(nanosecond, 100, {previous}) END";
    }

    public string Limit(string limitParameter, string? offsetParameter = null)
    {
        return $"OFFSET {(offsetParameter is null ? "0" : "@" + offsetParameter)} ROWS FETCH NEXT @{limitParameter} ROWS ONLY";
    }

    public string LikeIgnoringCase(string expression, string patternParameter)
    {
        return $"{expression} LIKE @{patternParameter} ESCAPE '\\'";
    }

    public string StartsWithOrdinal(string expression, string prefixParameter)
    {
        Argument.IsNotNullOrWhiteSpace(expression);
        Argument.IsNotNullOrWhiteSpace(prefixParameter);

        // COLLATE on the input expression ensures REPLACE runs with binary width-sensitive matching, so fullwidth
        // Unicode wildcard lookalikes (e.g., U+FF05 '％', U+FF3F '＿', U+FF3B '［', U+FF3C '＼') are never folded into
        // escaped ASCII wildcards on a width-insensitive default database collation.
        return $"{expression} COLLATE {_KeyCollation} LIKE "
            + $"REPLACE(REPLACE(REPLACE(REPLACE(CAST(@{prefixParameter} AS nvarchar(max)) COLLATE {_KeyCollation}, N'\\', N'\\\\'), N'%', N'\\%'), N'_', N'\\_'), N'[', N'\\[') + N'%' ESCAPE N'\\'";
    }

    public string JsonText(string jsonExpression, string keyParameter)
    {
        Argument.IsNotNullOrWhiteSpace(jsonExpression);
        Argument.IsNotNullOrWhiteSpace(keyParameter);

        // STRING_ESCAPE(..., 'json') escapes quotes, backslashes, and all 0x00-0x1F control characters so
        // JSON_VALUE never raises error 13607, while COLLATE forces binary width-sensitive matching in REPLACE
        // so restoring '\/' to '/' never folds fullwidth Unicode lookalikes (e.g. U+FF3C / U+FF0F).
        return $"JSON_VALUE({jsonExpression}, N'$.\"' + REPLACE(STRING_ESCAPE(@{keyParameter}, 'json') COLLATE {_KeyCollation}, N'\\/', N'/') + N'\"')";
    }

    public string ReadWithoutWaiting(string table)
    {
        // READPAST is refused under a snapshot read, so READCOMMITTEDLOCK keeps it valid whether or not the database
        // runs read committed snapshot isolation.
        return $"{table} WITH (READPAST, READCOMMITTEDLOCK)";
    }

    public string ReadWithoutHoldingLock(string table)
    {
        // Not READCOMMITTEDLOCK: a database that runs read committed snapshot isolation then reads a row version and does
        // not wait for a writer.
        return $"{table} WITH (READCOMMITTED)";
    }

    public void AddDuration(DbCommand command, string parameter, TimeSpan duration)
    {
        var days = checked((int)(duration.Ticks / TimeSpan.TicksPerDay));
        var ticksWithinDay = duration.Ticks % TimeSpan.TicksPerDay;

        command.Parameters.Add(new SqlParameter(parameter + "Days", SqlDbType.Int) { Value = days });
        command.Parameters.Add(
            new SqlParameter(parameter + "Seconds", SqlDbType.Int)
            {
                Value = (int)(ticksWithinDay / TimeSpan.TicksPerSecond),
            }
        );
        command.Parameters.Add(
            new SqlParameter(parameter + "Nanoseconds", SqlDbType.Int)
            {
                Value = (int)(ticksWithinDay % TimeSpan.TicksPerSecond * 100),
            }
        );
    }

    public void AddParameter(DbCommand command, string parameter, SqlColumnType type, object? value)
    {
        var sqlParameter = type.Kind switch
        {
            // Sized to the column, so the plan is reused across values and the comparison keeps the column's collation.
            SqlColumnKind.KeyText or SqlColumnKind.Text => new SqlParameter(
                parameter,
                SqlDbType.NVarChar,
                type.MaxLength
            ),
            SqlColumnKind.Int16 => new SqlParameter(parameter, SqlDbType.SmallInt),
            SqlColumnKind.Int32 => new SqlParameter(parameter, SqlDbType.Int),
            SqlColumnKind.Int64 => new SqlParameter(parameter, SqlDbType.BigInt),
            SqlColumnKind.Timestamp => new SqlParameter(parameter, SqlDbType.DateTimeOffset),
            SqlColumnKind.Binary => type.MaxLength > 0
                ? new SqlParameter(parameter, SqlDbType.Binary, type.MaxLength)
                : new SqlParameter(parameter, SqlDbType.VarBinary, -1),
            SqlColumnKind.Guid => new SqlParameter(parameter, SqlDbType.UniqueIdentifier),
            SqlColumnKind.Boolean => new SqlParameter(parameter, SqlDbType.Bit),
            SqlColumnKind.Json => new SqlParameter(parameter, SqlDbType.NVarChar, -1),
            _ => throw new ArgumentOutOfRangeException(nameof(type), type.Kind, "Unknown column kind."),
        };

        sqlParameter.Value = value switch
        {
            null => DBNull.Value,
            ReadOnlyMemory<byte> bytes => SqlBinaryValue.ToArray(bytes),
            _ => value,
        };

        command.Parameters.Add(sqlParameter);
    }

    public string KeysetAfter(IReadOnlyList<string> columns, IReadOnlyList<string> parameters)
    {
        // T-SQL has no row-value comparison: (a, b, c) > (x, y, z) expanded.
        var terms = new List<string>(columns.Count);

        for (var i = 0; i < columns.Count; i++)
        {
            var equalities = Enumerable.Range(0, i).Select(j => $"{columns[j]} = @{parameters[j]}");

            terms.Add("(" + string.Join(" AND ", equalities.Append($"{columns[i]} > @{parameters[i]}")) + ")");
        }

        return "(" + string.Join(" OR ", terms) + ")";
    }

    public string InList(string expression, string parameter, SqlColumnType elementType)
    {
        // OPENJSON with a typed WITH clause yields one typed column per element; no table type has to exist first.
        return $"{expression} IN (SELECT [value] FROM OPENJSON(@{parameter}) WITH ([value] {_ListElementType(elementType)} '$'))";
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
        _ListElementType(elementType);

        return new SqlParameter(parameter, SqlDbType.NVarChar, -1)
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
        _ValidateTuples(expressions, elementTypes, static type => _ListElementType(type));
        var columns = string.Join(
            ", ",
            elementTypes.Select(
                (type, i) => string.Create(CultureInfo.InvariantCulture, $"[c{i}] {_ListElementType(type)} '$[{i}]'")
            )
        );
        var matches = string.Join(
            " AND ",
            expressions.Select(
                (expression, i) => string.Create(CultureInfo.InvariantCulture, $"t.[c{i}] = {expression}")
            )
        );

        // T-SQL has no row-value IN, so the row list is read as typed columns and matched with EXISTS.
        return $"EXISTS (SELECT 1 FROM OPENJSON(@{parameter}) WITH ({columns}) AS t WHERE {matches})";
    }

    public IReadOnlyList<DbParameter> CreateTupleListParameters(
        string parameter,
        IReadOnlyList<SqlColumnType> elementTypes,
        IReadOnlyCollection<IReadOnlyList<object>> rows
    )
    {
        _ValidateTupleRows(elementTypes, rows, static type => _ListElementType(type));

        // Each row is a JSON array, read back by position.
        return
        [
            new SqlParameter(parameter, SqlDbType.NVarChar, -1)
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
        // UPDLOCK alone already holds a found row to the end of the transaction; HOLDLOCK adds the absent key's range.
        // FORCESEEK keeps a plan compiled on an almost empty table from scanning rows other transactions hold.
        var hints = statement.LockAbsentKey ? "UPDLOCK, HOLDLOCK, ROWLOCK, FORCESEEK" : "UPDLOCK, ROWLOCK, FORCESEEK";

        return $"""
            SELECT {string.Join(", ", statement.Columns)}
            FROM {statement.Table} WITH ({hints})
            WHERE {_Key(statement.Key, alias: null)}{_And(statement.KeyPredicate)};
            """;
    }

    public string Render(SqlFencedTransition statement)
    {
        var fence = _Clocked(statement.Fence);

        if (statement.Set is null)
        {
            return $"""
                {_Clock}
                SELECT CAST(CASE WHEN EXISTS (
                    SELECT 1 FROM {statement.Table} WHERE {_Key(statement.Key, alias: null)} AND ({fence})
                ) THEN 1 ELSE 0 END AS bit);
                """;
        }

        // The UPDATE is its own guard: its WHERE carries the fence, so the check and the write are one decision. The
        // row stays locked by the preceding locking read, so the final read returns exactly what this batch wrote.
        return $"""
            {_Clock}
            UPDATE {statement.Table}
            SET {_Clocked(statement.Set)}
            WHERE {_Key(statement.Key, alias: null)} AND ({fence});
            {_AppliedAndReturning($"{statement.Table} AS t", statement.Key, statement.Returning)}
            """;
    }

    public string Render(SqlInsertIfAbsent statement)
    {
        var columns = statement.Key.Select(static k => k.Column).Concat(statement.Columns);
        var values = statement.Key.Select(static k => "@" + k.Parameter).Concat(statement.Values.Select(_Clocked));
        var key = _Key(statement.Key, alias: null);
        var predicate = _And(statement.KeyPredicate);
        var returning =
            statement.Returning.Count == 0
                ? ""
                : ", " + string.Join(", ", statement.Returning.Select(static c => "t." + c));
        var lockResource = _KeyLockResource(
            prefix: statement.KeyPredicate is null ? "hf:key:" : "hf:pkey:",
            table: statement.Table,
            keySignature: string.Join(',', statement.Key.Select(static k => k.Column)),
            predicate: statement.KeyPredicate,
            parameters: statement.Key.Select(static k => k.Parameter)
        );

        // Existing rows take only a point UPDLOCK with REPEATABLEREAD (never HOLDLOCK range locks, which deadlock
        // concurrent disjoint-key writers across rollbacks; REPEATABLEREAD also keeps SNAPSHOT callers from aborting
        // with 3960 when a row already exists and prevents SERIALIZABLE range locks). When the row is absent, a
        // per-key transaction-owned sp_getapplock serializes first writers of that exact key without raising a
        // duplicate-key error (which would doom a caller's transaction running with XACT_ABORT ON). Every read is
        // pinned to a seek so a plan compiled on an almost empty table never scans rows other transactions hold.
        return $"""
            DECLARE @now datetimeoffset(7);
            DECLARE @applied bit = 0;
            IF NOT EXISTS (SELECT 1 FROM {statement.Table} WITH (UPDLOCK, ROWLOCK, REPEATABLEREAD, FORCESEEK) WHERE {key}{predicate})
            BEGIN
                {_AcquireAbsentKeyLock(lockResource)}
                IF NOT EXISTS (SELECT 1 FROM {statement.Table} WITH (UPDLOCK, ROWLOCK, REPEATABLEREAD, FORCESEEK) WHERE {key}{predicate})
                BEGIN
                    SET @now = TODATETIMEOFFSET(SYSUTCDATETIME(), 0);
                    INSERT INTO {statement.Table} ({string.Join(", ", columns)})
                    VALUES ({string.Join(", ", values)});
                    SET @applied = 1;
                END;
            END;
            SELECT @applied{returning}
            FROM (SELECT 1 AS one) AS x
            LEFT JOIN {statement.Table} AS t WITH (READCOMMITTEDLOCK, FORCESEEK) ON @applied = 1 AND {_Key(
                statement.Key,
                "t"
            )}{predicate};
            """;
    }

    public string Render(SqlInsertListIfAbsent statement)
    {
        var columns = string.Join(
            ", ",
            statement.SharedKey.Select(static k => k.Column).Append(statement.ListKey.Column)
        );
        var shared = string.Concat(statement.SharedKey.Select(static k => $"@{k.Parameter}, "));
        var sharedKey = string.Concat(statement.SharedKey.Select(static k => $"t.{k.Column} = @{k.Parameter} AND "));

        // OPENJSON text takes the database's default collation, under which DISTINCT would drop a key that differs from
        // another only by case.
        var collation = statement.ListType.Kind is SqlColumnKind.KeyText ? $" COLLATE {_KeyCollation}" : "";

        var keyIndex = $"{statement.KeyIndex.Name}({string.Join(", ", statement.KeyIndex.Columns)})";
        var lockResource = _KeyLockResource(
            prefix: "hf:list:",
            table: statement.Table,
            keySignature: keyIndex,
            predicate: null,
            parameters: statement.SharedKey.Select(static k => k.Parameter)
        );

        // One per-(table, index, shared-key) sp_getapplock serializes concurrent list inserts for the same parent key
        // without taking HOLDLOCK key-range locks that deadlock disjoint parent keys across rollbacks. REPEATABLEREAD
        // keeps SNAPSHOT callers alive when an item already exists and prevents SERIALIZABLE range locks.
        return $"""
            {_AcquireAbsentKeyLock(lockResource)}
            INSERT INTO {statement.Table} ({columns})
            SELECT {shared}item.[value]
            FROM (
                SELECT DISTINCT [value]{collation} AS [value]
                FROM OPENJSON(@{statement.ListKey.Parameter}) WITH ([value] {_ListElementType(statement.ListType)} '$')
            ) AS item
            WHERE NOT EXISTS (
                SELECT 1 FROM {statement.Table} AS t WITH (UPDLOCK, ROWLOCK, REPEATABLEREAD, FORCESEEK({keyIndex}))
                WHERE {sharedKey}t.{statement.ListKey.Column} = item.[value]
            )
            OPTION (LOOP JOIN);
            """;
    }

    public string Render(SqlClaimNext statement)
    {
        // Nothing waits, so the clock can be read first.
        return $"""
            {_Clock}
            WITH candidate AS (
                SELECT TOP ({(statement.BatchSizeParameter is null ? "1" : "@" + statement.BatchSizeParameter)}) *
                FROM {statement.Table} WITH ({(statement.Seek ? "FORCESEEK, " : "")}{_SkipLocked})
                WHERE {_Clocked(statement.Filter)}
                ORDER BY {string.Join(", ", statement.OrderBy)}
            )
            UPDATE candidate
            SET {_Clocked(statement.Set)}
            OUTPUT {string.Join(", ", statement.Returning.Select(static c => "inserted." + c))};
            """;
    }

    public string Render(SqlDeleteBatch statement)
    {
        return $"""
            {_Clock}
            WITH doomed AS (
                SELECT TOP (@{statement.BatchSizeParameter}) *
                FROM {statement.Table} WITH ({(statement.Seek ? "FORCESEEK, " : "")}{_SkipLocked})
                WHERE {_Clocked(statement.Filter)}
            )
            DELETE FROM doomed;
            """;
    }

    public string Render(SqlUpsert statement)
    {
        var columns = statement.Key.Select(static k => k.Column).Concat(statement.Columns);
        var values = statement.Key.Select(static k => "@" + k.Parameter).Concat(statement.Values.Select(_Clocked));
        var key = _Key(statement.Key, alias: null);
        var storedKey = _Key(statement.Key, "stored");
        var guard = statement.Guard is null ? "" : $" AND ({_Stored(_Clocked(statement.Guard))})";
        var returning =
            statement.Returning.Count == 0
                ? ""
                : ", " + string.Join(", ", statement.Returning.Select(static c => "t." + c));
        var lockResource = _KeyLockResource(
            prefix: "hf:key:",
            table: statement.Table,
            keySignature: string.Join(',', statement.Key.Select(static k => k.Column)),
            predicate: null,
            parameters: statement.Key.Select(static k => k.Parameter)
        );

        // Existing rows take only a point UPDLOCK with REPEATABLEREAD (never HOLDLOCK range locks, which deadlock
        // concurrent disjoint-key writers across rollbacks; REPEATABLEREAD also avoids SERIALIZABLE range locks while
        // the UPDATE still runs under the session's isolation so stale SNAPSHOT callers raise 3960 or Refused). When
        // the row is absent, a per-key transaction-owned sp_getapplock serializes concurrent first writers of that
        // exact key before re-checking, so the insert never collides under XACT_ABORT ON. The clock is read after the
        // lock wait on both branches, and every read is pinned to a seek so a plan compiled on an almost empty table
        // never scans rows other transactions hold.
        return $"""
            DECLARE @now datetimeoffset(7);
            DECLARE @outcome smallint = {(int)SqlUpsertOutcome.Refused};
            IF EXISTS (SELECT 1 FROM {statement.Table} WITH (UPDLOCK, ROWLOCK, REPEATABLEREAD, FORCESEEK) WHERE {key})
            BEGIN
                SET @now = TODATETIMEOFFSET(SYSUTCDATETIME(), 0);
                UPDATE stored
                SET {_Stored(_Clocked(statement.Set))}
                FROM {statement.Table} AS stored WITH (FORCESEEK)
                WHERE {storedKey}{guard};
                IF @@ROWCOUNT > 0 SET @outcome = {(int)SqlUpsertOutcome.Updated};
            END
            ELSE
            BEGIN
                {_AcquireAbsentKeyLock(lockResource)}
                IF EXISTS (SELECT 1 FROM {statement.Table} WITH (UPDLOCK, ROWLOCK, REPEATABLEREAD, FORCESEEK) WHERE {key})
                BEGIN
                    SET @now = TODATETIMEOFFSET(SYSUTCDATETIME(), 0);
                    UPDATE stored
                    SET {_Stored(_Clocked(statement.Set))}
                    FROM {statement.Table} AS stored WITH (FORCESEEK)
                    WHERE {storedKey}{guard};
                    IF @@ROWCOUNT > 0 SET @outcome = {(int)SqlUpsertOutcome.Updated};
                END
                ELSE
                BEGIN
                    SET @now = TODATETIMEOFFSET(SYSUTCDATETIME(), 0);
                    INSERT INTO {statement.Table} ({string.Join(", ", columns)})
                    VALUES ({string.Join(", ", values)});
                    SET @outcome = {(int)SqlUpsertOutcome.Inserted};
                END;
            END;
            SELECT @outcome{returning}
            FROM (SELECT 1 AS one) AS x
            LEFT JOIN {statement.Table} AS t WITH (READCOMMITTEDLOCK, FORCESEEK) ON @outcome > 0 AND {_Key(
                statement.Key,
                "t"
            )};
            """;
    }

    public string Render(SqlClockedStatement statement)
    {
        return $"""
            {_Clock}
            {_Clocked(statement.Sql)}
            """;
    }

    public string Render(SqlInsert statement)
    {
        return $"""
            {_Clock}
            INSERT INTO {statement.Table} ({string.Join(", ", statement.Columns)})
            OUTPUT {string.Join(", ", statement.Returning.Select(static c => "inserted." + c))}
            VALUES ({string.Join(", ", statement.Values.Select(_Clocked))});
            """;
    }

    public string Render(SqlLockBatch statement)
    {
        // Nothing waits, so the clock can be read first.
        return $"""
            {_Clock}
            SELECT TOP (@{statement.BatchSizeParameter}) {_Clocked(string.Join(", ", statement.Columns))}
            FROM {statement.Table} WITH ({(statement.Seek ? "FORCESEEK, " : "")}{_SkipLocked})
            WHERE {_Clocked(statement.Filter)}
            ORDER BY {string.Join(", ", statement.OrderBy)};
            """;
    }

    public string Render(SqlTransactionLock statement)
    {
        Argument.IsNotNull(statement);
        Argument.IsNotEmpty(statement.ResourceParameters);

        // A transaction-owned application lock ends with the transaction. The wait is left to the command timeout; a
        // refusal (a deadlock, timeout, or cancelled wait) is raised with a distinct error number so callers and retry
        // loops can classify deadlocks (-3) and lock timeouts (-1) separately from cancelled waits (-2) and generic
        // refusals, and THROW ends the batch so no later name is locked after a refused one.
        var locks = statement.ResourceParameters.Select(static parameter => $"""
            EXEC @lockResult = sp_getapplock @Resource = @{parameter}, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = -1;
            {_ThrowOnAppLockRefusal("@lockResult", "@lockError", "@lockMessage")}
            """
        );

        return "DECLARE @lockResult int, @lockError int, @lockMessage nvarchar(2048);\n" + string.Join('\n', locks);
    }

    public SqlErrorKind Classify(Exception exception)
    {
        if (exception is not SqlException sqlException)
        {
            return SqlErrorKind.None;
        }

        var kind = sqlException.Number switch
        {
            SqlErrorCodes.SqlServer.DuplicateKeyUniqueIndex or SqlErrorCodes.SqlServer.DuplicateKeyUniqueConstraint =>
                SqlErrorKind.UniqueViolation,
            SqlErrorCodes.SqlServer.DeadlockVictim or SqlErrorCodes.SqlServer.ApplicationLockDeadlockVictim =>
                SqlErrorKind.Deadlock,
            SqlErrorCodes.SqlServer.SnapshotUpdateConflict => SqlErrorKind.SerializationConflict,
            2714 or 1913 or 2759 => SqlErrorKind.DuplicateObject,
            SqlErrorCodes.SqlServer.LockTimeout or SqlErrorCodes.SqlServer.ApplicationLockTimeout =>
                SqlErrorKind.LockTimeout,
            SqlErrorCodes.SqlServer.UncommittableTransaction => SqlErrorKind.TransactionAborted,
            _ => SqlErrorKind.None,
        };

        // Number is only the first error. The first error still decides, but a duplicate key reported behind an
        // error this switch does not know is a unique violation all the same.
        return kind is SqlErrorKind.None && RelationalFaults.IsUniqueViolation(sqlException)
            ? SqlErrorKind.UniqueViolation
            : kind;
    }

    private static void _ValidateTuples(
        IReadOnlyList<string> expressions,
        IReadOnlyList<SqlColumnType> elementTypes,
        Action<SqlColumnType> ensureListable
    )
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
            ensureListable(type);
        }
    }

    private static void _ValidateTupleRows(
        IReadOnlyList<SqlColumnType> elementTypes,
        IReadOnlyCollection<IReadOnlyList<object>> rows,
        Action<SqlColumnType> ensureListable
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
            ensureListable(type);
        }

        foreach (var row in rows)
        {
            if (row is null || row.Count != elementTypes.Count || row.Any(static value => value is null))
            {
                throw new ArgumentException("Every tuple row needs one non-null value per element type.", nameof(rows));
            }
        }
    }

    private static string _ListElementType(SqlColumnType elementType)
    {
        return elementType.Kind switch
        {
            SqlColumnKind.KeyText or SqlColumnKind.Text => elementType.MaxLength > 0
                ? string.Create(CultureInfo.InvariantCulture, $"nvarchar({elementType.MaxLength})")
                : "nvarchar(max)",
            SqlColumnKind.Int16 => "smallint",
            SqlColumnKind.Int32 => "int",
            SqlColumnKind.Int64 => "bigint",
            SqlColumnKind.Timestamp => "datetimeoffset(7)",
            SqlColumnKind.Guid => "uniqueidentifier",
            SqlColumnKind.Boolean => "bit",
            SqlColumnKind.Binary or SqlColumnKind.Json => throw new ArgumentException(
                "A list parameter cannot hold binary or JSON values.",
                nameof(elementType)
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(elementType), elementType.Kind, "Unknown column kind."),
        };
    }

    private static string _KeyLockResource(
        string prefix,
        string table,
        string keySignature,
        string? predicate,
        IEnumerable<string> parameters
    )
    {
        var header =
            $"CONVERT(varbinary(max), N'{_EscapeSqlLiteral(table)}') + 0x00000000 + CONVERT(varbinary(max), N'{_EscapeSqlLiteral(keySignature)}') + 0x00000000";

        if (predicate is not null)
        {
            header += $" + CONVERT(varbinary(max), N'{_EscapeSqlLiteral(predicate)}') + 0x00000000";
        }

        var payload = string.Concat(
            parameters.Select(static parameter =>
                $" + CONVERT(binary(4), ISNULL(DATALENGTH(@{parameter}), -1)) + ISNULL(CONVERT(varbinary(max), @{parameter}), 0x)"
            )
        );

        return $"N'{prefix}' + CONVERT(nvarchar(64), HASHBYTES('SHA2_256', {header}{payload}), 2)";
    }

    // Transaction-owned sp_getapplock requires an active transaction (opening one inside the batch would leak it if
    // cancelled under XACT_ABORT OFF). Omitting @LockTimeout honors the session's @@LOCK_TIMEOUT.
    private static string _AcquireAbsentKeyLock(string resourceExpression)
    {
        return $"""
            IF @@TRANCOUNT = 0 THROW 51004, N'This statement requires an active transaction on SQL Server.', 1;
            DECLARE @hfLockResource nvarchar(255) = {resourceExpression};
            DECLARE @hfLockResult int, @hfLockError int, @hfLockMessage nvarchar(2048);
            EXEC @hfLockResult = sp_getapplock @Resource = @hfLockResource, @LockMode = N'Exclusive', @LockOwner = N'Transaction';
            {_ThrowOnAppLockRefusal("@hfLockResult", "@hfLockError", "@hfLockMessage")}
            """;
    }

    private static string _ThrowOnAppLockRefusal(string resultVariable, string errorVariable, string messageVariable)
    {
        return $"IF {resultVariable} < 0 BEGIN SET {errorVariable} = CASE {resultVariable} WHEN -3 THEN {SqlErrorCodes.SqlServer.ApplicationLockDeadlockVictim} WHEN -1 THEN {SqlErrorCodes.SqlServer.ApplicationLockTimeout} WHEN -2 THEN {SqlErrorCodes.SqlServer.ApplicationLockCanceled} ELSE 51000 END; SET {messageVariable} = CASE {resultVariable} WHEN -3 THEN N'The application lock request was chosen as a deadlock victim.' WHEN -1 THEN N'The application lock request timed out.' WHEN -2 THEN N'The application lock request was canceled.' ELSE N'The application lock was not granted.' END; THROW {errorVariable}, {messageVariable}, 1; END;";
    }

    private static string _EscapeSqlLiteral(string value)
    {
        return value.Replace("'", "''", StringComparison.Ordinal);
    }

    private static string _AppliedAndReturning(
        string source,
        IReadOnlyList<SqlKeyColumn> key,
        IReadOnlyList<string> returning
    )
    {
        // @@ROWCOUNT must be read by the very next statement. Inside a transaction the re-read runs under the
        // lock the batch already holds; in autocommit the write has committed and released it.
        var columns = returning.Count == 0 ? "" : ", " + string.Join(", ", returning.Select(static c => "t." + c));

        return $"""
            DECLARE @applied bit = CASE WHEN @@ROWCOUNT > 0 THEN 1 ELSE 0 END;
            SELECT @applied{columns}
            FROM (SELECT 1 AS one) AS x
            LEFT JOIN {source} ON @applied = 1 AND {_Key(key, "t")};
            """;
    }

    private static string _And(string? predicate)
    {
        return predicate is null ? "" : $" AND ({predicate})";
    }

    private static string _Stored(string fragment)
    {
        return fragment.Replace(SqlDialectTokens.Stored, "stored", StringComparison.Ordinal);
    }

    private static string _Clocked(string fragment)
    {
        return fragment.Replace(SqlDialectTokens.Now, "@now", StringComparison.Ordinal);
    }

    private static string _Key(IReadOnlyList<SqlKeyColumn> key, string? alias)
    {
        var prefix = alias is null ? "" : alias + ".";

        return string.Join(" AND ", key.Select(k => $"{prefix}{k.Column} = @{k.Parameter}"));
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

    private static void _WriteElement(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case string text:
                writer.WriteStringValue(text);
                break;
            case Guid id:
                writer.WriteStringValue(id);
                break;
            case DateTimeOffset instant:
                writer.WriteStringValue(instant);
                break;
            case DateTime instant:
                writer.WriteStringValue(instant);
                break;
            case bool flag:
                writer.WriteBooleanValue(flag);
                break;
            case short number:
                writer.WriteNumberValue(number);
                break;
            case int number:
                writer.WriteNumberValue(number);
                break;
            case long number:
                writer.WriteNumberValue(number);
                break;
            case byte number:
                writer.WriteNumberValue(number);
                break;
            case sbyte number:
                writer.WriteNumberValue(number);
                break;
            case ushort number:
                writer.WriteNumberValue(number);
                break;
            case uint number:
                writer.WriteNumberValue(number);
                break;
            case ulong number:
                writer.WriteNumberValue(number);
                break;
            case decimal number:
                writer.WriteNumberValue(number);
                break;
            case double number:
                writer.WriteNumberValue(number);
                break;
            case float number:
                writer.WriteNumberValue(number);
                break;
            default:
                throw new ArgumentException(
                    $"A list parameter cannot hold a {value.GetType().Name} value.",
                    nameof(value)
                );
        }
    }
}
