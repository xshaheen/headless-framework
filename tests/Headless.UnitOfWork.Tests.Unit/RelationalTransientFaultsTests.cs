// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using System.Data.Common;
using System.Net.Sockets;
using System.Security.Authentication;
using Headless;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;

namespace Tests;

public sealed class RelationalTransientFaultsTests : TestBase
{
    [Fact]
    public void should_classify_a_driver_reported_transient_failure_as_transient()
    {
        RelationalTransientFaults
            .IsTransient(new FakeDbException(isTransient: true), CancellationToken.None)
            .Should()
            .BeTrue();
    }

    [Theory]
    [InlineData("40001")]
    [InlineData("40P01")]
    public void should_classify_serialization_failures_and_deadlocks_as_transient(string sqlState)
    {
        RelationalTransientFaults
            .IsTransient(new FakeDbException(sqlState: sqlState), CancellationToken.None)
            .Should()
            .BeTrue();
    }

    [Theory]
    [InlineData("23503")]
    [InlineData("23505")]
    [InlineData(null)]
    public void should_not_classify_constraint_violations_as_transient(string? sqlState)
    {
        RelationalTransientFaults
            .IsTransient(new FakeDbException(sqlState: sqlState), CancellationToken.None)
            .Should()
            .BeFalse();
    }

    [Theory]
    [InlineData(1205, true)] // deadlock victim
    [InlineData(3960, true)] // snapshot isolation update conflict
    [InlineData(233, true)] // connection initialization failed: the same set EF Core replays under EnableRetryOnFailure
    [InlineData(40613, true)] // Azure SQL database unavailable
    [InlineData(10054, true)] // connection forcibly closed
    [InlineData(547, false)] // constraint violation: only the tree delete retries it
    [InlineData(2627, false)] // unique constraint violation
    [InlineData(-2, false)] // client-side command timeout: the statement may have completed on the server
    [InlineData(203, false)] // transient only over a Win32Exception
    public void should_classify_sql_server_faults_by_error_number(int number, bool expected)
    {
        var exception = new Microsoft.Data.SqlClient.SqlException(number);

        RelationalTransientFaults.IsTransient(exception, CancellationToken.None).Should().Be(expected);
    }

    [Theory]
    [InlineData(5, 5, true)] // SQLITE_BUSY: the write lock stayed held past the driver's busy wait
    [InlineData(5, 517, true)] // SQLITE_BUSY_SNAPSHOT: another writer committed after this transaction's snapshot
    [InlineData(6, 6, true)] // SQLITE_LOCKED: the same conflict inside one shared cache
    [InlineData(19, 1555, false)] // SQLITE_CONSTRAINT_PRIMARYKEY
    [InlineData(1, 1, false)] // SQLITE_ERROR
    public void should_classify_sqlite_faults_by_result_code(int errorCode, int extendedErrorCode, bool expected)
    {
        var exception = new Microsoft.Data.Sqlite.SqliteException("SQLite failure", errorCode, extendedErrorCode);

        RelationalTransientFaults.IsTransient(exception, CancellationToken.None).Should().Be(expected);
    }

    [Theory]
    [InlineData((byte)20, true)] // a refused connect or a failed pre-login handshake closes the connection
    [InlineData((byte)16, false)] // a client-side failure of the statement, not of the connection
    public void should_classify_a_sql_client_connection_failure_by_its_severity(byte severity, bool expected)
    {
        // SqlClient reports its own connection-layer failures as number 0, which is not in the transient set.
        var exception = new Microsoft.Data.SqlClient.SqlException(0, severity);

        RelationalTransientFaults.IsTransient(exception, CancellationToken.None).Should().Be(expected);
    }

    [Fact]
    public void should_classify_a_sql_client_failure_over_a_transport_error_as_transient()
    {
        // "A transport-level error has occurred when receiving results from the server": the I/O error is the cause.
        var exception = new Microsoft.Data.SqlClient.SqlException(
            0,
            inner: new IOException("Unable to read data from the transport connection.", new SocketException())
        );

        RelationalTransientFaults.IsTransient(exception, CancellationToken.None).Should().BeTrue();
    }

    [Theory]
    [InlineData(0, (byte)20, true)] // the server closed the connection during the pre-login handshake
    [InlineData(40613, (byte)17, true)] // the database is failing over
    [InlineData(18456, (byte)14, false)] // the login was refused: a fresh connection meets the same answer
    public void should_classify_a_failed_session_recovery_by_its_last_attempt(int number, byte severity, bool expected)
    {
        // SqlClient reports "The connection is broken and recovery is not possible" as number 0 at severity 11, over
        // the exception of the last connection attempt. A graceful close leaves no I/O error beneath that attempt.
        var exception = new Microsoft.Data.SqlClient.SqlException(
            0,
            severity: 11,
            inner: new Microsoft.Data.SqlClient.SqlException(number, severity)
        );

        RelationalTransientFaults.IsTransient(exception, CancellationToken.None).Should().Be(expected);
    }

    [Fact]
    public void should_not_read_the_cause_of_an_error_the_server_reported()
    {
        // The server answered with a constraint violation, so what lies beneath it does not make a replay useful.
        var exception = new Microsoft.Data.SqlClient.SqlException(
            2627,
            inner: new Microsoft.Data.SqlClient.SqlException(0, severity: 20)
        );

        RelationalTransientFaults.IsTransient(exception, CancellationToken.None).Should().BeFalse();
    }

    [Theory]
    [InlineData(258, (byte)20, true)] // no answer to the connect: the client closed the connection over the wait timeout
    [InlineData(-2, (byte)11, false)] // a command timeout carries the same cause, and the statement may have completed
    public void should_classify_an_operating_system_wait_timeout_by_its_severity(
        int number,
        byte severity,
        bool expected
    )
    {
        const int waitTimeout = 258;
        var exception = new Microsoft.Data.SqlClient.SqlException(
            number,
            severity,
            inner: new Win32Exception(waitTimeout)
        );

        RelationalTransientFaults.IsTransient(exception, CancellationToken.None).Should().Be(expected);
    }

    [Theory]
    [InlineData(53, true)] // the network path was not found
    [InlineData(203, true)] // a leftover code that EF Core replays too
    [InlineData(258, true)] // no answer within the wait
    [InlineData(10051, true)] // the network is unreachable
    [InlineData(10061, true)] // the server refused the connection
    [InlineData(10064, true)] // the host is down
    [InlineData(10065, true)] // the host is unreachable
    [InlineData(-2146893019, false)] // SEC_E_UNTRUSTED_ROOT: the server certificate is not trusted
    [InlineData(-2146893022, false)] // SEC_E_WRONG_PRINCIPAL: the certificate names another server
    [InlineData(2, false)] // a missing named pipe, which a wrong instance name also reports
    public void should_classify_an_operating_system_failure_by_whether_the_server_was_reachable(int code, bool expected)
    {
        // On Windows, SqlClient raises every failure of its native network layer as the operating system's code at
        // severity 20 over that code's Win32Exception, a rejected certificate included.
        var exception = new Microsoft.Data.SqlClient.SqlException(code, severity: 20, inner: new Win32Exception(code));

        SqlServerTransientFaults.IsConnectionFailure(exception, nativeNetworkLayer: true).Should().Be(expected);
    }

    [Theory]
    [InlineData(2, (byte)20, true)] // ENOENT
    [InlineData(11, (byte)20, true)] // EAGAIN
    [InlineData(203, (byte)20, true)] // ERROR_ENVVAR_NOT_FOUND, the code a CI run met
    [InlineData(-2, (byte)11, false)] // a command timeout does not close the connection
    public void should_classify_a_connection_the_server_closed_whatever_code_was_left_on_the_thread(
        int code,
        byte severity,
        bool expected
    )
    {
        // Off Windows, SqlClient reports a connection the server closed under the last error code of the thread, which
        // has nothing to do with the connection.
        var exception = new Microsoft.Data.SqlClient.SqlException(code, severity, inner: new Win32Exception(code));

        SqlServerTransientFaults.IsConnectionFailure(exception, nativeNetworkLayer: false).Should().Be(expected);
    }

    [Fact]
    public void should_classify_a_failed_session_recovery_over_a_leftover_error_code_as_transient()
    {
        var attempt = new Microsoft.Data.SqlClient.SqlException(203, severity: 20, inner: new Win32Exception(203));
        var exception = new Microsoft.Data.SqlClient.SqlException(0, severity: 11, inner: attempt);

        RelationalTransientFaults.IsTransient(attempt, CancellationToken.None).Should().BeTrue();
        RelationalTransientFaults.IsTransient(exception, CancellationToken.None).Should().BeTrue();
    }

    [Fact]
    public void should_not_replay_a_certificate_the_managed_network_layer_rejected()
    {
        // Off Windows, SqlClient keeps the same number over the AuthenticationException of the TLS handshake.
        var exception = new Microsoft.Data.SqlClient.SqlException(
            -2146893019,
            severity: 20,
            inner: new AuthenticationException("The remote certificate was rejected.")
        );

        RelationalTransientFaults.IsTransient(exception, CancellationToken.None).Should().BeFalse();
    }

    [Fact]
    public void should_not_read_a_connection_failure_from_another_driver()
    {
        // The rule is SqlClient's: another driver says itself whether a fault over an I/O error is transient.
        var exception = new FakeDbException(number: 0, inner: new IOException("connection reset"));

        RelationalTransientFaults.IsTransient(exception, CancellationToken.None).Should().BeFalse();
    }

    [Fact]
    public void should_classify_a_sql_server_error_that_is_not_the_first_in_the_batch()
    {
        // SqlClient's Number is Errors[0].Number; a deadlock reported behind another error still counts.
        var exception = new Microsoft.Data.SqlClient.SqlException(2627, furtherNumbers: [1205]);

        RelationalTransientFaults.IsTransient(exception, CancellationToken.None).Should().BeTrue();
        SqlServerTransientFaults.GetErrorNumber(exception).Should().Be(2627);
        RelationalFaults.GetSqlServerErrorNumbers(exception).Should().Equal(2627, 1205);
    }

    [Fact]
    public void should_not_read_sql_server_error_numbers_from_another_driver()
    {
        // MySQL reports a lock-wait timeout as 1205: an error number means nothing outside its own driver.
        RelationalTransientFaults
            .IsTransient(new FakeDbException(number: 1205), CancellationToken.None)
            .Should()
            .BeFalse();
    }

    [Fact]
    public void should_read_the_outer_driver_failure_when_it_wraps_a_socket_error()
    {
        var exception = new FakeDbException(isTransient: true, inner: new IOException("connection reset"));

        RelationalTransientFaults.IsTransient(exception, CancellationToken.None).Should().BeTrue();
    }

    [Fact]
    public void should_stop_at_the_first_driver_failure_in_the_chain()
    {
        var exception = new InvalidOperationException(
            "save failed",
            new FakeDbException(sqlState: "23505", inner: new FakeDbException(isTransient: true))
        );

        RelationalTransientFaults.IsTransient(exception, CancellationToken.None).Should().BeFalse();
    }

    [Fact]
    public void should_unwrap_a_non_driver_wrapper()
    {
        var exception = new InvalidOperationException("save failed", new FakeDbException(sqlState: "40001"));

        RelationalTransientFaults.IsTransient(exception, CancellationToken.None).Should().BeTrue();
    }

    [Fact]
    public void should_not_classify_a_failure_without_a_driver_exception_as_transient()
    {
        RelationalTransientFaults
            .IsTransient(new IOException("connection reset"), CancellationToken.None)
            .Should()
            .BeFalse();
    }

    [Fact]
    public void should_reject_a_null_exception()
    {
        var act = () => RelationalTransientFaults.IsTransient(null!, CancellationToken.None);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void should_not_classify_a_cancellation_as_transient()
    {
        RelationalTransientFaults
            .IsTransient(new OperationCanceledException(), CancellationToken.None)
            .Should()
            .BeFalse();
    }

    [Fact]
    public async Task should_not_classify_a_failure_observed_after_the_caller_cancelled_as_transient()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        RelationalTransientFaults
            .IsTransient(new FakeDbException(isTransient: true), cancellation.Token)
            .Should()
            .BeFalse();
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
