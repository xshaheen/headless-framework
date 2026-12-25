// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Jobs.Infrastructure;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Tests.Provider;

public sealed class TimeJobDeleteConflictClassifierTests : TestBase
{
    [Theory]
    [InlineData("23503")]
    [InlineData("23001")]
    [InlineData("40001")]
    [InlineData("40P01")]
    public void should_retry_postgresql_tree_delete_conflicts(string sqlState)
    {
        var exception = new FakeDbException(sqlState: sqlState);

        var result = JobsTreeDeleteConflicts.IsRetryableTreeDeleteFailure(
            exception,
            commitStarted: false,
            CancellationToken.None
        );

        result.Should().BeTrue();
    }

    [Fact]
    public void should_not_retry_after_execution_strategy_exhausts_its_retry_limit()
    {
        var exception = new RetryLimitExceededException("strategy exhausted", new FakeDbException(sqlState: "40P01"));

        var result = JobsTreeDeleteConflicts.IsRetryableTreeDeleteFailure(
            exception,
            commitStarted: false,
            CancellationToken.None
        );

        result.Should().BeFalse("the application's own strategy already spent its attempts on this fault");
    }

    [Fact]
    public void should_not_retry_postgresql_unique_constraint_violation()
    {
        var exception = new FakeDbException(sqlState: "23505");

        var result = JobsTreeDeleteConflicts.IsRetryableTreeDeleteFailure(
            exception,
            commitStarted: false,
            CancellationToken.None
        );

        result.Should().BeFalse();
    }

    [Theory]
    [InlineData(547)]
    [InlineData(1205)]
    [InlineData(3960)]
    public void should_retry_sql_server_tree_delete_conflicts(int number)
    {
        var exception = SqlClientExceptions.Create(number);

        var result = JobsTreeDeleteConflicts.IsRetryableTreeDeleteFailure(
            exception,
            commitStarted: false,
            CancellationToken.None
        );

        result.Should().BeTrue();
    }

    [Fact]
    public void should_retry_sql_server_foreign_key_conflict_that_is_not_the_first_error()
    {
        // SqlClient's Number is the first error only; the conflict reported behind another error still counts.
        var exception = SqlClientExceptions.Create(3621, 547);

        var result = JobsTreeDeleteConflicts.IsRetryableTreeDeleteFailure(
            exception,
            commitStarted: false,
            CancellationToken.None
        );

        result.Should().BeTrue();
    }

    [Fact]
    public void should_not_read_sql_server_numbers_from_another_drivers_exception()
    {
        // A number means nothing outside SqlClient: MySQL reports a lock-wait timeout as 1205.
        var exception = new FakeDbException(number: 547);

        var result = JobsTreeDeleteConflicts.IsRetryableTreeDeleteFailure(
            exception,
            commitStarted: false,
            CancellationToken.None
        );

        result.Should().BeFalse();
    }

    [Fact]
    public void should_not_retry_sql_server_unique_constraint_violation()
    {
        var exception = SqlClientExceptions.Create(2627);

        var result = JobsTreeDeleteConflicts.IsRetryableTreeDeleteFailure(
            exception,
            commitStarted: false,
            CancellationToken.None
        );

        result.Should().BeFalse();
    }

    [Fact]
    public void should_retry_a_transient_database_failure()
    {
        var exception = new FakeDbException(isTransient: true);

        var result = JobsTreeDeleteConflicts.IsRetryableTreeDeleteFailure(
            exception,
            commitStarted: false,
            CancellationToken.None
        );

        result.Should().BeTrue();
    }

    [Fact]
    public void should_not_retry_operation_cancellation()
    {
        var result = JobsTreeDeleteConflicts.IsRetryableTreeDeleteFailure(
            new OperationCanceledException(),
            commitStarted: false,
            CancellationToken.None
        );

        result.Should().BeFalse();
    }

    [Fact]
    public void should_not_retry_when_caller_cancellation_is_already_requested()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var result = JobsTreeDeleteConflicts.IsRetryableTreeDeleteFailure(
            new FakeDbException(sqlState: "23503"),
            commitStarted: false,
            cancellation.Token
        );

        result.Should().BeFalse();
    }

    [Fact]
    public void should_not_retry_after_commit_starts()
    {
        var exception = new FakeDbException(sqlState: "23503", number: 547, isTransient: true);

        var result = JobsTreeDeleteConflicts.IsRetryableTreeDeleteFailure(
            exception,
            commitStarted: true,
            CancellationToken.None
        );

        result.Should().BeFalse();
    }

    [Fact]
    public void should_not_retry_invalid_operation_failure()
    {
        var result = JobsTreeDeleteConflicts.IsRetryableTreeDeleteFailure(
            new InvalidOperationException(),
            commitStarted: false,
            CancellationToken.None
        );

        result.Should().BeFalse();
    }

    [Fact]
    public void should_unwrap_matching_database_failure()
    {
        var exception = new DbUpdateException("delete failed", new FakeDbException(sqlState: "40P01"));

        var result = JobsTreeDeleteConflicts.IsRetryableTreeDeleteFailure(
            exception,
            commitStarted: false,
            CancellationToken.None
        );

        result.Should().BeTrue();
    }

    [Fact]
    public void should_retry_transient_database_failure_that_wraps_a_socket_error()
    {
        // Drivers report a dropped connection as a transient DbException wrapping the IOException that caused it; the
        // classifier must read the outer driver exception, not the innermost socket error.
        var exception = new FakeDbException(isTransient: true, inner: new IOException("connection reset"));

        var result = JobsTreeDeleteConflicts.IsRetryableTreeDeleteFailure(
            exception,
            commitStarted: false,
            CancellationToken.None
        );

        result.Should().BeTrue();
    }

    [Fact]
    public void should_unwrap_to_the_first_database_failure_when_it_wraps_a_socket_error()
    {
        var exception = new DbUpdateException(
            "delete failed",
            new FakeDbException(sqlState: "23503", inner: new IOException("connection reset"))
        );

        var result = JobsTreeDeleteConflicts.IsRetryableTreeDeleteFailure(
            exception,
            commitStarted: false,
            CancellationToken.None
        );

        result.Should().BeTrue();
    }

    [Fact]
    public void should_retry_a_standard_foreign_key_sqlstate_from_any_driver()
    {
        // SQLSTATE is the SQL standard's code space, so 23503 means a foreign-key violation on every driver that
        // reports one.
        var exception = new FakeDbException(sqlState: "23503");

        var result = JobsTreeDeleteConflicts.IsRetryableTreeDeleteFailure(
            exception,
            commitStarted: false,
            CancellationToken.None
        );

        result.Should().BeTrue();
    }

    [Fact]
    public void should_not_retry_a_constraint_number_from_a_driver_other_than_sql_client()
    {
        var exception = new FakeDbException(number: 547);

        var result = JobsTreeDeleteConflicts.IsRetryableTreeDeleteFailure(
            exception,
            commitStarted: false,
            CancellationToken.None
        );

        result.Should().BeFalse();
    }

    private sealed class FakeDbException(
        string? sqlState = null,
        int number = 0,
        bool isTransient = false,
        Exception? inner = null
    ) : DbException("fake database failure", inner)
    {
        public override string? SqlState { get; } = sqlState;

        public override bool IsTransient { get; } = isTransient;

        public int Number { get; } = number;
    }
}
