// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using Headless.AuditLog;
using Headless.Sql;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class RelationalAuditLogRuntimeTests : TestBase
{
    [Fact]
    public void should_deduplicate_enlistment_warnings_per_host_instance_instead_of_process_wide()
    {
        // given — two independent hosts in the same process hitting the same missing transaction & provider mismatch
        var dialect = _CreateDialect(static () => new FakeDbConnection());
        var table = new RelationalAuditLogTable(
            dialect,
            new FakeRelationalOptions { ConnectionString = "Server=localhost" },
            new AuditLogStorageOptions(),
            AuditLogJsonColumnType.NvarcharMax
        );
        var options = Options.Create(
            new AuditLogOptions { MissingTransactionStrategy = MissingTransactionStrategy.Continue }
        );
        var missingAccessor = Substitute.For<IAmbientDbTransactionAccessor>();
        missingAccessor.TryResolve(Arg.Any<object>()).Returns(((DbConnection?)null, (DbTransaction?)null));

        var mismatchConnection = new OtherFakeDbConnection();
        var mismatchTransaction = Substitute.For<DbTransaction>();
        var mismatchAccessor = Substitute.For<IAmbientDbTransactionAccessor>();
        mismatchAccessor.TryResolve(Arg.Any<object>()).Returns((mismatchConnection, mismatchTransaction));

        using var hostALogs = new RecordingLoggerProvider();
        using var hostBLogs = new RecordingLoggerProvider();
        var hostA = new RelationalAuditLogEnlistment(
            table,
            options,
            missingAccessor,
            hostALogs.CreateLogger<RelationalAuditLogEnlistment>()
        );
        var hostB = new RelationalAuditLogEnlistment(
            table,
            options,
            missingAccessor,
            hostBLogs.CreateLogger<RelationalAuditLogEnlistment>()
        );

        // when — each host resolves twice for the same context type
        hostA.Resolve(new object(), typeof(HostSharedContext));
        hostA.Resolve(new object(), typeof(HostSharedContext));
        hostB.Resolve(new object(), typeof(HostSharedContext));
        hostB.Resolve(new object(), typeof(HostSharedContext));

        // then — each host warns once independently
        hostALogs.Entries.Should().ContainSingle(e => e.EventId.Name == "AuditLogProviderMissingAmbientTransaction");
        hostBLogs.Entries.Should().ContainSingle(e => e.EventId.Name == "AuditLogProviderMissingAmbientTransaction");

        // and the same per-host dedup holds for provider-mismatch warnings
        using var hostAMismatchLogs = new RecordingLoggerProvider();
        using var hostBMismatchLogs = new RecordingLoggerProvider();
        var hostAMismatch = new RelationalAuditLogEnlistment(
            table,
            options,
            mismatchAccessor,
            hostAMismatchLogs.CreateLogger<RelationalAuditLogEnlistment>()
        );
        var hostBMismatch = new RelationalAuditLogEnlistment(
            table,
            options,
            mismatchAccessor,
            hostBMismatchLogs.CreateLogger<RelationalAuditLogEnlistment>()
        );

        hostAMismatch.Resolve(new object(), typeof(HostSharedContext));
        hostBMismatch.Resolve(new object(), typeof(HostSharedContext));

        hostAMismatchLogs.Entries.Should().ContainSingle(e => e.EventId.Name == "AuditLogProviderMismatch");
        hostBMismatchLogs.Entries.Should().ContainSingle(e => e.EventId.Name == "AuditLogProviderMismatch");
    }

    [Fact]
    public async Task should_clear_purge_session_context_outside_transaction_after_rollback_when_delete_or_enable_throws()
    {
        var events = new List<string>();
        var failOnEnable = false;
        var dialect = _CreateDialect(() =>
            new FakeDbConnection(
                onNonQuery: (cmd, _) =>
                {
                    events.Add($"{cmd.CommandText}:tx={(cmd.Transaction is null ? "none" : "active")}");
                    if (failOnEnable && string.Equals(cmd.CommandText, "ENABLE_PURGE", StringComparison.Ordinal))
                    {
                        throw new FakeDbException("Enable timed out after setting context");
                    }

                    return 0;
                },
                onScalar: (cmd, _) =>
                {
                    events.Add($"{cmd.CommandText}:tx={(cmd.Transaction is null ? "none" : "active")}");
                    throw new FakeDbException("Delete failed");
                },
                onTransactionDispose: () => events.Add("TX_DISPOSED")
            )
        );
        var table = new RelationalAuditLogTable(
            dialect,
            new FakeRelationalOptions { ConnectionString = "Server=localhost" },
            new AuditLogStorageOptions(),
            AuditLogJsonColumnType.NvarcharMax
        );
        var statements = new AuditLogPurgeStatements("ENABLE_PURGE", "DELETE_EXPIRED", "DISABLE_PURGE");
        using var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var retention = new RelationalAuditLogRetention<object>(
            table,
            statements,
            new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero)),
            new AuditLogMetrics(services.GetRequiredService<IMeterFactory>()),
            new RelationalAuditLogStorageKind(AuditLogMetrics.StorageSqlServer)
        );

        var deleteAct = () => retention.PurgeAsync(TimeSpan.FromDays(30), limit: 10, AbortToken);

        await deleteAct.Should().ThrowAsync<FakeDbException>().WithMessage("Delete failed");
        events
            .Should()
            .Equal("ENABLE_PURGE:tx=active", "DELETE_EXPIRED:tx=active", "TX_DISPOSED", "DISABLE_PURGE:tx=none");

        events.Clear();
        failOnEnable = true;

        var enableAct = () => retention.PurgeAsync(TimeSpan.FromDays(30), limit: 10, AbortToken);

        await enableAct.Should().ThrowAsync<FakeDbException>().WithMessage("Enable timed out after setting context");
        events.Should().Equal("ENABLE_PURGE:tx=active", "TX_DISPOSED", "DISABLE_PURGE:tx=none");
    }

    [Fact]
    public async Task should_translate_cancelled_database_exceptions_to_operation_canceled_on_relational_audit_paths()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var sqlCancelFault = new FakeDbException("Operation cancelled by user.");
        var dialect = _CreateDialect(() =>
            new FakeDbConnection(
                onNonQuery: (_, _) => throw sqlCancelFault,
                onScalar: (_, _) => throw sqlCancelFault,
                onReader: (_, _) => throw sqlCancelFault
            )
        );
        var table = new RelationalAuditLogTable(
            dialect,
            new FakeRelationalOptions { ConnectionString = "Server=localhost" },
            new AuditLogStorageOptions(),
            AuditLogJsonColumnType.NvarcharMax
        );

        using var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var metrics = new AuditLogMetrics(services.GetRequiredService<IMeterFactory>());
        var writer = new RelationalAuditLogWriter(table, metrics, AuditLogMetrics.StorageSqlServer);
        var reader = new RelationalReadAuditLog<object>(table);
        var retention = new RelationalAuditLogRetention<object>(
            table,
            new AuditLogPurgeStatements(null, "DELETE_EXPIRED", null),
            new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero)),
            metrics,
            new RelationalAuditLogStorageKind(AuditLogMetrics.StorageSqlServer)
        );

        var writeAct = () =>
            writer.WriteAsync(
                [
                    new AuditLogEntryData
                    {
                        Action = "test",
                        CreatedAt = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero),
                    },
                ],
                cancellationToken: cts.Token
            );
        var readAct = () => reader.QueryAsync(new AuditLogQuery(), cts.Token);
        var purgeAct = () => retention.PurgeAsync(TimeSpan.FromDays(30), limit: 10, cts.Token);

        (await writeAct.Should().ThrowAsync<OperationCanceledException>())
            .Which.InnerException.Should()
            .BeSameAs(sqlCancelFault);
        (await readAct.Should().ThrowAsync<OperationCanceledException>())
            .Which.InnerException.Should()
            .BeSameAs(sqlCancelFault);
        (await purgeAct.Should().ThrowAsync<OperationCanceledException>())
            .Which.InnerException.Should()
            .BeSameAs(sqlCancelFault);

        // CommitAsync cancellation translation on writer and retention
        var commitDialect = _CreateDialect(() =>
            new FakeDbConnection(onNonQuery: (_, _) => 1, onScalar: (_, _) => 1, onCommit: () => throw sqlCancelFault)
        );
        var commitTable = new RelationalAuditLogTable(
            commitDialect,
            new FakeRelationalOptions { ConnectionString = "Server=localhost" },
            new AuditLogStorageOptions(),
            AuditLogJsonColumnType.NvarcharMax
        );
        var commitWriter = new RelationalAuditLogWriter(commitTable, metrics, AuditLogMetrics.StorageSqlServer);
        var commitRetention = new RelationalAuditLogRetention<object>(
            commitTable,
            new AuditLogPurgeStatements(null, "DELETE_EXPIRED", null),
            new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero)),
            metrics,
            new RelationalAuditLogStorageKind(AuditLogMetrics.StorageSqlServer)
        );

        var writeCommitAct = () =>
            commitWriter.WriteAsync(
                [
                    new AuditLogEntryData
                    {
                        Action = "test",
                        CreatedAt = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero),
                    },
                ],
                cancellationToken: cts.Token
            );
        var purgeCommitAct = () => commitRetention.PurgeAsync(TimeSpan.FromDays(30), limit: 10, cts.Token);

        (await writeCommitAct.Should().ThrowAsync<OperationCanceledException>())
            .Which.InnerException.Should()
            .BeSameAs(sqlCancelFault);
        (await purgeCommitAct.Should().ThrowAsync<OperationCanceledException>())
            .Which.InnerException.Should()
            .BeSameAs(sqlCancelFault);
    }

    [Fact]
    public async Task should_translate_bare_invalid_operation_exception_after_cancel_on_relational_audit_paths()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var sqlCancelFault = new InvalidOperationException("Operation cancelled by user.");

        RelationalAuditLogCancellation.IsCancellation(sqlCancelFault, cts.Token).Should().BeTrue();
        RelationalAuditLogCancellation.IsCancellation(sqlCancelFault, AbortToken).Should().BeFalse();
        RelationalAuditLogCancellation
            .IsCancellation(new ObjectDisposedException("connection"), cts.Token)
            .Should()
            .BeFalse();

        var dialect = _CreateDialect(() => new FakeDbConnection(onReader: (_, _) => throw sqlCancelFault));
        var table = new RelationalAuditLogTable(
            dialect,
            new FakeRelationalOptions { ConnectionString = "Server=localhost" },
            new AuditLogStorageOptions(),
            AuditLogJsonColumnType.NvarcharMax
        );
        var reader = new RelationalReadAuditLog<object>(table);

        var readAct = () => reader.QueryAsync(new AuditLogQuery(), cts.Token);

        (await readAct.Should().ThrowAsync<OperationCanceledException>())
            .Which.InnerException.Should()
            .BeSameAs(sqlCancelFault);
    }

    [Fact]
    public async Task should_return_zero_without_underflow_when_purge_older_than_exceeds_clock_range()
    {
        var opened = false;
        var dialect = _CreateDialect(() =>
        {
            opened = true;
            return new FakeDbConnection();
        });
        var table = new RelationalAuditLogTable(
            dialect,
            new FakeRelationalOptions { ConnectionString = "Server=localhost" },
            new AuditLogStorageOptions(),
            AuditLogJsonColumnType.NvarcharMax
        );
        using var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var retention = new RelationalAuditLogRetention<object>(
            table,
            new AuditLogPurgeStatements(null, "DELETE_EXPIRED", null),
            new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero)),
            new AuditLogMetrics(services.GetRequiredService<IMeterFactory>()),
            new RelationalAuditLogStorageKind(AuditLogMetrics.StorageSqlServer)
        );

        var deleted = await retention.PurgeAsync(TimeSpan.MaxValue, limit: 10, AbortToken);

        deleted.Should().Be(0);
        opened.Should().BeFalse();
    }

    private sealed class HostSharedContext;

    private sealed class FakeRelationalOptions : RelationalAuditLogOptions;

    private sealed class FakeDbException(string message) : DbException(message);

    private static ISqlDialect _CreateDialect(Func<DbConnection> createConnection)
    {
        var dialect = Substitute.For<ISqlDialect>();
        dialect.DisplayName.Returns("Fake");
        dialect.ConnectionType.Returns(typeof(FakeDbConnection));
        dialect.TransactionType.Returns(typeof(FakeDbTransaction));
        dialect.CreateConnection(Arg.Any<string>()).Returns(_ => createConnection());
        dialect.Quote(Arg.Any<string>()).Returns(call => $"[{call.Arg<string>()}]");
        dialect
            .Qualify(Arg.Any<string>(), Arg.Any<string>())
            .Returns(call => $"[{call.ArgAt<string>(0)}].[{call.ArgAt<string>(1)}]");
        dialect.Name(Arg.Any<string>()).Returns(call => call.Arg<string>());
        dialect
            .When(d =>
                d.AddParameter(Arg.Any<DbCommand>(), Arg.Any<string>(), Arg.Any<SqlColumnType>(), Arg.Any<object?>())
            )
            .Do(call =>
            {
                var command = call.ArgAt<DbCommand>(0);
                var parameter = command.CreateParameter();
                parameter.ParameterName = call.ArgAt<string>(1);
                parameter.Value = call.ArgAt<object?>(3) ?? DBNull.Value;
                command.Parameters.Add(parameter);
            });
        return dialect;
    }

    private sealed class FakeDbConnection(
        Func<DbCommand, CancellationToken, int>? onNonQuery = null,
        Func<DbCommand, CancellationToken, object?>? onScalar = null,
        Func<DbCommand, CancellationToken, DbDataReader>? onReader = null,
        Action? onCommit = null,
        Action? onTransactionDispose = null
    ) : DbConnection
    {
        private ConnectionState _state = ConnectionState.Closed;

        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "audit";
        public override string DataSource => "localhost";
        public override string ServerVersion => "1.0";
        public override ConnectionState State => _state;

        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

        public override void Close() => _state = ConnectionState.Closed;

        public override void Open() => _state = ConnectionState.Open;

        public override Task OpenAsync(CancellationToken cancellationToken)
        {
            _state = ConnectionState.Open;
            return Task.CompletedTask;
        }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
            new FakeDbTransaction(this, onCommit, onTransactionDispose);

        protected override ValueTask<DbTransaction> BeginDbTransactionAsync(
            IsolationLevel isolationLevel,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult<DbTransaction>(new FakeDbTransaction(this, onCommit, onTransactionDispose));

        protected override DbCommand CreateDbCommand() => new FakeDbCommand(this, onNonQuery, onScalar, onReader);
    }

    private sealed class OtherFakeDbConnection : DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "other";
        public override string DataSource => "localhost";
        public override string ServerVersion => "1.0";
        public override ConnectionState State => ConnectionState.Open;

        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

        public override void Close() { }

        public override void Open() { }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
            throw new NotSupportedException();

        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
    }

    private sealed class FakeDbTransaction(DbConnection connection, Action? onCommit, Action? onDispose) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;
        protected override DbConnection DbConnection => connection;

        public override void Commit() => onCommit?.Invoke();

        public override Task CommitAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                onCommit?.Invoke();
                return Task.CompletedTask;
            }
            catch (Exception ex)
            {
                return Task.FromException(ex);
            }
        }

        public override void Rollback() { }

        public override Task RollbackAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                onDispose?.Invoke();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class FakeDbCommand(
        DbConnection connection,
        Func<DbCommand, CancellationToken, int>? onNonQuery,
        Func<DbCommand, CancellationToken, object?>? onScalar,
        Func<DbCommand, CancellationToken, DbDataReader>? onReader
    ) : DbCommand
    {
        private readonly FakeDbParameterCollection _parameters = new();

        [AllowNull]
        public override string CommandText { get; set; } = string.Empty;
        public override int CommandTimeout { get; set; } = 30;
        public override CommandType CommandType { get; set; } = CommandType.Text;
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; } = connection;
        protected override DbParameterCollection DbParameterCollection => _parameters;
        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel() { }

        public override void Prepare() { }

        public override int ExecuteNonQuery() => onNonQuery?.Invoke(this, CancellationToken.None) ?? 0;

        public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
        {
            try
            {
                return Task.FromResult(onNonQuery?.Invoke(this, cancellationToken) ?? 0);
            }
            catch (Exception ex)
            {
                return Task.FromException<int>(ex);
            }
        }

        public override object? ExecuteScalar() => onScalar?.Invoke(this, CancellationToken.None);

        public override Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken)
        {
            try
            {
                return Task.FromResult(onScalar?.Invoke(this, cancellationToken));
            }
            catch (Exception ex)
            {
                return Task.FromException<object?>(ex);
            }
        }

        protected override DbParameter CreateDbParameter() => new FakeDbParameter();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) =>
            onReader?.Invoke(this, CancellationToken.None) ?? throw new NotSupportedException();

        protected override Task<DbDataReader> ExecuteDbDataReaderAsync(
            CommandBehavior behavior,
            CancellationToken cancellationToken
        )
        {
            try
            {
                return Task.FromResult(onReader?.Invoke(this, cancellationToken) ?? throw new NotSupportedException());
            }
            catch (Exception ex)
            {
                return Task.FromException<DbDataReader>(ex);
            }
        }
    }

    private sealed class FakeDbParameterCollection : DbParameterCollection
    {
        private readonly List<DbParameter> _items = [];
        public override int Count => _items.Count;
        public override object SyncRoot => this;

        public override int Add(object value)
        {
            _items.Add((DbParameter)value);
            return _items.Count - 1;
        }

        public override void AddRange(Array values)
        {
            foreach (var v in values)
            {
                Add(v!);
            }
        }

        public override void Clear() => _items.Clear();

        public override bool Contains(object value) => _items.Contains((DbParameter)value);

        public override bool Contains(string value) =>
            _items.Exists(p => string.Equals(p.ParameterName, value, StringComparison.Ordinal));

        public override void CopyTo(Array array, int index) =>
            ((System.Collections.ICollection)_items).CopyTo(array, index);

        public override System.Collections.IEnumerator GetEnumerator() => _items.GetEnumerator();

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

    private sealed class FakeDbParameter : DbParameter
    {
        public override DbType DbType { get; set; }
        public override ParameterDirection Direction { get; set; }
        public override bool IsNullable { get; set; }

        [AllowNull]
        public override string ParameterName { get; set; } = string.Empty;
        public override int Size { get; set; }

        [AllowNull]
        public override string SourceColumn { get; set; } = string.Empty;
        public override bool SourceColumnNullMapping { get; set; }
        public override object? Value { get; set; }

        public override void ResetDbType() { }
    }
}
