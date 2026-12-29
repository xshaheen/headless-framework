// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Transactions;
using Headless.AuditLog;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Tests;

[Collection<PostgreSqlAuditLogFixture>]
public sealed class PostgreSqlAuditLogAtomicityTests(PostgreSqlAuditLogFixture fixture) : TestBase
{
    private const string _Schema = "audit_log_pg_atomicity";

    [Theory]
    [InlineData(MissingTransactionStrategy.Continue, false, 0)]
    [InlineData(MissingTransactionStrategy.Continue, true, 1)]
    [InlineData(MissingTransactionStrategy.Throw, false, 0)]
    public async Task should_enroll_in_ambient_transaction_and_match_its_outcome(
        MissingTransactionStrategy strategy,
        bool commit,
        long expectedRows
    )
    {
        // given — custom ambient accessor hands the store our test-owned connection and transaction
        var accessor = new TestAmbientAccessor();
        using var host = await _StartHostAsync(accessor, strategy);

        await using var sharedConnection = new NpgsqlConnection(fixture.ConnectionString);
        await sharedConnection.OpenAsync(AbortToken);
        await using var sharedTransaction = await sharedConnection.BeginTransactionAsync(AbortToken);
        accessor.Connection = sharedConnection;
        accessor.Transaction = sharedTransaction;

        await using var scope = host.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IAuditLogStore>();
        var action = $"atomicity.{strategy}.{commit}";

        // when
        await store.SaveAsync([_NewEntry(action)], savingContext: new object(), AbortToken);

        if (commit)
        {
            await sharedTransaction.CommitAsync(AbortToken);
        }
        else
        {
            await sharedTransaction.RollbackAsync(AbortToken);
        }

        // then
        (await _CountRowsByActionAsync(action)).Should().Be(expectedRows);
    }

    [Theory]
    [InlineData(false, "atomicity.standalone")]
    [InlineData(true, "atomicity.mismatch_fallback")]
    public async Task should_fall_back_to_own_connection_when_ambient_transaction_cannot_be_enrolled(
        bool mismatchedDriver,
        string action
    )
    {
        // given — both connection and transaction are non-null stubs in the mismatch case to reach the driver type check
        var accessor = _CreateUnavailableAccessor(mismatchedDriver);
        using var host = await _StartHostAsync(accessor);
        await using var scope = host.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IAuditLogStore>();

        // when
        await store.SaveAsync([_NewEntry(action)], savingContext: new object(), AbortToken);

        // then
        (await _CountRowsByActionAsync(action)).Should().Be(1);
    }

    [Fact]
    public async Task should_keep_a_synchronous_save_when_a_callers_transaction_scope_rolls_back()
    {
        // given
        const string action = "atomicity.scope_sync";
        using var host = await _StartHostAsync(_CreateUnavailableAccessor(mismatchedDriver: false));
        await using var services = host.Services.CreateAsyncScope();
        var store = services.ServiceProvider.GetRequiredService<IAuditLogStore>();

        // when
        saveInsideAScope();

        // then
        (await _CountRowsByActionAsync(action)).Should().Be(1);

        void saveInsideAScope()
        {
            using var scope = new TransactionScope();
            store.Save([_NewEntry(action)], savingContext: new object());
        }
    }

    [Theory]
    [InlineData(false, false, "atomicity.strict_missing", "*has no active transaction*")]
    [InlineData(false, true, "atomicity.strict_sync", "*has no active transaction*")]
    [InlineData(true, false, "atomicity.strict_mismatch", $"*{nameof(NonNpgsqlConnectionStub)}*not NpgsqlConnection*")]
    public async Task should_throw_and_write_nothing_when_strategy_is_throw_and_enrollment_is_unavailable(
        bool mismatchedDriver,
        bool synchronous,
        string action,
        string expectedMessage
    )
    {
        // given
        var accessor = _CreateUnavailableAccessor(mismatchedDriver);
        using var host = await _StartHostAsync(accessor, MissingTransactionStrategy.Throw);
        await using var scope = host.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IAuditLogStore>();

        // when / then
        if (synchronous)
        {
            var act = () => store.Save([_NewEntry(action)], savingContext: new object());
            act.Should().Throw<InvalidOperationException>().WithMessage(expectedMessage);
        }
        else
        {
            var act = () => store.SaveAsync([_NewEntry(action)], savingContext: new object(), AbortToken);
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage(expectedMessage);
        }

        (await _CountRowsByActionAsync(action)).Should().Be(0);
    }

    [Fact]
    public async Task should_warn_once_per_context_type_when_strategy_is_continue_and_no_transaction()
    {
        // given — a context type no other test uses, because the warning is deduplicated process-wide
        var accessor = new TestAmbientAccessor();
        using var logs = new RecordingLoggerProvider(minLevel: LogLevel.Warning);
        using var host = await _StartHostAsync(accessor, MissingTransactionStrategy.Continue, logs);

        await using var scope = host.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IAuditLogStore>();

        // when
        await store.SaveAsync([_NewEntry("atomicity.warn_once")], new WarnOnceSavingContext(), AbortToken);
        await store.SaveAsync([_NewEntry("atomicity.warn_once")], new WarnOnceSavingContext(), AbortToken);

        // then
        (await _CountRowsByActionAsync("atomicity.warn_once")).Should().Be(2);
        logs.Entries.Should()
            .ContainSingle(entry =>
                entry.Level == LogLevel.Warning
                && entry.EventId.Name == "AuditLogProviderMissingAmbientTransaction"
                && entry.Message.Contains(typeof(WarnOnceSavingContext).FullName!, StringComparison.Ordinal)
            );
    }

    [Fact]
    public async Task should_fail_startup_when_strategy_is_throw_and_no_accessor_is_registered()
    {
        // given
        using var host = PostgreSqlTestDatabase.CreateHost(
            fixture.ConnectionString,
            _Schema,
            configureOptions: options => options.MissingTransactionStrategy = MissingTransactionStrategy.Throw
        );

        // when
        var act = () => host.StartAsync(AbortToken);

        // then
        (await act.Should().ThrowAsync<Exception>())
            .Which.ToString()
            .Should()
            .Contain(nameof(IAmbientDbTransactionAccessor))
            .And.Contain(nameof(AuditLogOptions.MissingTransactionStrategy));
    }

    private Task<IHost> _StartHostAsync(
        IAmbientDbTransactionAccessor accessor,
        MissingTransactionStrategy strategy = MissingTransactionStrategy.Continue,
        ILoggerProvider? loggerProvider = null
    )
    {
        return PostgreSqlTestDatabase.StartHostAsync(
            fixture.ConnectionString,
            _Schema,
            configureOptions: options => options.MissingTransactionStrategy = strategy,
            configureBuilder: builder =>
            {
                if (loggerProvider is not null)
                {
                    builder.Logging.AddProvider(loggerProvider);
                }

                // Override the default null/missing accessor with the test-owned one so the store can enroll.
                builder.Services.AddSingleton(accessor);
            },
            cancellationToken: AbortToken
        );
    }

    private static TestAmbientAccessor _CreateUnavailableAccessor(bool mismatchedDriver)
    {
        if (!mismatchedDriver)
        {
            return new TestAmbientAccessor();
        }

        var fakeConnection = new NonNpgsqlConnectionStub();
        return new TestAmbientAccessor
        {
            Connection = fakeConnection,
            Transaction = new NonNpgsqlTransactionStub(fakeConnection),
        };
    }

    private static AuditLogEntryData _NewEntry(string action)
    {
        return new()
        {
            Action = action,
            ChangeType = AuditChangeType.Created,
            EntityType = "AtomicityTest",
            EntityId = "AT-1",
            TenantId = "tenant-1",
            UserId = "user-1",
            NewValues = new Dictionary<string, object?>(StringComparer.Ordinal) { ["value"] = 1 },
            ChangedFields = ["value"],
            CreatedAt = new DateTimeOffset(2026, 5, 25, 0, 0, 0, TimeSpan.Zero),
        };
    }

    private Task<long> _CountRowsByActionAsync(string action)
    {
        return PostgreSqlTestDatabase.CountRowsAsync(fixture.ConnectionString, _Schema, "action", action, AbortToken);
    }

    private sealed class WarnOnceSavingContext;

    private sealed class TestAmbientAccessor : IAmbientDbTransactionAccessor
    {
        public DbConnection? Connection { get; set; }
        public DbTransaction? Transaction { get; set; }

        public (DbConnection? Connection, DbTransaction? Transaction) TryResolve(object savingContext) =>
            (Connection, Transaction);
    }

    // Minimal DbConnection/DbTransaction stubs used only to exercise the provider-mismatch path.
    private sealed class NonNpgsqlConnectionStub : DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;

        public override string Database => string.Empty;
        public override string DataSource => string.Empty;
        public override string ServerVersion => string.Empty;
        public override System.Data.ConnectionState State => System.Data.ConnectionState.Closed;

        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

        public override void Close() { }

        public override void Open() => throw new NotSupportedException();

        protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel il) =>
            throw new NotSupportedException();

        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
    }

    private sealed class NonNpgsqlTransactionStub(DbConnection connection) : DbTransaction
    {
        public override System.Data.IsolationLevel IsolationLevel => System.Data.IsolationLevel.Unspecified;
        protected override DbConnection? DbConnection { get; } = connection;

        public override void Commit() => throw new NotSupportedException();

        public override void Rollback() => throw new NotSupportedException();
    }
}
