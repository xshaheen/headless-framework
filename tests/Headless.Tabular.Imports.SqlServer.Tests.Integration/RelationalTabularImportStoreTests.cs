// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using AwesomeAssertions;
using Headless.Hosting;
using Headless.Sql;
using Headless.Sql.SqlServer;
using Headless.Tabular;
using Headless.Tabular.Storage;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Tests;

public sealed class RelationalTabularImportStoreTests : TestBase
{
    [Fact]
    public async Task should_not_use_readpast_on_single_row_get_sql()
    {
        string? capturedSql = null;
        var dialect = new FakeSqlDialect(typeof(FakeDbConnection), typeof(FakeDbTransaction), createConnection: () =>
            new FakeDbConnection(onCommandText: sql => capturedSql = sql)
        );
        var storage = new RelationalTabularStorage(
            dialect,
            "Headless.Tabular.Imports.SqlServer",
            () => dialect.CreateConnection("Server=fake;"),
            commandTimeoutSeconds: 30,
            new TabularImportRunTable(dialect, HeadlessStorageDefaults.Schema)
        );
        var services = new ServiceCollection();
        services.AddUnitOfWork();
        services.AddSingleton(storage);
        services.AddSingleton(TimeProvider.System);
        await using var sp = services.BuildServiceProvider();
        var store = ActivatorUtilities.CreateInstance<RelationalTabularImportStore>(sp);

        _ = await store.GetAsync(new TabularImportRunKey(string.Empty, "imp-get"), AbortToken);

        capturedSql.Should().NotBeNull();
        capturedSql.Should().NotContain("READPAST");
    }

    [Fact]
    public async Task should_use_skip_locked_when_claiming_expired_runs_for_sweep()
    {
        string? capturedSql = null;
        var dialect = new FakeSqlDialect(typeof(FakeDbConnection), typeof(FakeDbTransaction), createConnection: () =>
            new FakeDbConnection(onCommandText: sql => capturedSql = sql)
        );
        var storage = new RelationalTabularStorage(
            dialect,
            "Headless.Tabular.Imports.SqlServer",
            () => dialect.CreateConnection("Server=fake;"),
            commandTimeoutSeconds: 30,
            new TabularImportRunTable(dialect, HeadlessStorageDefaults.Schema)
        );
        var services = new ServiceCollection();
        services.AddUnitOfWork();
        services.AddSingleton(storage);
        services.AddSingleton(TimeProvider.System);
        await using var sp = services.BuildServiceProvider();
        var store = ActivatorUtilities.CreateInstance<RelationalTabularImportStore>(sp);

        _ = await store.ClaimExpiredForSweepAsync(
            batchSize: 10,
            includeCompleted: false,
            cancellationToken: AbortToken
        );

        capturedSql.Should().NotBeNull();
        capturedSql.Should().Contain("UPDLOCK").And.Contain("READPAST").And.Contain("ROWLOCK");
    }

    [Fact]
    public async Task should_translate_cancelled_enlisted_try_begin_confirm_db_exception_to_operation_canceled()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var driverError = new FakeCancelledDbException();
        var dialect = new FakeSqlDialect(typeof(FakeDbConnection), typeof(FakeDbTransaction));
        var storage = new RelationalTabularStorage(
            dialect,
            "Headless.Tabular.Imports.SqlServer",
            () => dialect.CreateConnection("Server=fake;"),
            commandTimeoutSeconds: 30,
            new TabularImportRunTable(dialect, HeadlessStorageDefaults.Schema)
        );
        var services = new ServiceCollection();
        services.AddUnitOfWork();
        services.AddSingleton(storage);
        services.AddSingleton(TimeProvider.System);
        await using var sp = services.BuildServiceProvider();
        var store = ActivatorUtilities.CreateInstance<RelationalTabularImportStore>(sp);

        await using var connection = new FakeDbConnection(onExecute: () =>
        {
            cts.Cancel();
            throw driverError;
        });
        await connection.OpenAsync(AbortToken);
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);

        var factory = sp.GetRequiredService<IUnitOfWorkFactory>();
        await using var unit = factory.Enlist(new FakeRelationalResource(connection, transaction));

        var key = new TabularImportRunKey(string.Empty, "imp-cancel");
        var act = () =>
            store
                .TryBeginConfirmAsync(
                    unit,
                    key,
                    new string('a', 64),
                    TabularConfirmMode.Job,
                    allowInvalidRows: false,
                    cancellationToken: cts.Token
                )
                .AsTask();

        var ex = await act.Should().ThrowAsync<OperationCanceledException>();
        ex.Which.CancellationToken.Should().Be(cts.Token);
        ex.Which.InnerException.Should().BeSameAs(driverError);
    }

    [Fact]
    public async Task should_translate_cancelled_enlisted_record_chunk_checkpoint_row_results_db_exception_to_operation_canceled()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var driverError = new FakeCancelledDbException();
        var dialect = new FakeSqlDialect(typeof(FakeDbConnection), typeof(FakeDbTransaction));
        var storage = new RelationalTabularStorage(
            dialect,
            "Headless.Tabular.Imports.SqlServer",
            () => dialect.CreateConnection("Server=fake;"),
            commandTimeoutSeconds: 30,
            new TabularImportRunTable(dialect, HeadlessStorageDefaults.Schema)
        );
        var services = new ServiceCollection();
        services.AddUnitOfWork();
        services.AddSingleton(storage);
        services.AddSingleton(TimeProvider.System);
        await using var sp = services.BuildServiceProvider();
        var store = ActivatorUtilities.CreateInstance<RelationalTabularImportStore>(sp);

        await using var connection = new FakeDbConnection(
            onExecute: () => { },
            onNonQuery: () =>
            {
                cts.Cancel();
                throw driverError;
            },
            readerFactory: static () => new AcceptedLeaseRowReader()
        );
        await connection.OpenAsync(AbortToken);
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);

        var factory = sp.GetRequiredService<IUnitOfWorkFactory>();
        await using var unit = factory.Enlist(new FakeRelationalResource(connection, transaction));

        var checkpoint = new TabularImportCheckpoint
        {
            TenantId = string.Empty,
            ImportId = "imp-checkpoint-cancel",
            LeaseGeneration = 1,
            LastCommittedRow = 1,
            DeltaNewCount = 0,
            DeltaUpdateCount = 0,
            DeltaSkipCount = 1,
            DeltaInvalidCount = 0,
            RowResults = [new TabularImportRowResult { RowNumber = 1, Outcome = TabularRowOutcome.Skip }],
        };

        var act = () => store.RecordChunkCheckpointAsync(unit, checkpoint, TimeSpan.FromMinutes(2), cts.Token).AsTask();

        var ex = await act.Should().ThrowAsync<OperationCanceledException>();
        ex.Which.CancellationToken.Should().Be(cts.Token);
        ex.Which.InnerException.Should().BeSameAs(driverError);
    }

    [Fact]
    public async Task should_retry_transient_faults_on_system_clock_not_registered_time_provider()
    {
        var appClock = new RejectingDelayTimeProvider();
        var readAttempts = 0;
        var writeAttempts = 0;

        var readDialect = new FakeSqlDialect(
            typeof(FakeDbConnection),
            typeof(FakeDbTransaction),
            createConnection: () =>
                new FakeDbConnection(onExecute: () =>
                {
                    if (Interlocked.Increment(ref readAttempts) == 1)
                    {
                        throw new FakeTransientDbException();
                    }
                })
        );
        var readStorage = new RelationalTabularStorage(
            readDialect,
            "Headless.Tabular.Imports.SqlServer",
            () => readDialect.CreateConnection("Server=fake;"),
            commandTimeoutSeconds: 30,
            new TabularImportRunTable(readDialect, HeadlessStorageDefaults.Schema)
        );
        var readServices = new ServiceCollection();
        readServices.AddUnitOfWork();
        readServices.AddSingleton(readStorage);
        readServices.AddSingleton<TimeProvider>(appClock);
        await using var readSp = readServices.BuildServiceProvider();
        var readStore = ActivatorUtilities.CreateInstance<RelationalTabularImportStore>(readSp);

        var fetched = await readStore.GetAsync(new TabularImportRunKey(string.Empty, "imp-read"), AbortToken);
        fetched.Should().BeNull();
        readAttempts.Should().Be(2);

        var writeDialect = new FakeSqlDialect(
            typeof(FakeDbConnection),
            typeof(FakeDbTransaction),
            createConnection: () =>
                new FakeDbConnection(onExecute: () =>
                {
                    if (Interlocked.Increment(ref writeAttempts) == 1)
                    {
                        throw new FakeTransientDbException();
                    }
                })
        );
        var writeStorage = new RelationalTabularStorage(
            writeDialect,
            "Headless.Tabular.Imports.SqlServer",
            () => writeDialect.CreateConnection("Server=fake;"),
            commandTimeoutSeconds: 30,
            new TabularImportRunTable(writeDialect, HeadlessStorageDefaults.Schema)
        );
        var writeServices = new ServiceCollection();
        writeServices.AddUnitOfWork();
        writeServices.AddSingleton(writeStorage);
        writeServices.AddSingleton<TimeProvider>(appClock);
        await using var writeSp = writeServices.BuildServiceProvider();
        var writeStore = ActivatorUtilities.CreateInstance<RelationalTabularImportStore>(writeSp);

        var cancelled = await writeStore.CancelAsync(new TabularImportRunKey(string.Empty, "imp-write"), AbortToken);
        cancelled.Should().BeFalse();
        writeAttempts.Should().Be(2);
    }

    // create-timer: throws immediately if store retries wait on the registered app clock instead of TimeProvider.System.
    private sealed class RejectingDelayTimeProvider : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            throw new InvalidOperationException("Retry back-off must wait on TimeProvider.System, not the app clock.");
    }

    private sealed class FakeCancelledDbException : DbException
    {
        public FakeCancelledDbException()
            : base("Operation cancelled by user.") { }
    }

    private sealed class FakeTransientDbException : DbException
    {
        public FakeTransientDbException()
            : base("Transient fault.") { }

        public override bool IsTransient => true;
    }

    private sealed class FakeRelationalResource(DbConnection connection, DbTransaction transaction)
        : IRelationalUnitOfWorkResource
    {
        public DbConnection Connection => connection;
        public DbTransaction Transaction => transaction;
        public bool IsOwned => true;
        public bool IsTransactionCompleted => false;

        public ValueTask CommitAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask RollbackAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeSqlDialect(
        Type connectionType,
        Type transactionType,
        Func<DbConnection>? createConnection = null
    ) : ISqlDialect
    {
        private readonly ISqlDialect _inner = SqlServerDialect.Instance;

        public string DisplayName => _inner.DisplayName;
        public TimeSpan TimestampPrecision => _inner.TimestampPrecision;
        public Type ConnectionType => connectionType;
        public Type TransactionType => transactionType;

        public DbConnection CreateConnection(string connectionString) =>
            createConnection?.Invoke() ?? new FakeDbConnection();

        public string Name(string pascalName) => _inner.Name(pascalName);

        public string Quote(string identifier) => _inner.Quote(identifier);

        public string Qualify(string schema, string identifier) => _inner.Qualify(schema, identifier);

        public string NextSequenceValue(string qualifiedSequence) => _inner.NextSequenceValue(qualifiedSequence);

        public string BooleanLiteral(bool value) => _inner.BooleanLiteral(value);

        public string NewGuid() => _inner.NewGuid();

        public string ShiftBySeconds(string instant, string seconds) => _inner.ShiftBySeconds(instant, seconds);

        public string NextChangeMarker(string previous) => _inner.NextChangeMarker(previous);

        public string Limit(string limitParameter, string? offsetParameter = null) =>
            _inner.Limit(limitParameter, offsetParameter);

        public string LikeIgnoringCase(string expression, string patternParameter) =>
            _inner.LikeIgnoringCase(expression, patternParameter);

        public string StartsWithOrdinal(string expression, string prefixParameter) =>
            _inner.StartsWithOrdinal(expression, prefixParameter);

        public string JsonText(string jsonExpression, string keyParameter) =>
            _inner.JsonText(jsonExpression, keyParameter);

        public string ReadWithoutWaiting(string table) => _inner.ReadWithoutWaiting(table);

        public string ReadWithoutHoldingLock(string table) => _inner.ReadWithoutHoldingLock(table);

        public string ShiftByDuration(string instant, string parameter, bool subtract = false) =>
            _inner.ShiftByDuration(instant, parameter, subtract);

        public void AddDuration(DbCommand command, string parameter, TimeSpan duration) =>
            AddParameter(command, parameter, SqlColumnType.Int64, duration.Ticks);

        public void AddParameter(DbCommand command, string parameter, SqlColumnType type, object? value)
        {
            var dbParam = command.CreateParameter();
            dbParam.ParameterName = parameter;
            dbParam.Value = value ?? DBNull.Value;
            command.Parameters.Add(dbParam);
        }

        public string KeysetAfter(IReadOnlyList<string> columns, IReadOnlyList<string> parameters) =>
            _inner.KeysetAfter(columns, parameters);

        public string InList(string expression, string parameter, SqlColumnType elementType) =>
            _inner.InList(expression, parameter, elementType);

        public void AddListParameter<T>(
            DbCommand command,
            string parameter,
            SqlColumnType elementType,
            IReadOnlyCollection<T> values
        ) => AddParameter(command, parameter, elementType, values);

        public DbParameter CreateListParameter<T>(
            string parameter,
            SqlColumnType elementType,
            IReadOnlyCollection<T> values
        ) => new FakeDbParameter { ParameterName = parameter, Value = values };

        public string InTuples(
            IReadOnlyList<string> expressions,
            string parameter,
            IReadOnlyList<SqlColumnType> elementTypes
        ) => _inner.InTuples(expressions, parameter, elementTypes);

        public IReadOnlyList<DbParameter> CreateTupleListParameters(
            string parameter,
            IReadOnlyList<SqlColumnType> elementTypes,
            IReadOnlyCollection<IReadOnlyList<object>> rows
        ) => [new FakeDbParameter { ParameterName = parameter, Value = rows }];

        public string Render(SqlLockedRead statement) => _inner.Render(statement);

        public string Render(SqlFencedTransition statement) => _inner.Render(statement);

        public string Render(SqlInsertIfAbsent statement) => _inner.Render(statement);

        public string Render(SqlInsertListIfAbsent statement) => _inner.Render(statement);

        public string Render(SqlClaimNext statement) => _inner.Render(statement);

        public string Render(SqlDeleteBatch statement) => _inner.Render(statement);

        public string Render(SqlUpsert statement) => _inner.Render(statement);

        public string Render(SqlClockedStatement statement) => _inner.Render(statement);

        public string Render(SqlInsert statement) => _inner.Render(statement);

        public string Render(SqlLockBatch statement) => _inner.Render(statement);

        public string Render(SqlTransactionLock statement) => _inner.Render(statement);

        public SqlErrorKind Classify(Exception exception) => _inner.Classify(exception);
    }

    private sealed class FakeDbConnection(
        Action? onExecute = null,
        Action<string>? onCommandText = null,
        Action? onNonQuery = null,
        Func<DbDataReader>? readerFactory = null
    ) : DbConnection
    {
        private ConnectionState _state = ConnectionState.Closed;

        [AllowNull]
        public override string ConnectionString
        {
            get;
            set => field = value ?? string.Empty;
        } = "Server=fake;";
        public override string Database => "fake";
        public override string DataSource => "fake";
        public override string ServerVersion => "1.0";
        public override ConnectionState State => _state;

        public override void ChangeDatabase(string databaseName) { }

        public override void Close() => _state = ConnectionState.Closed;

        public override void Open() => _state = ConnectionState.Open;

        public override Task OpenAsync(CancellationToken cancellationToken)
        {
            _state = ConnectionState.Open;
            return Task.CompletedTask;
        }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
            new FakeDbTransaction(this, isolationLevel);

        protected override DbCommand CreateDbCommand() =>
            new FakeDbCommand(this, onExecute, onCommandText, onNonQuery, readerFactory);
    }

    private sealed class FakeDbTransaction(FakeDbConnection connection, IsolationLevel isolationLevel) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => isolationLevel;
        protected override DbConnection DbConnection => connection;

        public override void Commit() { }

        public override void Rollback() { }
    }

    private sealed class FakeDbCommand(
        FakeDbConnection connection,
        Action? onExecute,
        Action<string>? onCommandText,
        Action? onNonQuery,
        Func<DbDataReader>? readerFactory
    ) : DbCommand
    {
        private readonly FakeParameterCollection _parameters = [];

        [AllowNull]
        public override string CommandText
        {
            get;
            set => field = value ?? string.Empty;
        } = string.Empty;
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; } = connection;
        protected override DbParameterCollection DbParameterCollection => _parameters;
        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel() { }

        public override int ExecuteNonQuery()
        {
            onCommandText?.Invoke(CommandText);
            onExecute?.Invoke();
            onNonQuery?.Invoke();
            return 0;
        }

        public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
        {
            onCommandText?.Invoke(CommandText);
            onExecute?.Invoke();
            onNonQuery?.Invoke();
            return Task.FromResult(0);
        }

        public override object? ExecuteScalar()
        {
            onCommandText?.Invoke(CommandText);
            onExecute?.Invoke();
            return null;
        }

        public override void Prepare() { }

        protected override DbParameter CreateDbParameter() => new FakeDbParameter();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        {
            onCommandText?.Invoke(CommandText);
            onExecute?.Invoke();
            return readerFactory?.Invoke() ?? new EmptyDbDataReader();
        }

        protected override Task<DbDataReader> ExecuteDbDataReaderAsync(
            CommandBehavior behavior,
            CancellationToken cancellationToken
        )
        {
            onCommandText?.Invoke(CommandText);
            onExecute?.Invoke();
            return Task.FromResult(readerFactory?.Invoke() ?? new EmptyDbDataReader());
        }
    }

    private sealed class FakeParameterCollection : DbParameterCollection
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

        public override bool Contains(string value) =>
            _items.Exists(p => string.Equals(p.ParameterName, value, StringComparison.Ordinal));

        public override void CopyTo(Array array, int index) => _items.ToArray().CopyTo(array, index);

        public override System.Collections.IEnumerator GetEnumerator() => _items.GetEnumerator();

        public override int IndexOf(object value) => _items.IndexOf((DbParameter)value);

        public override int IndexOf(string parameterName) =>
            _items.FindIndex(p => string.Equals(p.ParameterName, parameterName, StringComparison.Ordinal));

        public override void Insert(int index, object value) => _items.Insert(index, (DbParameter)value);

        public override void Remove(object value) => _items.Remove((DbParameter)value);

        public override void RemoveAt(int index) => _items.RemoveAt(index);

        public override void RemoveAt(string parameterName)
        {
            var index = IndexOf(parameterName);
            if (index >= 0)
            {
                _items.RemoveAt(index);
            }
        }

        protected override DbParameter GetParameter(int index) => _items[index];

        protected override DbParameter GetParameter(string parameterName) => _items[IndexOf(parameterName)];

        protected override void SetParameter(int index, DbParameter value) => _items[index] = value;

        protected override void SetParameter(string parameterName, DbParameter value) =>
            _items[IndexOf(parameterName)] = value;
    }

    private sealed class FakeDbParameter : DbParameter
    {
        public override DbType DbType { get; set; }
        public override ParameterDirection Direction { get; set; }
        public override bool IsNullable { get; set; }

        [AllowNull]
        public override string ParameterName
        {
            get;
            set => field = value ?? string.Empty;
        } = string.Empty;
        public override int Size { get; set; }

        [AllowNull]
        public override string SourceColumn
        {
            get;
            set => field = value ?? string.Empty;
        } = string.Empty;
        public override bool SourceColumnNullMapping { get; set; }
        public override object? Value { get; set; }

        public override void ResetDbType() { }
    }

    private sealed class AcceptedLeaseRowReader : EmptyDbDataReader
    {
        private int _resultSet;
        private bool _rowRead;

        public override bool Read()
        {
            if (_rowRead)
            {
                return false;
            }

            _rowRead = true;
            return true;
        }

        public override bool NextResult()
        {
            if (_resultSet >= 1)
            {
                return false;
            }

            _resultSet++;
            _rowRead = false;
            return true;
        }

        public override bool GetBoolean(int ordinal) => _resultSet == 1 && ordinal == 0;

        public override short GetInt16(int ordinal) => 1;

        public override int GetInt32(int ordinal) => 0;

        public override long GetInt64(int ordinal) => 1L;

        public override string GetString(int ordinal) => "worker";

        public override object GetValue(int ordinal) =>
            _resultSet == 0
                ? ordinal switch
                {
                    0 => 1L,
                    1 => (short)1,
                    2 => new DateTimeOffset(2026, 6, 1, 1, 0, 0, TimeSpan.Zero),
                    3 => 0,
                    _ => "worker",
                }
            : ordinal == 0 ? true
            : 1L;

        public override bool IsDBNull(int ordinal) => false;
    }

    private class EmptyDbDataReader : DbDataReader
    {
        public override int Depth => 0;
        public override int FieldCount => 0;
        public override bool HasRows => false;
        public override bool IsClosed => false;
        public override int RecordsAffected => 0;
        public override object this[int ordinal] => throw new NotSupportedException();
        public override object this[string name] => throw new NotSupportedException();

        public override bool GetBoolean(int ordinal) => throw new NotSupportedException();

        public override byte GetByte(int ordinal) => throw new NotSupportedException();

        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) =>
            throw new NotSupportedException();

        public override char GetChar(int ordinal) => throw new NotSupportedException();

        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) =>
            throw new NotSupportedException();

        public override string GetDataTypeName(int ordinal) => throw new NotSupportedException();

        public override DateTime GetDateTime(int ordinal) => throw new NotSupportedException();

        public override decimal GetDecimal(int ordinal) => throw new NotSupportedException();

        public override double GetDouble(int ordinal) => throw new NotSupportedException();

        public override System.Collections.IEnumerator GetEnumerator() => Array.Empty<object>().GetEnumerator();

        public override Type GetFieldType(int ordinal) => throw new NotSupportedException();

        public override float GetFloat(int ordinal) => throw new NotSupportedException();

        public override Guid GetGuid(int ordinal) => throw new NotSupportedException();

        public override short GetInt16(int ordinal) => throw new NotSupportedException();

        public override int GetInt32(int ordinal) => throw new NotSupportedException();

        public override long GetInt64(int ordinal) => throw new NotSupportedException();

        public override string GetName(int ordinal) => throw new NotSupportedException();

        public override int GetOrdinal(string name) => throw new NotSupportedException();

        public override string GetString(int ordinal) => throw new NotSupportedException();

        public override object GetValue(int ordinal) => throw new NotSupportedException();

        public override int GetValues(object[] values) => 0;

        public override bool IsDBNull(int ordinal) => true;

        public override bool NextResult() => false;

        public override bool Read() => false;
    }
}
