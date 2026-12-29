// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Headless.Fencing;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Headless.Sql.Sqlite;
using Headless.Sql.SqlServer;
using Headless.Testing.Tests;

namespace Tests;

public sealed class FencedRowsTests : TestBase
{
    private static readonly DateTimeOffset _Now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task should_revoke_held_by_with_a_single_list_parameter_past_sql_server_parameter_limit()
    {
        // given — 2,200 holders exceeds SQL Server's 2,100-parameter hard limit if expanded individually
        var dialect = new RecordingDialect(SqlServerDialect.Instance);
        var table = FencedRowTable<Guid>.Create(
            dialect,
            "dbo",
            "work_items",
            FencedRowKey<Guid>.Scalar("id", SqlColumnType.Guid)
        );
        var connection = new ScriptedDbConnection(_ => new ScriptedDbDataReader([]));
        var holders = Enumerable.Range(0, 2_200).Select(static i => $"node-{i}").ToArray();

        // when
        var revoked = await FencedRows.RevokeHeldByAsync(
            table,
            connection,
            transaction: null,
            holders,
            batchSize: 50,
            cancellationToken: AbortToken
        );

        // then
        revoked.Should().BeEmpty();
        var executed = connection.ExecutedCommands.Should().ContainSingle().Subject;
        executed.CommandText.Should().NotContain("@LeaseHolder0");
        executed.CommandText.Should().Contain("OPENJSON(@LeaseHolder)");
        executed.CommandText.Should().Contain("COLLATE Latin1_General_100_BIN2");
        executed.Parameters.Count.Should().BeLessThan(10);
    }

    [Fact]
    public async Task should_return_granted_for_same_holder_in_allowed_mode_without_a_second_clock_read()
    {
        // given — the Allowed grant fence refuses only a live row; a second clock query would see expiry passing
        var dialect = new RecordingDialect(PostgreSqlDialect.Instance);
        var table = FencedRowTable<Guid>.Create(
            dialect,
            "public",
            "work_items",
            FencedRowKey<Guid>.Scalar("id", SqlColumnType.Guid)
        );
        var call = 0;
        var connection = new ScriptedDbConnection(_ =>
        {
            call++;

            if (call == 1)
            {
                // Result set 1 (locked read): generation, state, expiresAt, takeoverCount, holder.
                // Result set 2 (fenced update): applied=0 (refused because the row is live).
                return new FencedRowsTests.ScriptedDbDataReader(
                    [
                        [4L, (short)RowLeaseState.Active, _Now, 1, "node-1"],
                    ],
                    [
                        [0],
                    ]
                );
            }

            // If _IsLiveAsync runs after the refusal, simulate the clock crossing ExpiresAt (returns 0 = not live).
            return new ScriptedDbDataReader([
                [0],
            ]);
        });

        // when
        var result = await FencedRows.GrantAsync(
            table,
            connection,
            transaction: null,
            Guid.NewGuid(),
            TimeSpan.FromMinutes(5),
            new LeaseGrantOptions { Holder = "node-1", Takeover = LeaseTakeover.Allowed },
            AbortToken
        );

        // then — must decide on the single clock snapshot that refused the update
        result.Should().NotBeNull();
        result!.Status.Should().Be(LeaseGrantStatus.Granted);
        result.Row!.Generation.Should().Be(4);
        connection.ExecutedCommands.Should().ContainSingle();
    }

    [Fact]
    public async Task should_reject_sub_microsecond_and_overflow_durations_and_truncate_to_microseconds()
    {
        // given
        var dialect = new RecordingDialect(PostgreSqlDialect.Instance);
        var table = FencedRowTable<Guid>.Create(
            dialect,
            "public",
            "work_items",
            FencedRowKey<Guid>.Scalar("id", SqlColumnType.Guid)
        );
        var row = new FencedRow<Guid>(table.Name, Guid.NewGuid(), 1);
        var scope = FencedRows.GrantScope(table, "Work");
        var connection = new ScriptedDbConnection(_ => new ScriptedDbDataReader([]));

        TimeSpan[] invalid = [TimeSpan.FromTicks(5), TimeSpan.FromDays(3_000_000), TimeSpan.MaxValue];

        foreach (var bad in invalid)
        {
            var grant = async () =>
                await FencedRows.GrantAsync(table, connection, null, row.Key, bad, new(), AbortToken);
            var claim = async () =>
                await FencedRows.ClaimAsync(
                    table,
                    connection,
                    null,
                    new FencedRowClaim("1 = 1", ["id"], 1, bad),
                    AbortToken
                );
            var renew = async () => await FencedRows.RenewAsync(table, connection, null, row, bad, AbortToken);
            var writeAndRenew = async () =>
                await FencedRows.WriteAndRenewAsync(
                    table,
                    connection,
                    null,
                    row,
                    new FencedRowWrite(Set: "status = 'ok'"),
                    bad,
                    static (_, _) => ValueTask.FromResult(1),
                    AbortToken
                );
            var bind = () =>
            {
                using var cmd = connection.CreateCommand();
                scope.Bind(cmd, bad, "node-1");
            };

            await grant.Should().ThrowAsync<ArgumentOutOfRangeException>();
            await claim.Should().ThrowAsync<ArgumentOutOfRangeException>();
            await renew.Should().ThrowAsync<ArgumentOutOfRangeException>();
            await writeAndRenew.Should().ThrowAsync<ArgumentOutOfRangeException>();
            bind.Should().Throw<ArgumentOutOfRangeException>();
        }

        // Sub-microsecond remainder is truncated before binding so all engines store the same instant.
        using var validCommand = connection.CreateCommand();
        scope.Bind(validCommand, TimeSpan.FromSeconds(1) + TimeSpan.FromTicks(7), "node-1");
        dialect.BoundDurations.Should().ContainSingle().Which.Should().Be(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task should_reject_empty_or_whitespace_write_fragments_in_abandon_and_revoke_held_by()
    {
        // given
        var dialect = new RecordingDialect(SqliteDialect.Instance);
        var table = FencedRowTable<Guid>.Create(
            dialect,
            schema: null,
            "work_items",
            FencedRowKey<Guid>.Scalar("id", SqlColumnType.Guid)
        );
        var connection = new ScriptedDbConnection(_ => new ScriptedDbDataReader([]));

        FencedRowWrite[] invalidWrites =
        [
            new(Set: " "),
            new(Condition: ""),
            new(Set: "status = @s", Condition: " "),
            new(Set: "", Condition: "status = 'open'"),
        ];

        foreach (var write in invalidWrites)
        {
            var abandon = async () =>
                await FencedRows.AbandonExpiredAsync(table, connection, null, 10, write, AbortToken);
            var revokeEmpty = async () =>
                await FencedRows.RevokeHeldByAsync(table, connection, null, [], 10, write, AbortToken);
            var revokeNonEmpty = async () =>
                await FencedRows.RevokeHeldByAsync(table, connection, null, ["node-a"], 10, write, AbortToken);

            await abandon.Should().ThrowAsync<ArgumentException>().WithParameterName("write");
            await revokeEmpty.Should().ThrowAsync<ArgumentException>().WithParameterName("write");
            await revokeNonEmpty.Should().ThrowAsync<ArgumentException>().WithParameterName("write");
        }

        connection.ExecutedCommands.Should().BeEmpty();
    }

    [Fact]
    public async Task should_lock_string_keys_in_ordinal_order_regardless_of_current_culture()
    {
        // given — under en-US "ä" sorts before "z", under sv-SE "z" sorts before "ä"; ordinal puts "z" before "ä" in both
        var dialect = new RecordingDialect(PostgreSqlDialect.Instance);
        var table = FencedRowTable<string>.Create(
            dialect,
            "public",
            "work_items",
            FencedRowKey<string>.Scalar("id", SqlColumnType.KeyText(64))
        );

        var originalCulture = CultureInfo.CurrentCulture;

        try
        {
            foreach (var cultureName in new[] { "en-US", "sv-SE" })
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);

                var releaseConn = new ScriptedDbConnection(_ => new ScriptedDbDataReader(
                    [],
                    [
                        [0],
                    ]
                ));
                await FencedRows.ReleaseAsync(
                    table,
                    releaseConn,
                    null,
                    [new FencedRow<string>(table.Name, "\u00e4", 1), new FencedRow<string>(table.Name, "z", 1)],
                    cancellationToken: AbortToken
                );

                var releaseOrder = releaseConn
                    .ExecutedCommands.Select(static c => (string)c.Parameters["LeaseKey0"].Value!)
                    .ToArray();
                releaseOrder.Should().Equal(["z", "\u00e4"], $"culture {cultureName} must still lock in ordinal order");

                var revokeConn = new ScriptedDbConnection(_ => new ScriptedDbDataReader(
                    [],
                    [
                        [0],
                    ]
                ));
                await FencedRows.RevokeAsync(table, revokeConn, null, ["\u00e4", "z"], cancellationToken: AbortToken);

                var revokeOrder = revokeConn
                    .ExecutedCommands.Select(static c => (string)c.Parameters["LeaseKey0"].Value!)
                    .ToArray();
                revokeOrder.Should().Equal(["z", "\u00e4"], $"culture {cultureName} must still lock in ordinal order");
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public async Task should_validate_connection_transaction_and_cancellation_for_empty_batches()
    {
        // given
        var dialect = new RecordingDialect(PostgreSqlDialect.Instance);
        var table = FencedRowTable<Guid>.Create(
            dialect,
            "public",
            "work_items",
            FencedRowKey<Guid>.Scalar("id", SqlColumnType.Guid)
        );
        var validConnection = new ScriptedDbConnection(_ => new ScriptedDbDataReader([]));
        var otherConnection = new ScriptedDbConnection(_ => new ScriptedDbDataReader([]));
        await using var otherTx = await otherConnection.BeginTransactionAsync(AbortToken);
        var wrongDialectConnection = new WrongDbConnection();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // null connection
        Func<Task> releaseNull = async () =>
            await FencedRows.ReleaseAsync(table, null!, null, [], cancellationToken: AbortToken);
        Func<Task> revokeNull = async () =>
            await FencedRows.RevokeAsync(table, null!, null, [], cancellationToken: AbortToken);
        Func<Task> revokeHeldByNull = async () =>
            await FencedRows.RevokeHeldByAsync(table, null!, null, [], 10, cancellationToken: AbortToken);
        await releaseNull.Should().ThrowAsync<ArgumentNullException>();
        await revokeNull.Should().ThrowAsync<ArgumentNullException>();
        await revokeHeldByNull.Should().ThrowAsync<ArgumentNullException>();

        // wrong dialect connection
        Func<Task> releaseWrong = async () =>
            await FencedRows.ReleaseAsync(table, wrongDialectConnection, null, [], cancellationToken: AbortToken);
        Func<Task> revokeWrong = async () =>
            await FencedRows.RevokeAsync(table, wrongDialectConnection, null, [], cancellationToken: AbortToken);
        Func<Task> revokeHeldByWrong = async () =>
            await FencedRows.RevokeHeldByAsync(
                table,
                wrongDialectConnection,
                null,
                [],
                10,
                cancellationToken: AbortToken
            );
        await releaseWrong.Should().ThrowAsync<InvalidOperationException>();
        await revokeWrong.Should().ThrowAsync<InvalidOperationException>();
        await revokeHeldByWrong.Should().ThrowAsync<InvalidOperationException>();

        // detached transaction
        Func<Task> releaseDetached = async () =>
            await FencedRows.ReleaseAsync(table, validConnection, otherTx, [], cancellationToken: AbortToken);
        Func<Task> revokeDetached = async () =>
            await FencedRows.RevokeAsync(table, validConnection, otherTx, [], cancellationToken: AbortToken);
        Func<Task> revokeHeldByDetached = async () =>
            await FencedRows.RevokeHeldByAsync(table, validConnection, otherTx, [], 10, cancellationToken: AbortToken);
        await releaseDetached.Should().ThrowAsync<InvalidOperationException>();
        await revokeDetached.Should().ThrowAsync<InvalidOperationException>();
        await revokeHeldByDetached.Should().ThrowAsync<InvalidOperationException>();

        // already-cancelled token
        Func<Task> releaseCancelled = async () =>
            await FencedRows.ReleaseAsync(table, validConnection, null, [], cancellationToken: cts.Token);
        Func<Task> revokeCancelled = async () =>
            await FencedRows.RevokeAsync(table, validConnection, null, [], cancellationToken: cts.Token);
        Func<Task> revokeHeldByCancelled = async () =>
            await FencedRows.RevokeHeldByAsync(table, validConnection, null, [], 10, cancellationToken: cts.Token);
        await releaseCancelled.Should().ThrowAsync<OperationCanceledException>();
        await revokeCancelled.Should().ThrowAsync<OperationCanceledException>();
        await revokeHeldByCancelled.Should().ThrowAsync<OperationCanceledException>();
    }

    internal sealed class RecordingDialect(ISqlDialect inner, DbConnection? connection = null) : ISqlDialect
    {
        public List<TimeSpan> BoundDurations { get; } = [];

        public string DisplayName => inner.DisplayName;
        public TimeSpan TimestampPrecision => inner.TimestampPrecision;
        public Type ConnectionType => connection?.GetType() ?? typeof(ScriptedDbConnection);
        public Type TransactionType => typeof(ScriptedDbTransaction);

        public DbConnection CreateConnection(string connectionString) =>
            connection ?? throw new NotSupportedException("Use ScriptedDbConnection directly.");

        public string Name(string pascalName) => inner.Name(pascalName);

        public string Quote(string identifier) => inner.Quote(identifier);

        public string Qualify(string schema, string identifier) => inner.Qualify(schema, identifier);

        public string NextSequenceValue(string qualifiedSequence) => inner.NextSequenceValue(qualifiedSequence);

        public string ShiftByDuration(string instant, string parameter, bool subtract = false) =>
            inner.ShiftByDuration(instant, parameter, subtract);

        public string BooleanLiteral(bool value) => inner.BooleanLiteral(value);

        public string NewGuid() => inner.NewGuid();

        public string ShiftBySeconds(string instant, string seconds) => inner.ShiftBySeconds(instant, seconds);

        public string NextChangeMarker(string previous) => inner.NextChangeMarker(previous);

        public string Limit(string limitParameter, string? offsetParameter = null) =>
            inner.Limit(limitParameter, offsetParameter);

        public string LikeIgnoringCase(string expression, string patternParameter) =>
            inner.LikeIgnoringCase(expression, patternParameter);

        public string StartsWithOrdinal(string expression, string prefixParameter) =>
            inner.StartsWithOrdinal(expression, prefixParameter);

        public string JsonText(string jsonExpression, string keyParameter) =>
            inner.JsonText(jsonExpression, keyParameter);

        public string ReadWithoutWaiting(string table) => inner.ReadWithoutWaiting(table);

        public string ReadWithoutHoldingLock(string table) => inner.ReadWithoutHoldingLock(table);

        public void AddDuration(DbCommand command, string parameter, TimeSpan duration)
        {
            BoundDurations.Add(duration);
            command.Parameters.Add(new ScriptedDbParameter { ParameterName = parameter, Value = duration });
        }

        public void AddParameter(DbCommand command, string parameter, SqlColumnType type, object? value)
        {
            command.Parameters.Add(
                new ScriptedDbParameter { ParameterName = parameter, Value = value ?? DBNull.Value }
            );
        }

        public string KeysetAfter(IReadOnlyList<string> columns, IReadOnlyList<string> parameters) =>
            inner.KeysetAfter(columns, parameters);

        public string InList(string expression, string parameter, SqlColumnType elementType) =>
            inner.InList(expression, parameter, elementType);

        public void AddListParameter<T>(
            DbCommand command,
            string parameter,
            SqlColumnType elementType,
            IReadOnlyCollection<T> values
        )
        {
            command.Parameters.Add(new ScriptedDbParameter { ParameterName = parameter, Value = values.ToArray() });
        }

        public DbParameter CreateListParameter<T>(
            string parameter,
            SqlColumnType elementType,
            IReadOnlyCollection<T> values
        ) => new ScriptedDbParameter { ParameterName = parameter, Value = values.ToArray() };

        public string InTuples(
            IReadOnlyList<string> expressions,
            string parameter,
            IReadOnlyList<SqlColumnType> elementTypes
        ) => inner.InTuples(expressions, parameter, elementTypes);

        public IReadOnlyList<DbParameter> CreateTupleListParameters(
            string parameter,
            IReadOnlyList<SqlColumnType> elementTypes,
            IReadOnlyCollection<IReadOnlyList<object>> rows
        ) => [new ScriptedDbParameter { ParameterName = parameter, Value = rows }];

        public string Render(SqlLockedRead statement) => inner.Render(statement);

        public string Render(SqlFencedTransition statement) => inner.Render(statement);

        public string Render(SqlInsertIfAbsent statement) => inner.Render(statement);

        public string Render(SqlInsertListIfAbsent statement) => inner.Render(statement);

        public string Render(SqlClaimNext statement) => inner.Render(statement);

        public string Render(SqlDeleteBatch statement) => inner.Render(statement);

        public string Render(SqlUpsert statement) => inner.Render(statement);

        public string Render(SqlClockedStatement statement) => inner.Render(statement);

        public string Render(SqlInsert statement) => inner.Render(statement);

        public string Render(SqlLockBatch statement) => inner.Render(statement);

        public string Render(SqlTransactionLock statement) => inner.Render(statement);

        public SqlErrorKind Classify(Exception exception) => SqlErrorKind.None;
    }

    internal sealed class ScriptedDbConnection(Func<ScriptedDbCommand, DbDataReader> execute) : DbConnection
    {
        private ConnectionState _state = ConnectionState.Open;

        public List<ScriptedDbCommand> ExecutedCommands { get; } = [];

        [AllowNull]
        public override string ConnectionString { get; set; } = "";
        public override string Database => "test";
        public override string DataSource => "test";
        public override string ServerVersion => "1.0";
        public override ConnectionState State => _state;

        public override void ChangeDatabase(string databaseName) { }

        public override void Close() => _state = ConnectionState.Closed;

        public override void Open() => _state = ConnectionState.Open;

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
            new ScriptedDbTransaction(this, isolationLevel);

        protected override DbCommand CreateDbCommand() => new ScriptedDbCommand(this, cmd =>
            {
                ExecutedCommands.Add(cmd);
                return execute(cmd);
            });
    }

    private sealed class WrongDbConnection : DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get; set; } = "";
        public override string Database => "wrong";
        public override string DataSource => "wrong";
        public override string ServerVersion => "1.0";
        public override ConnectionState State => ConnectionState.Open;

        public override void ChangeDatabase(string databaseName) { }

        public override void Close() { }

        public override void Open() { }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
            throw new NotSupportedException();

        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
    }

    internal sealed class ScriptedDbTransaction(DbConnection connection, IsolationLevel isolationLevel) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => isolationLevel;
        protected override DbConnection DbConnection => connection;

        public override void Commit() { }

        public override void Rollback() { }
    }

    internal sealed class ScriptedDbCommand(DbConnection connection, Func<ScriptedDbCommand, DbDataReader> execute)
        : DbCommand
    {
        private readonly ScriptedDbParameterCollection _parameters = new();

        [AllowNull]
        public override string CommandText { get; set; } = "";
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; } = CommandType.Text;
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; } = connection;
        protected override DbParameterCollection DbParameterCollection => _parameters;
        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel() { }

        public override int ExecuteNonQuery() => 0;

        public override object? ExecuteScalar() => null;

        public override void Prepare() { }

        protected override DbParameter CreateDbParameter() => new ScriptedDbParameter();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => execute(this);
    }

    internal sealed class ScriptedDbParameter : DbParameter
    {
        public override DbType DbType { get; set; }
        public override ParameterDirection Direction { get; set; }
        public override bool IsNullable { get; set; }

        [AllowNull]
        public override string ParameterName { get; set; } = "";
        public override int Size { get; set; }

        [AllowNull]
        public override string SourceColumn { get; set; } = "";
        public override bool SourceColumnNullMapping { get; set; }
        public override object? Value { get; set; }

        public override void ResetDbType() { }
    }

    private sealed class ScriptedDbParameterCollection : DbParameterCollection
    {
        private readonly List<DbParameter> _items = [];

        public override int Count => _items.Count;
        public override object SyncRoot => _items;

        public override int Add(object value)
        {
            _items.Add((DbParameter)value);
            return _items.Count - 1;
        }

        public override void AddRange(Array values)
        {
            foreach (DbParameter value in values)
            {
                _items.Add(value);
            }
        }

        public override void Clear() => _items.Clear();

        public override bool Contains(object value) => _items.Contains((DbParameter)value);

        public override bool Contains(string value) => IndexOf(value) >= 0;

        public override void CopyTo(Array array, int index) => ((ICollection)_items).CopyTo(array, index);

        public override IEnumerator GetEnumerator() => _items.GetEnumerator();

        public override int IndexOf(object value) => _items.IndexOf((DbParameter)value);

        public override int IndexOf(string parameterName) =>
            _items.FindIndex(p => string.Equals(p.ParameterName, parameterName, StringComparison.Ordinal));

        public override void Insert(int index, object value) => _items.Insert(index, (DbParameter)value);

        public override void Remove(object value) => _items.Remove((DbParameter)value);

        public override void RemoveAt(int index) => _items.RemoveAt(index);

        public override void RemoveAt(string parameterName) => _items.RemoveAt(IndexOf(parameterName));

        protected override DbParameter GetParameter(int index) => _items[index];

        protected override DbParameter GetParameter(string parameterName) => _items[IndexOf(parameterName)];

        protected override void SetParameter(int index, DbParameter value) => _items[index] = value;

        protected override void SetParameter(string parameterName, DbParameter value) =>
            _items[IndexOf(parameterName)] = value;
    }

    internal sealed class ScriptedDbDataReader(params object?[][][] resultSets) : DbDataReader
    {
        private int _set;
        private int _index = -1;

        private object?[][] Current => _set < resultSets.Length ? resultSets[_set] : [];

        public override int FieldCount => Current.Length > 0 ? Current[0].Length : 0;
        public override int RecordsAffected => -1;
        public override bool HasRows => Current.Length > 0;
        public override bool IsClosed => false;
        public override int Depth => 0;
        public override object this[int ordinal] => GetValue(ordinal);
        public override object this[string name] => throw new NotSupportedException();

        public override bool Read()
        {
            _index++;
            return _index < Current.Length;
        }

        public override bool NextResult()
        {
            _set++;
            _index = -1;
            return _set < resultSets.Length;
        }

        public override bool IsDBNull(int ordinal) => Current[_index][ordinal] is null or DBNull;

        public override object GetValue(int ordinal) => Current[_index][ordinal] ?? DBNull.Value;

        public override long GetInt64(int ordinal) =>
            Convert.ToInt64(Current[_index][ordinal], CultureInfo.InvariantCulture);

        public override short GetInt16(int ordinal) =>
            Convert.ToInt16(Current[_index][ordinal], CultureInfo.InvariantCulture);

        public override int GetInt32(int ordinal) =>
            Convert.ToInt32(Current[_index][ordinal], CultureInfo.InvariantCulture);

        public override string GetString(int ordinal) => (string)Current[_index][ordinal]!;

        public override bool GetBoolean(int ordinal) =>
            Convert.ToBoolean(Current[_index][ordinal], CultureInfo.InvariantCulture);

        public override byte GetByte(int ordinal) => (byte)Current[_index][ordinal]!;

        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length)
        {
            var data = (byte[])Current[_index][ordinal]!;
            if (buffer is null)
            {
                return data.Length;
            }

            var count = Math.Min(length, data.Length - (int)dataOffset);
            Array.Copy(data, dataOffset, buffer, bufferOffset, count);
            return count;
        }

        public override char GetChar(int ordinal) => (char)Current[_index][ordinal]!;

        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => 0;

        public override string GetDataTypeName(int ordinal) => GetFieldType(ordinal).Name;

        public override DateTime GetDateTime(int ordinal) => (DateTime)Current[_index][ordinal]!;

        public override decimal GetDecimal(int ordinal) => (decimal)Current[_index][ordinal]!;

        public override double GetDouble(int ordinal) => (double)Current[_index][ordinal]!;

        public override IEnumerator GetEnumerator() => throw new NotSupportedException();

        public override Type GetFieldType(int ordinal) => Current[0][ordinal]?.GetType() ?? typeof(object);

        public override float GetFloat(int ordinal) => (float)Current[_index][ordinal]!;

        public override Guid GetGuid(int ordinal) => (Guid)Current[_index][ordinal]!;

        public override string GetName(int ordinal) => $"col{ordinal}";

        public override int GetOrdinal(string name) => throw new NotSupportedException();

        public override int GetValues(object[] values) => 0;
    }
}
