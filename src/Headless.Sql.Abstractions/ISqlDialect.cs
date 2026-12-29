// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Runtime.InteropServices;

namespace Headless.Sql;

#pragma warning disable CA1720 // Fix would make it worse: these members name SQL storage widths, and a name other than Int16/32/64 would hide which width each maps to.

/// <summary>
/// Everything a relational store needs to know about one database engine, so the store itself is written once:
/// identifier naming and quoting, parameters, time arithmetic, the statement shapes that lock, fence, claim, and
/// purge rows, and error classification. Schema objects are not its concern: each feature contributes its DDL to the
/// schema runner.
/// </summary>
/// <remarks>
/// <para>
/// Statement fragments a store hands to the dialect name columns unqualified and write the database clock as
/// <see cref="SqlDialectTokens.Now" />. A locked read, fenced transition, claim, and batch lock read that clock only
/// after the rows they decide on are locked. <see cref="SqlUpsert" /> and <see cref="SqlInsertIfAbsent" /> may read it
/// before waiting on a concurrent writer of the same key, so a value they stamp can be early by that wait: decide a
/// lease or a due time with a locked read followed by a fenced transition, never with an upsert guard that compares
/// against the clock.
/// </para>
/// <para>
/// No rendered statement uses <c>TRY/CATCH</c> or a session <c>SET</c>, and no statement can
/// raise a duplicate-key error on the key it guards: a store runs them inside a caller's transaction, where a caught
/// error could still doom the transaction and a <c>SET</c> would outlive the statement.
/// </para>
/// </remarks>
public interface ISqlDialect
{
    /// <summary>Gets the engine's display name, for messages.</summary>
    string DisplayName { get; }

    /// <summary>Gets the finest instant the engine stores; coarser engines round every stored instant to it.</summary>
    TimeSpan TimestampPrecision { get; }

    /// <summary>Gets the connection type the dialect's statements and parameters are written for.</summary>
    Type ConnectionType { get; }

    /// <summary>Gets the transaction type an enlisted statement must run under.</summary>
    Type TransactionType { get; }

    /// <summary>Creates an unopened connection of <see cref="ConnectionType" />.</summary>
    DbConnection CreateConnection(string connectionString);

    /// <summary>Returns an identifier in the engine's naming convention (snake_case or PascalCase).</summary>
    /// <param name="pascalName">The name in PascalCase; underscores separate prefixes such as <c>PK_</c>.</param>
    string Name(string pascalName);

    /// <summary>Quotes an identifier already in the engine's naming convention.</summary>
    string Quote(string identifier);

    /// <summary>Returns the quoted, schema-qualified name of a table or sequence.</summary>
    string Qualify(string schema, string identifier);

    /// <summary>Returns an expression that draws the next value of <paramref name="qualifiedSequence" />.</summary>
    string NextSequenceValue(string qualifiedSequence);

    /// <summary>
    /// Returns the literal of <paramref name="value" /> that compares with a boolean column: <c>TRUE</c> or
    /// <c>FALSE</c> on PostgreSQL, <c>1</c> or <c>0</c> on SQL Server.
    /// </summary>
    /// <remarks>
    /// A literal rather than a parameter, so a filtered index whose filter names the same literal stays usable: SQL
    /// Server never matches a parameterized predicate to an index filter.
    /// </remarks>
    string BooleanLiteral(bool value);

    /// <summary>Returns an expression that draws a new random <see cref="SqlColumnKind.Guid" /> for each row it is evaluated for.</summary>
    string NewGuid();

    /// <summary>
    /// Returns <paramref name="instant" /> moved forward by <paramref name="seconds" />, an integer expression such as
    /// a column, which must fit a 32-bit integer.
    /// </summary>
    string ShiftBySeconds(string instant, string seconds);

    /// <summary>
    /// Returns the next change marker of a row whose current marker is <paramref name="previous" />, a timestamp
    /// expression such as a column: the database clock (<see cref="SqlDialectTokens.Now" />), or
    /// <paramref name="previous" /> moved forward by <see cref="TimestampPrecision" /> when the clock has not passed it.
    /// Successive writes of one row therefore get strictly increasing markers, even within one clock tick or after the
    /// clock steps back.
    /// </summary>
    string NextChangeMarker(string previous);

    /// <summary>
    /// Returns the clause that follows an <c>ORDER BY</c> and keeps at most <c>@</c><paramref name="limitParameter" />
    /// rows, after skipping <c>@</c><paramref name="offsetParameter" /> rows when one is given.
    /// </summary>
    /// <remarks>The statement must order its rows: SQL Server accepts the clause only after an <c>ORDER BY</c>.</remarks>
    string Limit(string limitParameter, string? offsetParameter = null);

    /// <summary>
    /// Returns a predicate that <paramref name="expression" /> matches the <c>LIKE</c> pattern bound under
    /// <paramref name="patternParameter" />, whose escape character is a backslash, without regard to case.
    /// </summary>
    /// <remarks>
    /// PostgreSQL matches with <c>ILIKE</c>. SQL Server's <c>LIKE</c> follows the column's collation, which ignores case
    /// under the default collations.
    /// </remarks>
    string LikeIgnoringCase(string expression, string patternParameter);

    /// <summary>
    /// Returns a predicate that <paramref name="expression" /> starts with the literal text bound under
    /// <c>@</c><paramref name="prefixParameter" />, compared ordinally (case-sensitively, without wildcard
    /// interpretation).
    /// </summary>
    /// <remarks>
    /// Bind the raw prefix string, never a <c>LIKE</c> pattern. PostgreSQL uses <c>starts_with</c>, SQL Server
    /// escapes wildcards under <c>Latin1_General_100_BIN2</c> <c>LIKE</c>, and SQLite compares with <c>BINARY</c>
    /// range and <c>substr</c> because SQLite's <c>LIKE</c> ignores ASCII case.
    /// </remarks>
    string StartsWithOrdinal(string expression, string prefixParameter);

    /// <summary>
    /// Returns an expression that extracts the text value stored under the top-level JSON key bound at
    /// <c>@</c><paramref name="keyParameter" /> from <paramref name="jsonExpression" />, or <c>NULL</c> when the key
    /// or JSON document is absent.
    /// </summary>
    /// <remarks>
    /// On SQL Server, <c>JSON_VALUE</c> returns <c>nvarchar(4000)</c> and evaluates to <c>NULL</c> for values longer
    /// than 4,000 characters. PostgreSQL (<c>jsonb_extract_path_text</c>) and SQLite (<c>json_extract</c>) have no
    /// 4,000-character ceiling.
    /// </remarks>
    string JsonText(string jsonExpression, string keyParameter);

    /// <summary>
    /// Returns a reference to <paramref name="table" /> for a plain read, such as a dashboard query, that never waits on
    /// a row another transaction has locked.
    /// </summary>
    /// <remarks>
    /// PostgreSQL never blocks a plain read and returns a locked row as last committed. SQL Server skips a locked row
    /// (<c>READPAST</c>), with or without read committed snapshot isolation, so the read can miss a row being written.
    /// </remarks>
    string ReadWithoutWaiting(string table);

    /// <summary>
    /// Returns a reference to <paramref name="table" /> for a plain read that keeps no lock after the statement, whatever the
    /// transaction's isolation level. Use it to look at a row before you lock other rows, then check the row again under
    /// its own lock.
    /// </summary>
    /// <remarks>
    /// PostgreSQL never locks a row for a plain read. SQL Server keeps a shared lock until the transaction ends at repeatable
    /// read and serializable, which this read opts out of (<c>READCOMMITTED</c>). The read can still wait for a row another
    /// transaction has locked, and it is not repeatable.
    /// </remarks>
    string ReadWithoutHoldingLock(string table);

    /// <summary>
    /// Returns <paramref name="instant" /> moved by the duration bound with <see cref="AddDuration" /> under
    /// <paramref name="parameter" />, backward when <paramref name="subtract" /> is set.
    /// </summary>
    string ShiftByDuration(string instant, string parameter, bool subtract = false);

    /// <summary>Binds a duration for <see cref="ShiftByDuration" />, without overflow for any <see cref="TimeSpan" />.</summary>
    void AddDuration(DbCommand command, string parameter, TimeSpan duration);

    /// <summary>Binds a value typed for its column, so comparisons use the column's collation and indexes.</summary>
    /// <remarks>
    /// A <see cref="ReadOnlyMemory{T}" /> of <see cref="byte" /> is bound without a copy when the engine allows it, so
    /// its bytes must stay unchanged until the command has run.
    /// </remarks>
    void AddParameter(DbCommand command, string parameter, SqlColumnType type, object? value);

    /// <summary>Returns a keyset predicate: the row's <paramref name="columns" /> tuple sorts after the parameters.</summary>
    string KeysetAfter(IReadOnlyList<string> columns, IReadOnlyList<string> parameters);

    /// <summary>
    /// Returns a predicate that <paramref name="expression" /> equals one element of the list parameter
    /// <paramref name="parameter" />, bound with <see cref="AddListParameter{T}" />. An empty list matches nothing.
    /// </summary>
    /// <remarks>
    /// One parameter carries the whole list, so a statement's text, and its cached plan, does not change with the list's
    /// length, and no engine needs a table type created ahead of time.
    /// </remarks>
    string InList(string expression, string parameter, SqlColumnType elementType);

    /// <summary>Binds <paramref name="values" /> as the list parameter an <see cref="InList" /> predicate reads.</summary>
    /// <exception cref="ArgumentException">
    /// <paramref name="elementType" /> is <see cref="SqlColumnKind.Binary" /> or <see cref="SqlColumnKind.Json" />.
    /// </exception>
    void AddListParameter<T>(
        DbCommand command,
        string parameter,
        SqlColumnType elementType,
        IReadOnlyCollection<T> values
    );

    /// <summary>
    /// Creates the list parameter an <see cref="InList" /> predicate reads, for a caller that builds its parameters
    /// before it has a command.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// <paramref name="elementType" /> is <see cref="SqlColumnKind.Binary" /> or <see cref="SqlColumnKind.Json" />.
    /// </exception>
    DbParameter CreateListParameter<T>(string parameter, SqlColumnType elementType, IReadOnlyCollection<T> values);

    /// <summary>
    /// Returns a predicate that the tuple of <paramref name="expressions" /> equals one row of the tuple list
    /// <paramref name="parameter" />, bound with <see cref="CreateTupleListParameters" />. An empty list matches nothing.
    /// </summary>
    /// <remarks>
    /// Matching each row as a whole keeps pairs together: two separate lists would also match one row's first value
    /// with another row's second. The parameter count does not grow with the list.
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// The counts differ, there are fewer than two expressions, or an element type is <see cref="SqlColumnKind.Binary" />
    /// or <see cref="SqlColumnKind.Json" />.
    /// </exception>
    string InTuples(IReadOnlyList<string> expressions, string parameter, IReadOnlyList<SqlColumnType> elementTypes);

    /// <summary>
    /// Creates the parameters an <see cref="InTuples" /> predicate reads: one per element on an engine that binds a
    /// list per column, or one for the whole list. Every row holds one non-null value per element type, in order.
    /// </summary>
    /// <exception cref="ArgumentException">A row has the wrong length or a null value, or an element type cannot be listed.</exception>
    IReadOnlyList<DbParameter> CreateTupleListParameters(
        string parameter,
        IReadOnlyList<SqlColumnType> elementTypes,
        IReadOnlyCollection<IReadOnlyList<object>> rows
    );

    /// <summary>Renders <see cref="SqlLockedRead" />.</summary>
    string Render(SqlLockedRead statement);

    /// <summary>Renders <see cref="SqlFencedTransition" />.</summary>
    string Render(SqlFencedTransition statement);

    /// <summary>Renders <see cref="SqlInsertIfAbsent" />.</summary>
    string Render(SqlInsertIfAbsent statement);

    /// <summary>Renders <see cref="SqlInsertListIfAbsent" />.</summary>
    /// <exception cref="ArgumentException">
    /// The list's element type is <see cref="SqlColumnKind.Binary" /> or <see cref="SqlColumnKind.Json" />.
    /// </exception>
    string Render(SqlInsertListIfAbsent statement);

    /// <summary>Renders <see cref="SqlClaimNext" />.</summary>
    string Render(SqlClaimNext statement);

    /// <summary>Renders <see cref="SqlDeleteBatch" />.</summary>
    string Render(SqlDeleteBatch statement);

    /// <summary>Renders <see cref="SqlUpsert" />.</summary>
    string Render(SqlUpsert statement);

    /// <summary>Renders <see cref="SqlClockedStatement" />.</summary>
    string Render(SqlClockedStatement statement);

    /// <summary>Renders <see cref="SqlInsert" />.</summary>
    string Render(SqlInsert statement);

    /// <summary>Renders <see cref="SqlLockBatch" />.</summary>
    string Render(SqlLockBatch statement);

    /// <summary>Renders <see cref="SqlTransactionLock" />.</summary>
    string Render(SqlTransactionLock statement);

    /// <summary>Classifies a failure the engine's driver raised.</summary>
    SqlErrorKind Classify(Exception exception);
}

/// <summary>Placeholders a store writes in statement fragments, replaced by each dialect.</summary>
public static class SqlDialectTokens
{
    /// <summary>
    /// The database clock, read once per statement. See <see cref="ISqlDialect" /> for which shapes read it after their
    /// row locks are held.
    /// </summary>
    public const string Now = "{now}";

    /// <summary>
    /// The row already stored under the key, in <see cref="SqlUpsert" />'s <c>Set</c> and <c>Guard</c>: write
    /// <c>{stored}.column</c> on the right of an assignment and in the guard. An assignment's target stays unqualified.
    /// </summary>
    public const string Stored = "{stored}";
}

/// <summary>A column's storage type, portable across dialects.</summary>
/// <param name="Kind">The kind of value.</param>
/// <param name="MaxLength">
/// The maximum length of a text column, or the exact length of a fixed-length binary column; ignored for other kinds.
/// </param>
[StructLayout(LayoutKind.Auto)]
public readonly record struct SqlColumnType(SqlColumnKind Kind, int MaxLength = 0)
{
    /// <summary>
    /// Text compared and ordered ordinally (byte or code point), whatever the database's default collation, for key
    /// columns. Trailing-space padding is not suppressed by any collation; see <see cref="SqlPortable" />.
    /// </summary>
    public static SqlColumnType KeyText(int maxLength) => new(SqlColumnKind.KeyText, maxLength);

    /// <summary>Text with the database's default collation.</summary>
    public static SqlColumnType Text(int maxLength) => new(SqlColumnKind.Text, maxLength);

    /// <summary>
    /// Text that looks up rows by a value compared with a column of <paramref name="maxLength" />: sized to the column,
    /// so the plan is reused and the comparison keeps the column's collation, unless <paramref name="value" /> is
    /// longer, in which case it binds unsized. A sized SQL Server parameter truncates an over-long value, which would
    /// then match the rows that store its prefix.
    /// </summary>
    public static SqlColumnType LookupText(int maxLength, string? value) =>
        Text(value?.Length > maxLength ? -1 : maxLength);

    /// <summary>
    /// The element type of a list of lookup values, sized as <see cref="LookupText(int, string)" /> sizes one value:
    /// unsized when any element is longer than the column.
    /// </summary>
    public static SqlColumnType LookupText(int maxLength, IEnumerable<string> values) =>
        Text(values.Any(value => value.Length > maxLength) ? -1 : maxLength);

    public static SqlColumnType Int16 => new(SqlColumnKind.Int16);

    public static SqlColumnType Int32 => new(SqlColumnKind.Int32);

    public static SqlColumnType Int64 => new(SqlColumnKind.Int64);

    /// <summary>An instant with its offset, stored at <see cref="ISqlDialect.TimestampPrecision" />.</summary>
    public static SqlColumnType Timestamp => new(SqlColumnKind.Timestamp);

    public static SqlColumnType Binary => new(SqlColumnKind.Binary);

    /// <summary>
    /// Bytes of exactly <paramref name="length" />: <c>binary(length)</c> on SQL Server, so a comparison with a
    /// fixed-length column keeps its index; <c>bytea</c> on PostgreSQL.
    /// </summary>
    public static SqlColumnType FixedBinary(int length) => new(SqlColumnKind.Binary, length);

    /// <summary>A 16-byte identifier: <c>uuid</c> on PostgreSQL, <c>uniqueidentifier</c> on SQL Server.</summary>
    public static SqlColumnType Guid => new(SqlColumnKind.Guid);

    /// <summary>A boolean: <c>boolean</c> on PostgreSQL, <c>bit</c> on SQL Server.</summary>
    public static SqlColumnType Boolean => new(SqlColumnKind.Boolean);

    /// <summary>
    /// A JSON document, bound as text: <c>jsonb</c> on PostgreSQL, <c>nvarchar(max)</c> on SQL Server. Read it back as a
    /// string on both engines.
    /// </summary>
    public static SqlColumnType Json => new(SqlColumnKind.Json);
}

/// <summary>The kind of a portable column type.</summary>
public enum SqlColumnKind
{
    KeyText = 0,
    Text = 1,
    Int16 = 2,
    Int32 = 3,
    Int64 = 4,
    Timestamp = 5,
    Binary = 6,

    /// <summary>A 16-byte identifier.</summary>
    Guid = 7,

    /// <summary>A boolean.</summary>
    Boolean = 8,

    /// <summary>A JSON document.</summary>
    Json = 9,
}
