// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Headless.Sql;
using Headless.Testing.Tests;

namespace Tests;

public sealed class SqlCancellationTests : TestBase
{
    [Fact]
    public async Task should_report_a_database_fault_raised_after_the_cancel_as_the_cancellation()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var fault = new FakeDbException(isTransient: false);

        var thrown = await FluentActions
            .Awaiting(() => SqlCancellation.ObserveAsync(Task.FromException<int>(fault), cancellation.Token))
            .Should()
            .ThrowAsync<OperationCanceledException>();

        thrown.Which.InnerException.Should().BeSameAs(fault);
        thrown.Which.CancellationToken.Should().Be(cancellation.Token);
    }

    [Fact]
    public async Task should_report_a_database_fault_from_a_value_task_as_the_cancellation()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var fault = new FakeDbException(isTransient: false);

        (
            await FluentActions
                .Awaiting(() =>
                    SqlCancellation
                        .ObserveAsync(new ValueTask<int>(Task.FromException<int>(fault)), cancellation.Token)
                        .AsTask()
                )
                .Should()
                .ThrowAsync<OperationCanceledException>()
        )
            .Which.InnerException.Should()
            .BeSameAs(fault);
        (
            await FluentActions
                .Awaiting(() =>
                    SqlCancellation.ObserveAsync(new ValueTask(Task.FromException(fault)), cancellation.Token).AsTask()
                )
                .Should()
                .ThrowAsync<OperationCanceledException>()
        )
            .Which.InnerException.Should()
            .BeSameAs(fault);
    }

    [Fact]
    public async Task should_carry_the_database_fault_inside_a_wrapper_as_the_inner_exception()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var databaseFault = new FakeDbException(isTransient: false);
        var wrapper = new InvalidOperationException("wrapper", databaseFault);

        var thrown = await FluentActions
            .Awaiting(() => SqlCancellation.ObserveAsync(Task.FromException(wrapper), cancellation.Token))
            .Should()
            .ThrowAsync<OperationCanceledException>();

        thrown
            .Which.InnerException.Should()
            .BeSameAs(databaseFault, "a caller reads the driver's error, not its wrapper");
    }

    [Fact]
    public async Task should_leave_a_database_fault_unchanged_while_the_token_is_live()
    {
        var fault = new FakeDbException(isTransient: false);

        (
            await FluentActions
                .Awaiting(() =>
                    SqlCancellation
                        .ObserveAsync(new ValueTask<int>(Task.FromException<int>(fault)), AbortToken)
                        .AsTask()
                )
                .Should()
                .ThrowAsync<FakeDbException>()
        )
            .Which.Should()
            .BeSameAs(fault);
    }

    [Fact]
    public async Task should_report_a_bare_invalid_operation_exception_raised_after_the_cancel_as_the_cancellation()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var fault = new InvalidOperationException("Operation cancelled by user.");

        SqlCancellation.IsCancellation(fault, cancellation.Token).Should().BeTrue();
        SqlCancellation.IsCancellation(fault, AbortToken).Should().BeFalse();
        SqlCancellation
            .IsCancellation(new ObjectDisposedException("connection"), cancellation.Token)
            .Should()
            .BeFalse();

        var thrown = await FluentActions
            .Awaiting(() => SqlCancellation.ObserveAsync(Task.FromException<int>(fault), cancellation.Token))
            .Should()
            .ThrowAsync<OperationCanceledException>();

        thrown.Which.InnerException.Should().BeSameAs(fault);
        thrown.Which.CancellationToken.Should().Be(cancellation.Token);
    }

    [Fact]
    public async Task should_leave_a_fault_that_carries_no_database_exception_unchanged_after_the_cancel()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var fault = new FormatException("not a database fault");

        (
            await FluentActions
                .Awaiting(() =>
                    SqlCancellation.ObserveAsync(new ValueTask(Task.FromException(fault)), cancellation.Token).AsTask()
                )
                .Should()
                .ThrowAsync<FormatException>()
        )
            .Which.Should()
            .BeSameAs(fault);
    }

    [Fact]
    public async Task should_pass_an_operation_canceled_exception_through_without_wrapping_it_again()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var canceled = new OperationCanceledException("driver cancel", new FakeDbException(isTransient: false));

        (
            await FluentActions
                .Awaiting(() => SqlCancellation.ObserveAsync(Task.FromException<int>(canceled), cancellation.Token))
                .Should()
                .ThrowAsync<OperationCanceledException>()
        )
            .Which.Should()
            .BeSameAs(canceled);
    }

    [Fact]
    public async Task should_return_the_result_of_a_call_that_succeeds()
    {
        (await SqlCancellation.ObserveAsync(Task.FromResult(7), AbortToken)).Should().Be(7);
        (await SqlCancellation.ObserveAsync(new ValueTask<int>(7), AbortToken)).Should().Be(7);
        await SqlCancellation.ObserveAsync(Task.CompletedTask, AbortToken);
        await SqlCancellation.ObserveAsync(ValueTask.CompletedTask, AbortToken);
    }

    [Fact]
    public void should_refuse_a_null_exception()
    {
        FluentActions
            .Invoking(() => SqlCancellation.IsCancellation(null!, AbortToken))
            .Should()
            .Throw<ArgumentNullException>();
        FluentActions
            .Invoking(() => SqlCancellation.ToOperationCanceled(null!, AbortToken))
            .Should()
            .Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task should_translate_a_cancelled_database_fault_in_ping_async_into_operation_canceled()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var fault = new FakeDbException(isTransient: false);
        await using var connection = new ThrowingDbConnection(fault);

        var thrown = await FluentActions
            .Awaiting(() => connection.PingAsync(cancellation.Token))
            .Should()
            .ThrowAsync<OperationCanceledException>();

        thrown.Which.InnerException.Should().BeSameAs(fault);
        thrown.Which.CancellationToken.Should().Be(cancellation.Token);
    }

    private sealed class ThrowingDbConnection(DbException fault) : DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;

        public override string Database => "fake";

        public override string DataSource => "fake";

        public override string ServerVersion => "1.0";

        public override ConnectionState State => ConnectionState.Open;

        public override void ChangeDatabase(string databaseName) { }

        public override void Close() { }

        public override void Open() { }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
            throw new NotSupportedException();

        protected override DbCommand CreateDbCommand() => new ThrowingDbCommand(this, fault);

        private sealed class ThrowingDbCommand(DbConnection connection, DbException fault) : DbCommand
        {
            [AllowNull]
            public override string CommandText { get; set; } = string.Empty;

            public override int CommandTimeout { get; set; }

            public override CommandType CommandType { get; set; } = CommandType.Text;

            public override bool DesignTimeVisible { get; set; }

            public override UpdateRowSource UpdatedRowSource { get; set; }

            protected override DbConnection? DbConnection { get; set; } = connection;

            protected override DbParameterCollection DbParameterCollection => throw new NotSupportedException();

            protected override DbTransaction? DbTransaction { get; set; }

            public override void Cancel() { }

            public override int ExecuteNonQuery() => throw fault;

            public override object? ExecuteScalar() => throw fault;

            public override Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken) =>
                Task.FromException<object?>(fault);

            public override void Prepare() { }

            protected override DbParameter CreateDbParameter() => throw new NotSupportedException();

            protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw fault;
        }
    }
}
