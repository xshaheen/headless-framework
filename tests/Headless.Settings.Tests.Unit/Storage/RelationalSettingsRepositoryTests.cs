// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Headless.Settings;
using Headless.Sql;
using Headless.Testing.Tests;

namespace Tests.Storage;

public sealed class RelationalSettingsRepositoryTests : TestBase
{
    [Theory]
    [InlineData("App.Theme ")]
    [InlineData("App\0Theme")]
    public async Task should_reject_non_portable_setting_name_before_opening_connection(string invalidName)
    {
        // given a dialect whose CreateConnection throws if any statement runs
        var dialect = _CreateDialect(() => throw new InvalidOperationException("connection should not open"));
        var repo = new RelationalSettingValueRecordRepository(
            new RelationalSettingsTables(dialect, new SettingsStorageOptions()),
            new TestRelationalSettingsOptions { ConnectionString = "test" },
            TimeProvider.System
        );
        var record = new SettingValueRecord(Guid.NewGuid(), invalidName, "dark", "Tenant", "t1");

        Func<Task>[] calls =
        [
            async () => _ = await repo.FindAsync(invalidName, "Tenant", "t1", AbortToken),
            async () => _ = await repo.FindAllAsync(invalidName, "Tenant", "t1", AbortToken),
            async () => _ = await repo.GetListAsync([invalidName], "Tenant", "t1", AbortToken),
            () => repo.InsertAsync(record, AbortToken),
            async () => _ = await repo.SaveIfVersionAsync([invalidName], "Tenant", "t1", "v1", [], [], [], AbortToken),
        ];

        // when / then
        foreach (var call in calls)
        {
            await call.Should().ThrowAsync<ArgumentException>();
        }
    }

    [Fact]
    public async Task should_throw_concurrency_exception_when_update_affects_zero_rows()
    {
        // given a connection where the UPDATE affects 0 rows (deleted concurrently)
        var dialect = _CreateDialect(() => new FakeDbConnection(nonQueryResult: 0));
        var repo = new RelationalSettingValueRecordRepository(
            new RelationalSettingsTables(dialect, new SettingsStorageOptions()),
            new TestRelationalSettingsOptions { ConnectionString = "test" },
            TimeProvider.System
        );
        var record = new SettingValueRecord(Guid.NewGuid(), "App.Theme", "dark", "Tenant", "t1");

        // when
        var act = () => repo.UpdateAsync(record, AbortToken);

        // then
        await act.Should().ThrowAsync<DBConcurrencyException>();
    }

    [Fact]
    public async Task should_translate_cancelled_database_exceptions_in_relational_repositories()
    {
        // given a cancelled token and a driver that reports command cancellation as DbException
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var token = cts.Token;

        var dialect = _CreateDialect(() => new FakeDbConnection(failOnCancel: true));
        var tables = new RelationalSettingsTables(dialect, new SettingsStorageOptions());
        var options = new TestRelationalSettingsOptions { ConnectionString = "test" };
        var defRepo = new RelationalSettingDefinitionRecordRepository(tables, options);
        var valRepo = new RelationalSettingValueRecordRepository(tables, options, TimeProvider.System);
        var val = new SettingValueRecord(Guid.NewGuid(), "App.Theme", "dark", "Tenant", "t1");
        var def = new SettingDefinitionRecord(
            Guid.NewGuid(),
            "App.Theme",
            "Theme",
            null,
            null,
            null,
            false,
            true,
            false,
            SettingScope.User
        );

        Func<Task>[] calls =
        [
            async () => _ = await defRepo.GetListAsync(token),
            () => defRepo.SaveAsync([def], [], [], token),
            async () => _ = await valRepo.FindAsync("App.Theme", "Tenant", "t1", token),
            async () => _ = await valRepo.GetListAsync("Tenant", "t1", token),
            () => valRepo.SaveAsync([val], [], [], token),
        ];

        // when / then
        foreach (var call in calls)
        {
            var ex = (await call.Should().ThrowAsync<OperationCanceledException>()).Which;
            ex.InnerException.Should().BeOfType<SimulatedSqlCancelException>();
        }
    }

    [Fact]
    public async Task should_not_translate_commit_fault_into_operation_canceled_exception()
    {
        // given a cancelled token where the failure happens during CommitAsync (outcome is unknown)
        using var cts = new CancellationTokenSource();
        var dialect = _CreateDialect(() => new FakeDbConnection(failOnCommit: true, commitCancelSource: cts));
        var tables = new RelationalSettingsTables(dialect, new SettingsStorageOptions());
        var options = new TestRelationalSettingsOptions { ConnectionString = "test" };
        var defRepo = new RelationalSettingDefinitionRecordRepository(tables, options);
        var def = new SettingDefinitionRecord(
            Guid.NewGuid(),
            "App.Theme",
            "Theme",
            null,
            null,
            null,
            false,
            true,
            false,
            SettingScope.User
        );

        // when
        var act = () => defRepo.SaveAsync([def], [], [], cts.Token);

        // then CommitAsync fault stays untranslated
        await act.Should().ThrowAsync<SimulatedSqlCancelException>();
    }

    [Fact]
    public async Task should_translate_bare_invalid_operation_exception_after_cancel_in_relational_sql_cancellation()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var fault = new InvalidOperationException("Operation cancelled by user.");

        RelationalSqlCancellation.IsCancellation(fault, cts.Token).Should().BeTrue();
        RelationalSqlCancellation.IsCancellation(fault, AbortToken).Should().BeFalse();
        RelationalSqlCancellation
            .IsCancellation(new ObjectDisposedException("connection"), cts.Token)
            .Should()
            .BeFalse();

        var thrown = await FluentActions
            .Awaiting(() => RelationalSqlCancellation.ObserveAsync(Task.FromException<int>(fault), cts.Token))
            .Should()
            .ThrowAsync<OperationCanceledException>();

        thrown.Which.InnerException.Should().BeSameAs(fault);
    }

    private static ISqlDialect _CreateDialect(Func<DbConnection> createConnection)
    {
        var dialect = Substitute.For<ISqlDialect>();
        dialect.Name(Arg.Any<string>()).Returns(call => call.Arg<string>());
        dialect.Quote(Arg.Any<string>()).Returns(call => $"[{call.Arg<string>()}]");
        dialect
            .Qualify(Arg.Any<string>(), Arg.Any<string>())
            .Returns(call => $"[{call.ArgAt<string>(0)}].[{call.ArgAt<string>(1)}]");
        dialect
            .InList(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<SqlColumnType>())
            .Returns(call => $"{call.ArgAt<string>(0)} IN (@{call.ArgAt<string>(1)})");
        dialect.Render(Arg.Any<SqlUpsert>()).Returns("SELECT 1;");
        dialect.CreateConnection(Arg.Any<string>()).Returns(_ => createConnection());

        return dialect;
    }

    private sealed class TestRelationalSettingsOptions : RelationalSettingsOptions;

    private sealed class SimulatedSqlCancelException() : DbException("Operation cancelled by user.");

    private sealed class FakeDbConnection(
        bool failOnCancel = false,
        int nonQueryResult = 1,
        bool failOnCommit = false,
        CancellationTokenSource? commitCancelSource = null
    ) : DbConnection
    {
        private ConnectionState _state = ConnectionState.Closed;

        [AllowNull]
        public override string ConnectionString { get; set; } = "";
        public override string Database => "test";
        public override string DataSource => "test";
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
            new FakeDbTransaction(this, failOnCommit, commitCancelSource);

        protected override ValueTask<DbTransaction> BeginDbTransactionAsync(
            IsolationLevel isolationLevel,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult<DbTransaction>(new FakeDbTransaction(this, failOnCommit, commitCancelSource));

        protected override DbCommand CreateDbCommand() => new FakeDbCommand(this, failOnCancel, nonQueryResult);
    }

    private sealed class FakeDbTransaction(
        DbConnection connection,
        bool failOnCommit,
        CancellationTokenSource? commitCancelSource
    ) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;
        protected override DbConnection DbConnection => connection;

        public override void Commit() { }

        public override async Task CommitAsync(CancellationToken cancellationToken = default)
        {
            if (failOnCommit)
            {
                if (commitCancelSource is not null)
                {
                    await commitCancelSource.CancelAsync().ConfigureAwait(false);
                }

                throw new SimulatedSqlCancelException();
            }
        }

        public override void Rollback() { }
    }

    private sealed class FakeDbCommand(DbConnection connection, bool failOnCancel, int nonQueryResult) : DbCommand
    {
        private readonly FakeParameterCollection _parameters = new();

        [AllowNull]
        public override string CommandText { get; set; } = "";
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; } = connection;
        protected override DbParameterCollection DbParameterCollection => _parameters;
        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel() { }

        public override int ExecuteNonQuery() => nonQueryResult;

        public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
        {
            return failOnCancel && cancellationToken.IsCancellationRequested
                ? Task.FromException<int>(new SimulatedSqlCancelException())
                : Task.FromResult(nonQueryResult);
        }

        public override object? ExecuteScalar() => null;

        public override void Prepare() { }

        protected override DbParameter CreateDbParameter() => new FakeParameter();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) =>
            new SingleShortRowReader((short)SqlUpsertOutcome.Updated);

        protected override Task<DbDataReader> ExecuteDbDataReaderAsync(
            CommandBehavior behavior,
            CancellationToken cancellationToken
        )
        {
            return failOnCancel && cancellationToken.IsCancellationRequested
                ? Task.FromException<DbDataReader>(new SimulatedSqlCancelException())
                : Task.FromResult<DbDataReader>(new SingleShortRowReader((short)SqlUpsertOutcome.Updated));
        }
    }

    private sealed class SingleShortRowReader(short value) : DbDataReader
    {
        private bool _read;

        public override int FieldCount => 1;
        public override bool HasRows => true;
        public override bool IsClosed => false;
        public override int RecordsAffected => 0;
        public override int Depth => 0;
        public override object this[int ordinal] => value;
        public override object this[string name] => value;

        public override bool Read()
        {
            if (_read)
            {
                return false;
            }

            _read = true;
            return true;
        }

        public override Task<bool> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(Read());

        public override short GetInt16(int ordinal) => value;

        public override bool NextResult() => false;

        public override Task<bool> NextResultAsync(CancellationToken cancellationToken) => Task.FromResult(false);

        public override bool GetBoolean(int ordinal) => false;

        public override byte GetByte(int ordinal) => 0;

        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => 0;

        public override char GetChar(int ordinal) => '\0';

        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => 0;

        public override string GetDataTypeName(int ordinal) => "smallint";

        public override DateTime GetDateTime(int ordinal) => default;

        public override decimal GetDecimal(int ordinal) => 0;

        public override double GetDouble(int ordinal) => 0;

        public override System.Collections.IEnumerator GetEnumerator() => Array.Empty<object>().GetEnumerator();

        public override Type GetFieldType(int ordinal) => typeof(short);

        public override float GetFloat(int ordinal) => 0;

        public override Guid GetGuid(int ordinal) => default;

        public override int GetInt32(int ordinal) => value;

        public override long GetInt64(int ordinal) => value;

        public override string GetName(int ordinal) => "outcome";

        public override int GetOrdinal(string name) => 0;

        public override string GetString(int ordinal) => "";

        public override object GetValue(int ordinal) => value;

        public override int GetValues(object[] values) => 0;

        public override bool IsDBNull(int ordinal) => false;
    }

    private sealed class FakeParameter : DbParameter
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

    private sealed class FakeParameterCollection : DbParameterCollection
    {
        private readonly List<object> _items = [];

        public override int Count => _items.Count;
        public override object SyncRoot => _items;

        public override int Add(object value)
        {
            _items.Add(value);
            return _items.Count - 1;
        }

        public override void AddRange(Array values)
        {
            foreach (var v in values)
            {
                _items.Add(v!);
            }
        }

        public override void Clear() => _items.Clear();

        public override bool Contains(object value) => _items.Contains(value);

        public override bool Contains(string value) => false;

        public override void CopyTo(Array array, int index) { }

        public override System.Collections.IEnumerator GetEnumerator() => _items.GetEnumerator();

        public override int IndexOf(object value) => _items.IndexOf(value);

        public override int IndexOf(string parameterName) => -1;

        public override void Insert(int index, object value) => _items.Insert(index, value);

        public override void Remove(object value) => _items.Remove(value);

        public override void RemoveAt(int index) => _items.RemoveAt(index);

        public override void RemoveAt(string parameterName) { }

        protected override DbParameter GetParameter(int index) => (DbParameter)_items[index];

        protected override DbParameter GetParameter(string parameterName) => throw new NotSupportedException();

        protected override void SetParameter(int index, DbParameter value) => _items[index] = value;

        protected override void SetParameter(string parameterName, DbParameter value) { }
    }
}
