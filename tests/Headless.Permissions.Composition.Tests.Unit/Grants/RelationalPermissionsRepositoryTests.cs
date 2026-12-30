// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Headless.Permissions;
using Headless.Sql;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Grants;

public sealed class RelationalPermissionsRepositoryTests : TestBase
{
    [Theory]
    [InlineData("Users.Create ")]
    [InlineData("Users\0Create")]
    public async Task should_reject_non_portable_permission_name_before_opening_connection(string invalidName)
    {
        // given a dialect whose CreateConnection throws if any statement runs
        var dialect = _CreateDialect(() => throw new InvalidOperationException("connection should not open"));
        var repo = new RelationalPermissionGrantRepository(
            new RelationalPermissionsTables(dialect, new PermissionsStorageOptions()),
            new TestRelationalPermissionsOptions { ConnectionString = "test" },
            new ServiceCollection().BuildServiceProvider(),
            TimeProvider.System
        );
        var grant = new PermissionGrantRecord(Guid.NewGuid(), invalidName, "Role", "admin", isGranted: true);

        Func<Task>[] calls =
        [
            async () => _ = await repo.FindAsync(invalidName, "Role", "admin", AbortToken),
            async () => _ = await repo.GetListAsync([invalidName], "Role", "admin", AbortToken),
            async () => _ = await repo.GetListAsync([invalidName], "Role", ["admin"], AbortToken),
            async () =>
                _ = await repo.GetListEnlistedAsync(
                    Substitute.For<IUnitOfWork>(),
                    [invalidName],
                    "Role",
                    ["admin"],
                    AbortToken
                ),
            () => repo.InsertAsync(grant, AbortToken),
            async () => _ = await repo.SaveIfVersionAsync([invalidName], "Role", "admin", "v1", [], [], AbortToken),
        ];

        // when / then
        foreach (var call in calls)
        {
            await call.Should().ThrowAsync<ArgumentException>();
        }
    }

    [Fact]
    public async Task should_reject_null_or_empty_provider_key_in_get_list_by_names_and_provider_keys_before_opening_connection()
    {
        // given a dialect whose CreateConnection throws if any statement runs
        var dialect = _CreateDialect(() => throw new InvalidOperationException("connection should not open"));
        var repo = new RelationalPermissionGrantRepository(
            new RelationalPermissionsTables(dialect, new PermissionsStorageOptions()),
            new TestRelationalPermissionsOptions { ConnectionString = "test" },
            new ServiceCollection().BuildServiceProvider(),
            TimeProvider.System
        );

        // when
        var withNullKey = () => repo.GetListAsync(["Users.Read"], "Role", ["admin", null!], AbortToken);
        var withEmptyKey = () => repo.GetListAsync(["Users.Read"], "Role", ["admin", ""], AbortToken);
        var withEmptyKeys = await repo.GetListAsync(["Users.Read"], "Role", [], AbortToken);

        // then
        await withNullKey.Should().ThrowExactlyAsync<ArgumentNullException>();
        await withEmptyKey.Should().ThrowExactlyAsync<ArgumentException>();
        withEmptyKeys.Should().BeEmpty();
    }

    [Fact]
    public async Task should_validate_arguments_and_unit_of_work_in_get_list_enlisted_by_names_and_provider_keys()
    {
        // given a dialect whose CreateConnection throws if any statement runs
        var dialect = _CreateDialect(() => throw new InvalidOperationException("connection should not open"));
        var repo = new RelationalPermissionGrantRepository(
            new RelationalPermissionsTables(dialect, new PermissionsStorageOptions()),
            new TestRelationalPermissionsOptions { ConnectionString = "test" },
            new ServiceCollection().BuildServiceProvider(),
            TimeProvider.System
        );
        var nonRelationalUnit = Substitute.For<IUnitOfWork>();
        nonRelationalUnit.State.Returns(UnitOfWorkState.Active);

        // when
        var withNullNames = () => repo.GetListEnlistedAsync(nonRelationalUnit, null!, "Role", ["admin"], AbortToken);
        var withNullName = () =>
            repo.GetListEnlistedAsync(nonRelationalUnit, ["Users.Read", null!], "Role", ["admin"], AbortToken);
        var withNullKeys = () =>
            repo.GetListEnlistedAsync(
                nonRelationalUnit,
                ["Users.Read"],
                "Role",
                (IReadOnlyCollection<string>)null!,
                AbortToken
            );
        var withNullKey = () =>
            repo.GetListEnlistedAsync(nonRelationalUnit, ["Users.Read"], "Role", ["admin", null!], AbortToken);
        var withEmptyKey = () =>
            repo.GetListEnlistedAsync(nonRelationalUnit, ["Users.Read"], "Role", ["admin", ""], AbortToken);
        var withPaddedKey = () =>
            repo.GetListEnlistedAsync(nonRelationalUnit, ["Users.Read"], "Role", ["admin "], AbortToken);
        var withPaddedProvider = () =>
            repo.GetListEnlistedAsync(nonRelationalUnit, ["Users.Read"], "Role ", ["admin"], AbortToken);
        var withNullUnit = () => repo.GetListEnlistedAsync(null!, ["Users.Read"], "Role", ["admin"], AbortToken);
        var withNullUnitAndEmptyInputs = () => repo.GetListEnlistedAsync(null!, [], "Role", [], AbortToken);
        var withNonRelationalUnit = () =>
            repo.GetListEnlistedAsync(nonRelationalUnit, ["Users.Read"], "Role", ["admin"], AbortToken);
        var withNonRelationalUnitAndEmptyNames = () =>
            repo.GetListEnlistedAsync(nonRelationalUnit, [], "Role", ["admin"], AbortToken);
        var withNonRelationalUnitAndEmptyKeys = () =>
            repo.GetListEnlistedAsync(nonRelationalUnit, ["Users.Read"], "Role", [], AbortToken);

        // then
        await withNullNames.Should().ThrowExactlyAsync<ArgumentNullException>();
        await withNullName.Should().ThrowExactlyAsync<ArgumentNullException>();
        await withNullKeys.Should().ThrowExactlyAsync<ArgumentNullException>();
        await withNullKey.Should().ThrowExactlyAsync<ArgumentNullException>();
        await withEmptyKey.Should().ThrowExactlyAsync<ArgumentException>();
        await withPaddedKey.Should().ThrowExactlyAsync<ArgumentException>();
        await withPaddedProvider.Should().ThrowExactlyAsync<ArgumentException>();
        await withNullUnit.Should().ThrowExactlyAsync<ArgumentNullException>();
        await withNullUnitAndEmptyInputs.Should().ThrowExactlyAsync<ArgumentNullException>();
        await withNonRelationalUnit.Should().ThrowExactlyAsync<InvalidOperationException>();
        await withNonRelationalUnitAndEmptyNames.Should().ThrowExactlyAsync<InvalidOperationException>();
        await withNonRelationalUnitAndEmptyKeys.Should().ThrowExactlyAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task should_translate_cancelled_database_exceptions_in_relational_repositories()
    {
        // given a driver that throws a DbException when the caller's token cancels mid-command
        var options = new TestRelationalPermissionsOptions { ConnectionString = "test" };
        var grant = new PermissionGrantRecord(Guid.NewGuid(), "Orders.Edit", "Role", "admin", isGranted: true);
        var group = new PermissionGroupDefinitionRecord(Guid.NewGuid(), "Orders", "Orders");

        Func<
            RelationalPermissionDefinitionRecordRepository,
            RelationalPermissionGrantRepository,
            CancellationToken,
            Task
        >[] calls =
        [
            async (d, _, ct) =>
            {
                await d.GetPermissionsListAsync(ct);
            },
            async (d, _, ct) =>
            {
                await d.GetGroupsListAsync(ct);
            },
            (d, _, ct) => d.SaveAsync([group], [], [], [], [], [], ct),
            async (_, g, ct) =>
            {
                await g.FindAsync("Orders.Edit", "Role", "admin", ct);
            },
            async (_, g, ct) =>
            {
                await g.GetListAsync("Role", "admin", ct);
            },
            (_, g, ct) => g.SaveAsync([grant], [], ct),
        ];

        // when / then
        foreach (var call in calls)
        {
            using var cts = new CancellationTokenSource();
            var dialect = _CreateDialect(() => new CancellingDbConnection(cts, failOnCommit: false));
            var tables = new RelationalPermissionsTables(dialect, new PermissionsStorageOptions());
            var defRepo = new RelationalPermissionDefinitionRecordRepository(tables, options);
            var grantRepo = new RelationalPermissionGrantRepository(
                tables,
                options,
                new ServiceCollection().BuildServiceProvider(),
                TimeProvider.System
            );

            var ex = (
                await ((Func<Task>)(() => call(defRepo, grantRepo, cts.Token)))
                    .Should()
                    .ThrowAsync<OperationCanceledException>()
            ).Which;
            ex.InnerException.Should().BeOfType<SimulatedSqlCancelException>();
        }
    }

    [Fact]
    public async Task should_not_translate_commit_fault_into_operation_canceled_exception()
    {
        // given a cancelled token where the failure happens during CommitAsync (outcome is unknown)
        using var cts = new CancellationTokenSource();
        var dialect = _CreateDialect(() => new CancellingDbConnection(cts, failOnCommit: true));
        var tables = new RelationalPermissionsTables(dialect, new PermissionsStorageOptions());
        var options = new TestRelationalPermissionsOptions { ConnectionString = "test" };
        var defRepo = new RelationalPermissionDefinitionRecordRepository(tables, options);
        var group = new PermissionGroupDefinitionRecord(Guid.NewGuid(), "Orders", "Orders");

        // when
        var act = () => defRepo.SaveAsync([group], [], [], [], [], [], cts.Token);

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
        dialect.ConnectionType.Returns(typeof(DbConnection));
        dialect.TransactionType.Returns(typeof(DbTransaction));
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

    private sealed class TestRelationalPermissionsOptions : RelationalPermissionsOptions;

    private sealed class SimulatedSqlCancelException() : DbException("Operation cancelled by user.");

    private sealed class CancellingDbConnection(CancellationTokenSource cts, bool failOnCommit) : DbConnection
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
            new CancellingDbTransaction(this, cts, failOnCommit);

        protected override ValueTask<DbTransaction> BeginDbTransactionAsync(
            IsolationLevel isolationLevel,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult<DbTransaction>(new CancellingDbTransaction(this, cts, failOnCommit));

        protected override DbCommand CreateDbCommand() => new CancellingDbCommand(this, cts, failOnCommit);
    }

    private sealed class CancellingDbTransaction(
        DbConnection connection,
        CancellationTokenSource cts,
        bool failOnCommit
    ) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        protected override DbConnection DbConnection => connection;

        public override void Commit() { }

        public override async Task CommitAsync(CancellationToken cancellationToken = default)
        {
            if (failOnCommit)
            {
                await cts.CancelAsync().ConfigureAwait(false);
                throw new SimulatedSqlCancelException();
            }
        }

        public override void Rollback() { }
    }

    private sealed class CancellingDbCommand(DbConnection connection, CancellationTokenSource cts, bool failOnCommit)
        : DbCommand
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

        public override int ExecuteNonQuery() => 1;

        public override async Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
        {
            if (!failOnCommit)
            {
                await cts.CancelAsync().ConfigureAwait(false);
                throw new SimulatedSqlCancelException();
            }

            return 1;
        }

        public override object? ExecuteScalar() => null;

        public override void Prepare() { }

        protected override DbParameter CreateDbParameter() => new FakeParameter();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) =>
            throw new SimulatedSqlCancelException();

        protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(
            CommandBehavior behavior,
            CancellationToken cancellationToken
        )
        {
            if (!failOnCommit)
            {
                await cts.CancelAsync().ConfigureAwait(false);
                throw new SimulatedSqlCancelException();
            }

            throw new InvalidOperationException("unexpected reader");
        }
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
