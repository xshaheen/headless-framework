// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Headless.Hosting.Schema;
using Headless.Testing;
using Headless.Testing.Tests;

namespace Tests.Initialization;

public sealed class SchemaRunnerTests : TestBase
{
    [Fact]
    public void should_use_the_bare_feature_as_its_identity_when_every_name_is_the_default()
    {
        SchemaContribution.FeatureId("Sequences", ("sequences", "sequences"), (null, "other")).Should().Be("Sequences");
    }

    [Fact]
    public void should_append_each_configured_name_to_the_identity_when_it_differs_from_the_default()
    {
        SchemaContribution
            .FeatureId("Features", ("my_values", "feature_values"), (null, "feature_definitions"), ("groups", "g"))
            .Should()
            .Be("Features:my_values::groups");
    }

    [Fact]
    public void should_distinguish_the_same_custom_name_in_different_feature_id_slots()
    {
        var firstSlot = SchemaContribution.FeatureId("Encryption", ("custom", "keys"), (null, "scopes"));
        var secondSlot = SchemaContribution.FeatureId("Encryption", (null, "keys"), ("custom", "scopes"));

        firstSlot.Should().NotBe(secondSlot);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void should_reject_non_positive_command_timeout_in_constructor(int seconds)
    {
        var act = () => new SchemaRunner([], commandTimeout: TimeSpan.FromSeconds(seconds));

        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("commandTimeout");
    }

    [Fact]
    public void should_reject_overflowing_command_timeout_and_negative_lock_timeout_in_constructor()
    {
        var overflowCommand = () => new SchemaRunner([], commandTimeout: TimeSpan.MaxValue);
        var negativeLock = () => new SchemaRunner([], lockTimeout: TimeSpan.FromSeconds(-1));
        var validSmallCommand = () =>
            new SchemaRunner([], lockTimeout: TimeSpan.Zero, commandTimeout: TimeSpan.FromMilliseconds(500));

        overflowCommand.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("commandTimeout");
        negativeLock.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("lockTimeout");
        validSmallCommand.Should().NotThrow();
    }

    [Fact]
    public async Task should_refuse_conflicting_contributions_sharing_a_feature_id_in_the_same_schema()
    {
        using var db = new SqliteSchemaDatabase();
        var first = db.Contribution(
            "Widgets",
            "s",
            new SchemaStep("1", "a", "CREATE TABLE IF NOT EXISTS s_a (id INT)")
        );
        var second = db.Contribution(
            "Widgets",
            "s",
            new SchemaStep("1", "b", "CREATE TABLE IF NOT EXISTS s_b (id INT)")
        );
        var runner = new SchemaRunner([first, second], timeProvider: db.Clock);

        var export = () => runner.ExportScript(db.Dialect);
        var apply = () => runner.ApplyAsync(AbortToken);
        var verify = () => runner.VerifyAsync(AbortToken);

        export.Should().Throw<InvalidOperationException>().WithMessage("*Widgets*");
        await apply.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Widgets*");
        await verify.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Widgets*");
    }

    [Fact]
    public async Task should_not_apply_missing_steps_when_an_earlier_step_has_a_checksum_mismatch()
    {
        using var db = new SqliteSchemaDatabase();
        var step1 = new SchemaStep("1", "first", "CREATE TABLE IF NOT EXISTS s_first (id INTEGER)");
        await new SchemaRunner([db.Contribution("Widgets", "s", step1)], timeProvider: db.Clock).ApplyAsync(AbortToken);

        var editedStep1 = new SchemaStep("1", "first", "CREATE TABLE IF NOT EXISTS s_first (id INTEGER, name TEXT)");
        var step2 = new SchemaStep("2", "second", "CREATE TABLE IF NOT EXISTS s_second (id INTEGER)");
        var runner = new SchemaRunner([db.Contribution("Widgets", "s", editedStep1, step2)], timeProvider: db.Clock);

        var act = () => runner.RunAsync(SchemaRunnerMode.Apply, AbortToken);

        await act.Should().ThrowAsync<SchemaRunnerException>().WithMessage("*Checksum*");
        FluentActions.Invoking(() => db.Execute("SELECT * FROM s_second")).Should().Throw<Exception>();
    }

    [Theory]
    [InlineData(FakeDbFaultStage.Open)]
    [InlineData(FakeDbFaultStage.AcquireLock)]
    [InlineData(FakeDbFaultStage.ExecuteStep)]
    [InlineData(FakeDbFaultStage.ReadHistory)]
    [InlineData(FakeDbFaultStage.RecordHistory)]
    public async Task should_throw_operation_canceled_when_driver_reports_cancellation_as_db_exception(
        FakeDbFaultStage faultStage
    )
    {
        using var cts = new CancellationTokenSource();
        var contribution = new SchemaContribution(
            "Widgets",
            FakeDbFaultDialect.Instance,
            () => new FakeFaultingDbConnection(faultStage, cts),
            "s",
            [new("1", "widgets", "CREATE TABLE s_widgets (id INT)")]
        );
        var runner = new SchemaRunner([contribution]);

        Func<Task> act = () =>
            faultStage == FakeDbFaultStage.ReadHistory ? runner.VerifyAsync(cts.Token) : runner.ApplyAsync(cts.Token);

        var thrown = (await act.Should().ThrowAsync<OperationCanceledException>()).Which;
        thrown.CancellationToken.Should().Be(cts.Token);
        thrown.InnerException.Should().BeOfType<FakeDbException>();
    }

    [Fact]
    public async Task should_wrap_non_canceled_lock_acquire_db_exception_as_schema_runner_exception()
    {
        var contribution = new SchemaContribution(
            "Widgets",
            FakeDbFaultDialect.Instance,
            () => new FakeFaultingDbConnection(FakeDbFaultStage.AcquireLock, cancelOnFault: null),
            "s",
            [new("1", "widgets", "CREATE TABLE s_widgets (id INT)")]
        );
        var runner = new SchemaRunner([contribution]);

        var act = () => runner.ApplyAsync(AbortToken);

        (await act.Should().ThrowAsync<SchemaRunnerException>())
            .WithMessage("*failed to acquire the schema lock*")
            .WithInnerException<FakeDbException>();
    }

    [Fact]
    public async Task should_keep_commit_stage_db_exception_as_schema_runner_exception_even_when_canceled()
    {
        using var cts = new CancellationTokenSource();
        var contribution = new SchemaContribution(
            "Widgets",
            FakeDbFaultDialect.Instance,
            () => new FakeFaultingDbConnection(FakeDbFaultStage.CommitStep, cts),
            "s",
            [new("1", "widgets", "CREATE TABLE s_widgets (id INT)")]
        );
        var runner = new SchemaRunner([contribution]);

        var act = () => runner.ApplyAsync(cts.Token);

        (await act.Should().ThrowAsync<SchemaRunnerException>()).WithInnerException<FakeDbException>();
    }

    [Theory]
    [InlineData(FakeDbFaultStage.Open)]
    [InlineData(FakeDbFaultStage.AcquireLock)]
    [InlineData(FakeDbFaultStage.BeginTransaction)]
    [InlineData(FakeDbFaultStage.ExecuteStep)]
    [InlineData(FakeDbFaultStage.ReadHistory)]
    [InlineData(FakeDbFaultStage.RecordHistory)]
    [InlineData(FakeDbFaultStage.PurgeBeginTransaction)]
    [InlineData(FakeDbFaultStage.PurgeExecute)]
    public async Task should_throw_operation_canceled_when_driver_reports_cancellation_as_invalid_operation_exception(
        FakeDbFaultStage faultStage
    )
    {
        using var cts = new CancellationTokenSource();
        var contribution = new SchemaContribution(
            "Widgets",
            FakeDbFaultDialect.Instance,
            () => new FakeFaultingDbConnection(faultStage, cts, throwInvalidOperation: true),
            "s",
            [new("1", "widgets", "CREATE TABLE s_widgets (id INT)")],
            objects: [SchemaObject.Table("s_widgets")]
        );
        var runner = new SchemaRunner([contribution]);

        Func<Task> act = faultStage switch
        {
            FakeDbFaultStage.ReadHistory => async () => _ = await runner.VerifyAsync(cts.Token),
            FakeDbFaultStage.PurgeBeginTransaction or FakeDbFaultStage.PurgeExecute => () =>
                runner.PurgeAsync(cts.Token),
            _ => async () => _ = await runner.ApplyAsync(cts.Token),
        };

        var thrown = (await act.Should().ThrowAsync<OperationCanceledException>()).Which;
        thrown.CancellationToken.Should().Be(cts.Token);
        thrown.InnerException.Should().BeOfType<InvalidOperationException>();
    }

    [Fact]
    public async Task should_not_translate_uncanceled_or_commit_stage_invalid_operation_exception()
    {
        using var cts = new CancellationTokenSource();
        var uncanceledContribution = new SchemaContribution(
            "Widgets",
            FakeDbFaultDialect.Instance,
            () =>
                new FakeFaultingDbConnection(
                    FakeDbFaultStage.ExecuteStep,
                    cancelOnFault: null,
                    throwInvalidOperation: true
                ),
            "s",
            [new("1", "widgets", "CREATE TABLE s_widgets (id INT)")]
        );
        var commitContribution = new SchemaContribution(
            "Widgets",
            FakeDbFaultDialect.Instance,
            () => new FakeFaultingDbConnection(FakeDbFaultStage.CommitStep, cts, throwInvalidOperation: true),
            "s",
            [new("1", "widgets", "CREATE TABLE s_widgets (id INT)")]
        );

        var uncanceledAct = () => new SchemaRunner([uncanceledContribution]).ApplyAsync(AbortToken);
        var commitAct = () => new SchemaRunner([commitContribution]).ApplyAsync(cts.Token);

        await uncanceledAct.Should().ThrowAsync<InvalidOperationException>();
        await commitAct.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public void should_reject_a_contribution_that_repeats_a_step_version()
    {
        var act = () => _Contribution("A", "public", [new("1", "a", "x"), new("1", "b", "y")]);

        act.Should().Throw<ArgumentException>().WithMessage("*repeat a step version*");
    }

    [Fact]
    public void should_default_to_no_host_state_tables()
    {
        var contribution = _Contribution("A", "public", [new("1", "a", "x")]);

        contribution.HostStateTables.Should().BeEmpty();
    }

    [Fact]
    public void should_keep_declared_host_state_tables()
    {
        var contribution = new SchemaContribution(
            "A",
            FakeDialect.Instance,
            () => throw new NotSupportedException("No connection is opened."),
            "public",
            [new("1", "a", "x")],
            hostStateTables: ["definitions", "groups"]
        );

        contribution.HostStateTables.Should().Equal("definitions", "groups");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void should_reject_a_blank_host_state_table(string name)
    {
        var act = () =>
            new SchemaContribution(
                "A",
                FakeDialect.Instance,
                () => throw new NotSupportedException("No connection is opened."),
                "public",
                [new("1", "a", "x")],
                hostStateTables: [name]
            );

        act.Should().Throw<ArgumentException>().WithMessage("*host-state table*");
    }

    [Fact]
    public void should_reject_a_contribution_without_steps()
    {
        var act = () => _Contribution("A", "public", []);

        act.Should().Throw<ArgumentException>().WithMessage("*at least one step*");
    }

    [Fact]
    public void should_give_the_same_checksum_to_sql_that_differs_only_in_line_endings()
    {
        var unix = new SchemaStep("1", "d", "CREATE TABLE t (id int);\nCREATE INDEX i ON t (id);");
        var windows = new SchemaStep("1", "other description", "CREATE TABLE t (id int);\r\nCREATE INDEX i ON t (id);");

        SchemaRunnerChecksum.ForStep(windows).Should().Be(SchemaRunnerChecksum.ForStep(unix));
        SchemaRunnerChecksum.ForStep(unix).Should().HaveLength(64);
    }

    [Fact]
    public void should_give_a_different_checksum_to_changed_sql()
    {
        var before = new SchemaStep("1", "d", "CREATE TABLE t (id int NOT NULL);");
        var after = new SchemaStep("1", "d", "CREATE TABLE t (id int NULL);");

        SchemaRunnerChecksum.ForStep(after).Should().NotBe(SchemaRunnerChecksum.ForStep(before));
    }

    [Fact]
    public void should_export_the_history_table_then_each_step_followed_by_its_history_row_in_registration_order()
    {
        var runner = new SchemaRunner([
            _Contribution("Beta", "s1", [new("1", "beta one", "BETA 1;"), new("2", "beta two", "BETA 2;")]),
            _Contribution("Alpha", "s1", [new("1", "it's alpha", "ALPHA 1;")]),
        ]);

        var script = runner.ExportScript(FakeDialect.Instance);

        var order = new[]
        {
            "HISTORY s1",
            "BETA 1;",
            "INSERT s1 'Beta' '1'",
            "BETA 2;",
            "INSERT s1 'Beta' '2'",
            "ALPHA 1;",
        };
        order.Select(fragment => script.IndexOf(fragment, StringComparison.Ordinal)).Should().BeInAscendingOrder();
        order.Should().OnlyContain(fragment => script.Contains(fragment, StringComparison.Ordinal));
        script.Should().Contain("'it''s alpha'", "literals are quoted by doubling single quotes");
        script.Should().Contain($"'{SchemaRunnerChecksum.ForStep(new("1", "x", "ALPHA 1;"))}'");
    }

    [Fact]
    public void should_export_the_same_text_every_time()
    {
        var runner = new SchemaRunner([_Contribution("Alpha", "s1", [new("1", "a", "ALPHA 1;")])]);

        runner.ExportScript(FakeDialect.Instance).Should().Be(runner.ExportScript(FakeDialect.Instance));
    }

    [Fact]
    public void should_export_only_the_requested_dialect_and_separate_batches_with_its_separator()
    {
        var other = new FakeDialect("Other", separator: null);
        var runner = new SchemaRunner([
            _Contribution("Alpha", "s1", [new("1", "a", "ALPHA 1;")]),
            _Contribution("Gamma", "s2", [new("1", "g", "GAMMA 1;")], other),
        ]);

        var script = runner.ExportScript(FakeDialect.Instance);

        script.Should().Contain("ALPHA 1;").And.NotContain("GAMMA 1;");
        script
            .Split('\n')
            .Count(line => string.Equals(line.Trim(), "GO", StringComparison.Ordinal))
            .Should()
            .Be(3, "history, step, and history row are three batches");
    }

    [Fact]
    public async Task should_export_an_export_only_contribution_but_never_open_its_database_when_applying_or_verifying()
    {
        var runner = new SchemaRunner([_Contribution("Alpha", "s1", [new("1", "a", "ALPHA 1;")], exportOnly: true)]);

        runner.ExportScript(FakeDialect.Instance).Should().Contain("ALPHA 1;").And.Contain("INSERT s1 'Alpha' '1'");
        // The contribution's connection factory throws, so reaching its database would fail these calls.
        (await runner.ApplyAsync(AbortToken)).AppliedSteps.Should().BeEmpty();
        (await runner.VerifyAsync(AbortToken)).Should().BeEmpty();
        (await runner.RunAsync(SchemaRunnerMode.Verify, AbortToken)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(5, 600, 5)]
    [InlineData(60, 3, 3)]
    public async Task should_cap_the_lock_command_timeout_at_the_time_left_of_the_lock_timeout(
        int lockSeconds,
        int commandSeconds,
        int expectedSeconds
    )
    {
        var commandTimeouts = new List<int>();
        var runner = _LockRunner(
            command =>
            {
                commandTimeouts.Add(command.CommandTimeout);
                return true;
            },
            TimeSpan.FromSeconds(lockSeconds),
            commandTimeout: TimeSpan.FromSeconds(commandSeconds)
        );

        await runner.ApplyAsync(AbortToken);

        commandTimeouts.Should().Equal(expectedSeconds);
    }

    [Fact]
    public async Task should_try_the_lock_once_without_waiting_when_the_lock_timeout_is_zero()
    {
        var clock = new TimerSignalingFakeTimeProvider();
        var commandTimeouts = new List<int>();
        var runner = _LockRunner(
            command =>
            {
                commandTimeouts.Add(command.CommandTimeout);
                return false;
            },
            TimeSpan.Zero,
            clock
        );

        var act = () => runner.ApplyAsync(AbortToken);

        (await act.Should().ThrowAsync<SchemaRunnerException>())
            .WithMessage("*timed out*")
            .Which.InnerException.Should()
            .BeNull();
        commandTimeouts.Should().Equal(1);
        clock.TimersCreated.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_poll_a_busy_lock_until_the_timeout_and_keep_the_last_busy_error(bool wrapped)
    {
        var clock = new TimerSignalingFakeTimeProvider();
        var errors = new List<Exception>();
        var runner = _LockRunner(
            _ =>
            {
                var busy = new FakeBusyDbException();
                errors.Add(wrapped ? new InvalidOperationException("Simulated wrapper", busy) : busy);
                throw errors[^1];
            },
            TimeSpan.FromMilliseconds(250),
            clock
        );

        var run = runner.ApplyAsync(AbortToken);

        // The last poll delay is what is left of the lock timeout, not a whole poll interval.
        foreach (var delay in (int[])[100, 100, 50])
        {
            await clock.WaitForTimerAsync(TimeSpan.FromMilliseconds(delay), AbortToken);
            clock.Advance(TimeSpan.FromMilliseconds(delay));
        }

        var act = () => run;
        (await act.Should().ThrowAsync<SchemaRunnerException>())
            .WithMessage("*timed out*write transaction*")
            .Which.InnerException.Should()
            .BeSameAs(errors[^1]);
        errors.Should().HaveCount(4);
    }

    [Fact]
    public async Task should_take_the_lock_on_a_later_poll_after_a_busy_error()
    {
        var clock = new TimerSignalingFakeTimeProvider();
        var attempts = 0;
        var runner = _LockRunner(
            _ => ++attempts == 1 ? throw new FakeBusyDbException() : true,
            TimeSpan.FromSeconds(1),
            clock
        );

        var run = runner.ApplyAsync(AbortToken);
        await clock.AdvanceOnTimerAsync(TimeSpan.FromMilliseconds(100), AbortToken);

        (await run).AppliedSteps.Should().ContainSingle();
        attempts.Should().Be(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_bound_the_lock_wait_by_utc_time_when_the_clock_has_no_timestamp_frequency(bool lockIsFree)
    {
        // A bare substitute reports a zero timestamp frequency. Its timer fires at once and moves UTC time forward.
        var now = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = Substitute.For<TimeProvider>();
        clock.GetUtcNow().Returns(_ => now);
        clock
            .CreateTimer(default!, default, default, default)
            .ReturnsForAnyArgs(call =>
            {
                now += call.ArgAt<TimeSpan>(2);
                call.Arg<TimerCallback>().Invoke(call.ArgAt<object?>(1));

                return Substitute.For<ITimer>();
            });
        var attempts = 0;
        var runner = _LockRunner(
            _ =>
            {
                attempts++;
                return lockIsFree;
            },
            TimeSpan.FromMilliseconds(250),
            clock
        );

        var act = () => runner.ApplyAsync(AbortToken);

        if (lockIsFree)
        {
            (await act()).AppliedSteps.Should().ContainSingle();
            attempts.Should().Be(1);
        }
        else
        {
            await act.Should().ThrowAsync<SchemaRunnerException>().WithMessage("*timed out*");
            attempts.Should().Be(4);
        }
    }

    private static SchemaRunner _LockRunner(
        Func<DbCommand, bool> tryLock,
        TimeSpan lockTimeout,
        TimeProvider? timeProvider = null,
        TimeSpan? commandTimeout = null
    )
    {
        var contribution = new SchemaContribution(
            "Alpha",
            FakeDbFaultDialect.Instance,
            () => new FakeFaultingDbConnection(stage: null, cancelOnFault: null) { TryLock = tryLock },
            "s1",
            [new("1", "a", "ALPHA 1;")]
        );

        return new SchemaRunner(
            [contribution],
            timeProvider: timeProvider,
            lockTimeout: lockTimeout,
            commandTimeout: commandTimeout
        );
    }

    private static SchemaContribution _Contribution(
        string feature,
        string schema,
        IReadOnlyList<SchemaStep> steps,
        ISchemaDialect? dialect = null,
        bool exportOnly = false
    )
    {
        return new SchemaContribution(
            feature,
            dialect ?? FakeDialect.Instance,
            () => throw new NotSupportedException("Export never opens a connection."),
            schema,
            steps,
            exportOnly: exportOnly
        );
    }

    private sealed class FakeDialect(string name = "Fake", string? separator = "GO") : ISchemaDialect
    {
        public static readonly FakeDialect Instance = new();

        public string Name => name;

        public string? ScriptBatchSeparator => separator;

        public string TryAcquireLockSql => throw new NotSupportedException();

        public string ReleaseLockSql => throw new NotSupportedException();

        public string DatabaseIdentity(DbConnection connection) => throw new NotSupportedException();

        public DbParameter CreateStringParameter(string name, string value) => throw new NotSupportedException();

        public string HistoryTableSql(string schema) => $"HISTORY {schema}";

        public string HistoryTableName(string schema) => throw new NotSupportedException();

        public string ReadHistorySql(string schema) => throw new NotSupportedException();

        public string HistoryTableExistsSql(string schema) => throw new NotSupportedException();

        public string InsertHistorySql(string schema) =>
            $"INSERT {schema} @Feature @StepVersion @Description @Checksum";

        public bool IsAlreadyCreatedRace(Exception exception) => false;

        public bool IsObjectNotFound(Exception exception) => false;

        public bool IsLockBusy(Exception exception) => false;

        public string DeleteRowsSql(string schema, string table) => throw new NotSupportedException();

        public string DropObjectSql(string schema, SchemaObject schemaObject) => throw new NotSupportedException();

        public string DeleteFeatureHistorySql(string schema) => throw new NotSupportedException();
    }

    public enum FakeDbFaultStage
    {
        Open,
        ReadHistory,
        AcquireLock,
        BeginTransaction,
        ExecuteStep,
        CommitStep,
        RecordHistory,
        PurgeBeginTransaction,
        PurgeExecute,
    }

    private class FakeDbException(string message) : DbException(message);

    private sealed class FakeBusyDbException() : FakeDbException("Simulated busy database");

    private sealed class FakeDbFaultDialect : ISchemaDialect
    {
        public static readonly FakeDbFaultDialect Instance = new();

        public string Name => "FakeSql";
        public string? ScriptBatchSeparator => null;
        public string TryAcquireLockSql => "LOCK_TRY";
        public string ReleaseLockSql => "LOCK_RELEASE";

        public string DatabaseIdentity(DbConnection connection) => "fake-db";

        public DbParameter CreateStringParameter(string name, string value) => new FakeDbParameter(name, value);

        public string HistoryTableSql(string schema) => "CREATE_HISTORY";

        public string HistoryTableName(string schema) => "history";

        public string ReadHistorySql(string schema) => "READ_HISTORY";

        public string HistoryTableExistsSql(string schema) => "HISTORY_EXISTS";

        public string InsertHistorySql(string schema) => "INSERT_HISTORY";

        public bool IsAlreadyCreatedRace(Exception exception) => false;

        public bool IsObjectNotFound(Exception exception) => false;

        public bool IsLockBusy(Exception exception) =>
            exception is FakeBusyDbException or InvalidOperationException { InnerException: FakeBusyDbException };

        public string DeleteRowsSql(string schema, string table) => "DELETE_ROWS";

        public string DropObjectSql(string schema, SchemaObject schemaObject) => "DROP_OBJECT";

        public string DeleteFeatureHistorySql(string schema) => "DELETE_HISTORY";
    }

    private sealed class FakeFaultingDbConnection(
        FakeDbFaultStage? stage,
        CancellationTokenSource? cancelOnFault,
        bool throwInvalidOperation = false
    ) : DbConnection
    {
        public Func<DbCommand, bool>? TryLock { get; init; }

        private System.Data.ConnectionState _state = System.Data.ConnectionState.Closed;

        [AllowNull]
        public override string ConnectionString { get; set; } = "fake";
        public override string Database => "fake";
        public override string DataSource => "fake";
        public override string ServerVersion => "1.0";
        public override System.Data.ConnectionState State => _state;

        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

        public override void Close() => _state = System.Data.ConnectionState.Closed;

        public override void Open() => _state = System.Data.ConnectionState.Open;

        public override async Task OpenAsync(CancellationToken cancellationToken)
        {
            if (stage == FakeDbFaultStage.Open)
            {
                await _FailAsync().ConfigureAwait(false);
            }

            _state = System.Data.ConnectionState.Open;
        }

        protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) =>
            new FakeFaultingTransaction(this);

        protected override async ValueTask<DbTransaction> BeginDbTransactionAsync(
            System.Data.IsolationLevel isolationLevel,
            CancellationToken cancellationToken
        )
        {
            if (stage is FakeDbFaultStage.BeginTransaction or FakeDbFaultStage.PurgeBeginTransaction)
            {
                await _FailAsync().ConfigureAwait(false);
            }

            return new FakeFaultingTransaction(this);
        }

        protected override DbCommand CreateDbCommand() => new FakeFaultingCommand(this);

        internal async Task FailAsync(FakeDbFaultStage current)
        {
            if (stage == current)
            {
                await _FailAsync().ConfigureAwait(false);
            }
        }

        private async Task _FailAsync()
        {
            if (cancelOnFault is not null)
            {
                await cancelOnFault.CancelAsync().ConfigureAwait(false);
            }

            if (throwInvalidOperation)
            {
                throw new InvalidOperationException($"Simulated {stage} cancellation");
            }

            throw new FakeDbException($"Simulated {stage} failure");
        }
    }

    private sealed class FakeFaultingTransaction(FakeFaultingDbConnection connection) : DbTransaction
    {
        public override System.Data.IsolationLevel IsolationLevel => System.Data.IsolationLevel.ReadCommitted;
        protected override DbConnection DbConnection => connection;

        public override void Commit() { }

        public override void Rollback() { }

        public override Task CommitAsync(CancellationToken cancellationToken = default) =>
            connection.FailAsync(FakeDbFaultStage.CommitStep);
    }

    private sealed class FakeFaultingCommand(FakeFaultingDbConnection connection) : DbCommand
    {
        private readonly FakeDbParameterCollection _parameters = [];

        [AllowNull]
        public override string CommandText { get; set; } = "";
        public override int CommandTimeout { get; set; }
        public override System.Data.CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override System.Data.UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; } = connection;
        protected override DbParameterCollection DbParameterCollection => _parameters;
        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel() { }

        public override int ExecuteNonQuery() => 0;

        public override object? ExecuteScalar() => true;

        public override void Prepare() { }

        protected override DbParameter CreateDbParameter() => new FakeDbParameter("", "");

        protected override DbDataReader ExecuteDbDataReader(System.Data.CommandBehavior behavior) =>
            new EmptyDbDataReader();

        protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(
            System.Data.CommandBehavior behavior,
            CancellationToken cancellationToken
        )
        {
            if (string.Equals(CommandText, "READ_HISTORY", StringComparison.Ordinal))
            {
                await connection.FailAsync(FakeDbFaultStage.ReadHistory).ConfigureAwait(false);
            }

            return new EmptyDbDataReader();
        }

        public override async Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken)
        {
            if (string.Equals(CommandText, "LOCK_TRY", StringComparison.Ordinal))
            {
                await connection.FailAsync(FakeDbFaultStage.AcquireLock).ConfigureAwait(false);

                return connection.TryLock?.Invoke(this) ?? true;
            }

            return true;
        }

        public override async Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
        {
            if (string.Equals(CommandText, "INSERT_HISTORY", StringComparison.Ordinal))
            {
                await connection.FailAsync(FakeDbFaultStage.RecordHistory).ConfigureAwait(false);
            }
            else if (string.Equals(CommandText, "DELETE_ROWS", StringComparison.Ordinal))
            {
                await connection.FailAsync(FakeDbFaultStage.PurgeExecute).ConfigureAwait(false);
            }
            else if (
                !string.Equals(CommandText, "CREATE_HISTORY", StringComparison.Ordinal)
                && !string.Equals(CommandText, "LOCK_RELEASE", StringComparison.Ordinal)
            )
            {
                await connection.FailAsync(FakeDbFaultStage.ExecuteStep).ConfigureAwait(false);
            }

            return 0;
        }
    }

    private sealed class FakeDbParameter(string name, object? value) : DbParameter
    {
        public override System.Data.DbType DbType { get; set; }
        public override System.Data.ParameterDirection Direction { get; set; }
        public override bool IsNullable { get; set; }

        [AllowNull]
        public override string ParameterName { get; set; } = name;
        public override int Size { get; set; }

        [AllowNull]
        public override string SourceColumn { get; set; } = "";
        public override bool SourceColumnNullMapping { get; set; }
        public override object? Value { get; set; } = value;

        public override void ResetDbType() { }
    }

    private sealed class FakeDbParameterCollection : DbParameterCollection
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
                _items.Add(v);
            }
        }

        public override void Clear() => _items.Clear();

        public override bool Contains(object value) => _items.Contains(value);

        public override bool Contains(string value) => false;

        public override void CopyTo(Array array, int index) => throw new NotSupportedException();

        public override System.Collections.IEnumerator GetEnumerator() => _items.GetEnumerator();

        public override int IndexOf(object value) => _items.IndexOf(value);

        public override int IndexOf(string parameterName) => -1;

        public override void Insert(int index, object value) => _items.Insert(index, value);

        public override void Remove(object value) => _items.Remove(value);

        public override void RemoveAt(int index) => _items.RemoveAt(index);

        public override void RemoveAt(string parameterName) => throw new NotSupportedException();

        protected override DbParameter GetParameter(int index) => (DbParameter)_items[index];

        protected override DbParameter GetParameter(string parameterName) => throw new NotSupportedException();

        protected override void SetParameter(int index, DbParameter value) => _items[index] = value;

        protected override void SetParameter(string parameterName, DbParameter value) =>
            throw new NotSupportedException();
    }

    private sealed class EmptyDbDataReader : DbDataReader
    {
        public override int FieldCount => 3;
        public override bool HasRows => false;
        public override bool IsClosed => false;
        public override int RecordsAffected => 0;
        public override int Depth => 0;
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

        public override Type GetFieldType(int ordinal) => typeof(string);

        public override float GetFloat(int ordinal) => throw new NotSupportedException();

        public override Guid GetGuid(int ordinal) => throw new NotSupportedException();

        public override short GetInt16(int ordinal) => throw new NotSupportedException();

        public override int GetInt32(int ordinal) => throw new NotSupportedException();

        public override long GetInt64(int ordinal) => throw new NotSupportedException();

        public override string GetName(int ordinal) => "";

        public override int GetOrdinal(string name) => -1;

        public override string GetString(int ordinal) => "";

        public override object GetValue(int ordinal) => "";

        public override int GetValues(object[] values) => 0;

        public override bool IsDBNull(int ordinal) => false;

        public override bool NextResult() => false;

        public override bool Read() => false;

        public override Task<bool> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(false);

        public override System.Collections.IEnumerator GetEnumerator() => Array.Empty<object>().GetEnumerator();
    }
}
