// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Headless.Authentication;
using Headless.Sql;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class RelationalStoreEdgeCaseTests : TestBase
{
    [Fact]
    public async Task should_report_absolute_expired_when_deadline_elapses_between_clock_status_and_cas_rotate()
    {
        var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var sessionId = Guid.NewGuid();
        var deadline = now.AddSeconds(1);

        var sessionRow = new object?[]
        {
            sessionId,
            "t1",
            null,
            "user-1",
            null,
            null,
            (short)SessionLifetimeClass.Standard,
            true,
            new byte[32],
            "v1",
            1L,
            now.AddMinutes(-10),
            null,
            deadline,
            deadline,
            null,
            null,
            null,
            null,
            "[]",
            null,
            null,
            null,
            null,
            null,
            null,
        };

        var clockChecks = 0;
        var dialect = _CreateDialect(sql =>
        {
            if (sql.StartsWith("LOCKED_READ:", StringComparison.Ordinal))
            {
                return [sessionRow];
            }

            if (sql.Contains("CASE WHEN", StringComparison.Ordinal))
            {
                clockChecks++;
                return clockChecks == 1
                    ?
                    [
                        [0, 0, 0, now],
                    ]
                    :
                    [
                        [1, 1, 0, deadline],
                    ];
            }

            if (sql.StartsWith("FENCED:", StringComparison.Ordinal))
            {
                // Simulate CAS miss because the deadline elapsed right after the first clock status read.
                return
                [
                    [false],
                ];
            }

            return [];
        });

        var store = new RelationalSessionStore(
            dialect,
            new TestRelationalOptions(),
            new FakeTimeProvider(now),
            "Headless.Authentication.PostgreSql"
        );

        var result = await store.RotateAsync(
            new SessionStoreRotateRequest
            {
                SessionId = sessionId,
                PresentedGeneration = 1,
                IdleLifetime = TimeSpan.FromMinutes(10),
                GraceWindow = TimeSpan.Zero,
                GracePolicy = SessionGracePolicy.Conflict,
            },
            AbortToken
        );

        result.Succeeded.Should().BeFalse();
        result.FailureReason.Should().Be(SessionRefreshFailureReason.AbsoluteExpired);
    }

    [Fact]
    public async Task should_not_report_already_confirmed_when_concurrent_deletes_race_with_pending_totp_upsert()
    {
        var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var enrollmentId = Guid.NewGuid();
        var insertAttempts = 0;

        // First two passes simulate conflict on INSERT followed by concurrent DisableAsync delete before FOR UPDATE;
        // the third pass succeeds.
        var dialect = _CreateDialect(sql =>
        {
            if (sql.StartsWith("INSERT_IF_ABSENT:", StringComparison.Ordinal))
            {
                insertAttempts++;

                if (insertAttempts <= 2)
                {
                    return
                    [
                        [0],
                    ];
                }

                return
                [
                    [1, "totp-race-user", "t1", enrollmentId, new byte[] { 1, 2, 3 }, now, null, null, null],
                ];
            }

            if (sql.StartsWith("LOCKED_READ:", StringComparison.Ordinal))
            {
                return [];
            }

            return [];
        });

        var store = new RelationalTotpStore(
            dialect,
            new TestRelationalOptions(),
            new FakeTimeProvider(now),
            "Headless.Authentication.PostgreSql"
        );

        var result = await store.BeginOrReusePendingAsync(
            new TotpStorePendingRequest
            {
                SubjectId = "totp-race-user",
                TenantId = "t1",
                EnrollmentId = enrollmentId,
                EncryptedSecret = new byte[] { 1, 2, 3 },
                SetupSessionId = null,
            },
            TimeSpan.FromMinutes(15),
            AbortToken
        );

        result.Status.Should().Be(TotpPendingUpsertStatus.Created);
        result.Record.Should().NotBeNull();

        // When concurrent deletes exhaust every retry pass, throw instead of falsely reporting AlreadyConfirmed.
        var perpetualRaceDialect = _CreateDialect(sql =>
        {
            if (sql.StartsWith("INSERT_IF_ABSENT:", StringComparison.Ordinal))
            {
                return
                [
                    [0],
                ];
            }

            return [];
        });

        var perpetualStore = new RelationalTotpStore(
            perpetualRaceDialect,
            new TestRelationalOptions(),
            new FakeTimeProvider(now),
            "Headless.Authentication.PostgreSql"
        );

        var act = () =>
            perpetualStore.BeginOrReusePendingAsync(
                new TotpStorePendingRequest
                {
                    SubjectId = "totp-race-user",
                    TenantId = "t1",
                    EnrollmentId = enrollmentId,
                    EncryptedSecret = new byte[] { 1, 2, 3 },
                    SetupSessionId = null,
                },
                TimeSpan.FromMinutes(15),
                AbortToken
            );

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Theory]
    [InlineData("PostgreSQL")]
    [InlineData("SQL Server")]
    public void should_clamp_idle_expires_at_to_absolute_expires_at_in_uncapped_session_insert_sql(string displayName)
    {
        SqlInsert? capturedInsert = null;
        var dialect = _CreateDialect(_ => []);
        dialect.DisplayName.Returns(displayName);
        dialect
            .Render(Arg.Any<SqlInsert>())
            .Returns(call =>
            {
                capturedInsert = call.Arg<SqlInsert>();
                return $"INSERT:{capturedInsert.Table}";
            });

        _ = new RelationalSessionStore(
            dialect,
            new TestRelationalOptions(),
            new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero)),
            "Headless.Authentication.Test"
        );

        capturedInsert.Should().NotBeNull();
        var columns = capturedInsert!.Columns.ToList();
        var values = capturedInsert.Values.ToList();
        var idleIndex = columns.IndexOf("idleexpiresat");
        var absoluteIndex = columns.IndexOf("absoluteexpiresat");

        idleIndex.Should().BeGreaterThanOrEqualTo(0);
        absoluteIndex.Should().BeGreaterThanOrEqualTo(0);

        var idleExpr = $"SHIFT({SqlDialectTokens.Now}, @IdleLifetime)";
        var absoluteExpr = $"SHIFT({SqlDialectTokens.Now}, @AbsoluteLifetime)";
        values[absoluteIndex].Should().Be(absoluteExpr);
        values[idleIndex].Should().Be($"CASE WHEN {idleExpr} < {absoluteExpr} THEN {idleExpr} ELSE {absoluteExpr} END");
    }

    [Fact]
    public async Task should_short_circuit_empty_and_batch_large_inputs_in_relational_get_active_ids()
    {
        var connectionsOpened = 0;
        var listBatches = new List<IReadOnlyCollection<Guid>>();
        var dialect = _CreateDialect(_ => []);
        dialect
            .CreateConnection(Arg.Any<string>())
            .Returns(_ =>
            {
                connectionsOpened++;
                return new FakeDbConnection(_ =>
                {
                    var lastBatch = listBatches[^1];
                    return
                    [
                        [lastBatch.First()],
                    ];
                });
            });
        dialect
            .When(d =>
                d.AddListParameter(
                    Arg.Any<DbCommand>(),
                    Arg.Any<string>(),
                    Arg.Any<SqlColumnType>(),
                    Arg.Any<IReadOnlyCollection<Guid>>()
                )
            )
            .Do(call => listBatches.Add(call.ArgAt<IReadOnlyCollection<Guid>>(3)));

        var store = new RelationalSessionStore(
            dialect,
            new TestRelationalOptions(),
            new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero)),
            "Headless.Authentication.PostgreSql"
        );

        // Empty and all-Guid.Empty inputs must return immediately without opening a connection.
        (await store.GetActiveIdsAsync([], AbortToken)).Should().BeEmpty();
        (await store.GetActiveIdsAsync([Guid.Empty, Guid.Empty], AbortToken)).Should().BeEmpty();
        connectionsOpened.Should().Be(0);

        // Deduplicates inputs, skips Guid.Empty, and chunks > ActiveIdsBatchSize into bounded batches.
        var distinctIds = Enumerable
            .Range(0, RelationalSessionStore.ActiveIdsBatchSize + 2)
            .Select(_ => Guid.NewGuid())
            .ToArray();
        var withDuplicates = distinctIds.Concat([distinctIds[0], Guid.Empty, distinctIds[^1]]).ToArray();

        var active = await store.GetActiveIdsAsync(withDuplicates, AbortToken);

        connectionsOpened.Should().Be(2);
        listBatches.Should().HaveCount(2);
        listBatches[0].Should().HaveCount(RelationalSessionStore.ActiveIdsBatchSize);
        listBatches[1].Should().HaveCount(2);
        active.Should().BeEquivalentTo([listBatches[0].First(), listBatches[1].First()]);
    }

    private static ISqlDialect _CreateDialect(Func<string, IReadOnlyList<object?[]>> execute)
    {
        var dialect = Substitute.For<ISqlDialect>();
        dialect.DisplayName.Returns("PostgreSQL");
        dialect.ConnectionType.Returns(typeof(FakeDbConnection));
        dialect.TransactionType.Returns(typeof(FakeDbTransaction));
        dialect.Name(Arg.Any<string>()).Returns(call => call.Arg<string>().ToLowerInvariant());
        dialect.Quote(Arg.Any<string>()).Returns(call => call.Arg<string>());
        dialect
            .Qualify(Arg.Any<string>(), Arg.Any<string>())
            .Returns(call => $"{call.ArgAt<string>(0)}.{call.ArgAt<string>(1)}");
        dialect.ReadWithoutHoldingLock(Arg.Any<string>()).Returns(call => call.Arg<string>());
        dialect
            .InList(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<SqlColumnType>())
            .Returns(call => $"{call.ArgAt<string>(0)} IN (@{call.ArgAt<string>(1)})");
        dialect
            .ShiftByDuration(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>())
            .Returns(call => $"SHIFT({call.ArgAt<string>(0)}, @{call.ArgAt<string>(1)})");
        dialect.Limit(Arg.Any<string>(), Arg.Any<string?>()).Returns("LIMIT @Limit");
        dialect.Render(Arg.Any<SqlInsert>()).Returns(call => $"INSERT:{call.Arg<SqlInsert>().Table}");
        dialect.Render(Arg.Any<SqlLockedRead>()).Returns(call => $"LOCKED_READ:{call.Arg<SqlLockedRead>().Table}");
        dialect
            .Render(Arg.Any<SqlFencedTransition>())
            .Returns(call => $"FENCED:{call.Arg<SqlFencedTransition>().Table}");
        dialect
            .Render(Arg.Any<SqlInsertIfAbsent>())
            .Returns(call => $"INSERT_IF_ABSENT:{call.Arg<SqlInsertIfAbsent>().Table}");
        dialect.Render(Arg.Any<SqlClockedStatement>()).Returns(call => call.Arg<SqlClockedStatement>().Sql);
        dialect.Render(Arg.Any<SqlDeleteBatch>()).Returns(call => $"DELETE_BATCH:{call.Arg<SqlDeleteBatch>().Table}");
        dialect.Render(Arg.Any<SqlTransactionLock>()).Returns("TX_LOCK");
        dialect.CreateConnection(Arg.Any<string>()).Returns(_ => new FakeDbConnection(execute));
        return dialect;
    }

    private sealed class TestRelationalOptions : RelationalAuthenticationOptions
    {
        public TestRelationalOptions()
            : base(
                "authentication_challenges",
                "authentication_sessions",
                "authentication_authenticators",
                "authentication_recovery_codes"
            )
        {
            ConnectionString = "Host=fake;";
        }
    }

    private sealed class FakeDbConnection(Func<string, IReadOnlyList<object?[]>> execute) : DbConnection
    {
        private ConnectionState _state = ConnectionState.Closed;

        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;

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

        protected override DbCommand CreateDbCommand() => new FakeDbCommand(this, execute);
    }

    private sealed class FakeDbTransaction(DbConnection connection, IsolationLevel isolationLevel) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => isolationLevel;

        protected override DbConnection DbConnection => connection;

        public override void Commit() { }

        public override void Rollback() { }
    }

    private sealed class FakeDbCommand(DbConnection connection, Func<string, IReadOnlyList<object?[]>> execute)
        : DbCommand
    {
        private readonly FakeDbParameterCollection _parameters = new();

        [AllowNull]
        public override string CommandText { get; set; } = string.Empty;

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
            _ = execute(CommandText);
            return 1;
        }

        public override object? ExecuteScalar()
        {
            var rows = execute(CommandText);
            return rows.Count > 0 && rows[0].Length > 0 ? rows[0][0] : null;
        }

        public override void Prepare() { }

        protected override DbParameter CreateDbParameter() => new FakeDbParameter();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) =>
            new FakeDbDataReader(execute(CommandText));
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

    private sealed class FakeDbParameterCollection : DbParameterCollection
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

        public override void CopyTo(Array array, int index) => ((ICollection)_items).CopyTo(array, index);

        public override IEnumerator GetEnumerator() => _items.GetEnumerator();

        public override int IndexOf(object value) => _items.IndexOf((DbParameter)value);

        public override int IndexOf(string parameterName) =>
            _items.FindIndex(p => string.Equals(p.ParameterName, parameterName, StringComparison.Ordinal));

        public override void Insert(int index, object value) => _items.Insert(index, (DbParameter)value);

        public override void Remove(object value) => _items.Remove((DbParameter)value);

        public override void RemoveAt(int index) => _items.RemoveAt(index);

        public override void RemoveAt(string parameterName)
        {
            var idx = IndexOf(parameterName);

            if (idx >= 0)
            {
                _items.RemoveAt(idx);
            }
        }

        protected override DbParameter GetParameter(int index) => _items[index];

        protected override DbParameter GetParameter(string parameterName) => _items[IndexOf(parameterName)];

        protected override void SetParameter(int index, DbParameter value) => _items[index] = value;

        protected override void SetParameter(string parameterName, DbParameter value) =>
            _items[IndexOf(parameterName)] = value;
    }

    private sealed class FakeDbDataReader(IReadOnlyList<object?[]> rows) : DbDataReader
    {
        private int _index = -1;

        public override int Depth => 0;

        public override int FieldCount => _index >= 0 && _index < rows.Count ? rows[_index].Length : 0;

        public override bool HasRows => rows.Count > 0;

        public override bool IsClosed => false;

        public override int RecordsAffected => 0;

        public override object this[int ordinal] => GetValue(ordinal);

        public override object this[string name] => throw new NotSupportedException();

        public override bool Read() => ++_index < rows.Count;

        public override Task<bool> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(Read());

        public override bool NextResult() => false;

        public override bool IsDBNull(int ordinal) => rows[_index][ordinal] is null;

        public override Task<bool> IsDBNullAsync(int ordinal, CancellationToken cancellationToken) =>
            Task.FromResult(IsDBNull(ordinal));

        public override object GetValue(int ordinal) => rows[_index][ordinal] ?? DBNull.Value;

        public override T GetFieldValue<T>(int ordinal) => (T)rows[_index][ordinal]!;

        public override Task<T> GetFieldValueAsync<T>(int ordinal, CancellationToken cancellationToken) =>
            Task.FromResult(GetFieldValue<T>(ordinal));

        public override bool GetBoolean(int ordinal) => (bool)rows[_index][ordinal]!;

        public override byte GetByte(int ordinal) => (byte)rows[_index][ordinal]!;

        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) =>
            throw new NotSupportedException();

        public override char GetChar(int ordinal) => (char)rows[_index][ordinal]!;

        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) =>
            throw new NotSupportedException();

        public override string GetDataTypeName(int ordinal) => GetFieldType(ordinal).Name;

        public override DateTime GetDateTime(int ordinal) => (DateTime)rows[_index][ordinal]!;

        public override decimal GetDecimal(int ordinal) => (decimal)rows[_index][ordinal]!;

        public override double GetDouble(int ordinal) => (double)rows[_index][ordinal]!;

        public override IEnumerator GetEnumerator() => throw new NotSupportedException();

        public override Type GetFieldType(int ordinal) => rows[_index][ordinal]?.GetType() ?? typeof(object);

        public override float GetFloat(int ordinal) => (float)rows[_index][ordinal]!;

        public override Guid GetGuid(int ordinal) => (Guid)rows[_index][ordinal]!;

        public override short GetInt16(int ordinal) => (short)rows[_index][ordinal]!;

        public override int GetInt32(int ordinal) => (int)rows[_index][ordinal]!;

        public override long GetInt64(int ordinal) => (long)rows[_index][ordinal]!;

        public override string GetName(int ordinal) => ordinal.ToString(CultureInfo.InvariantCulture);

        public override int GetOrdinal(string name) => throw new NotSupportedException();

        public override string GetString(int ordinal) => (string)rows[_index][ordinal]!;

        public override int GetValues(object[] values) => throw new NotSupportedException();
    }
}
