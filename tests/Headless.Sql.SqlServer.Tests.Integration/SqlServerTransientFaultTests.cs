// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net.Sockets;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;
using Tests.TestSetup;

namespace Tests;

/// <summary>
/// How the shared replay classifier reads what a real SqlClient raises. A command timeout can fire after the
/// statement completed on the server, so a replay could run it twice; a refused connection never reached the server,
/// so a fresh connection may cure it.
/// </summary>
[Collection<SqlServerTestFixture>]
public sealed class SqlServerTransientFaultTests(SqlServerTestFixture fixture) : TestBase
{
    [Fact]
    public async Task should_not_treat_a_command_timeout_as_transient()
    {
        // given
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = connection.CreateCommand();
        // The server can end one WAITFOR early, so the loop leaves the client's timeout as the only way out.
        command.CommandText = "WHILE 1 = 1 WAITFOR DELAY '00:00:05'";
        command.CommandTimeout = 1;

        // when
        var timeout = (
            await FluentActions
                .Invoking(() => command.ExecuteNonQueryAsync(AbortToken))
                .Should()
                .ThrowAsync<SqlException>()
        ).Which;

        // then
        timeout.Number.Should().Be(-2, "SqlClient reports a command timeout as error -2");
        RelationalTransientFaults.IsTransient(timeout, CancellationToken.None).Should().BeFalse();
    }

    [Fact]
    public async Task should_treat_a_refused_connection_as_transient()
    {
        // given: a port nothing listens on
        var builder = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            DataSource = "127.0.0.1,1",
            ConnectTimeout = 3,
            Pooling = false,
        };
        await using var connection = new SqlConnection(builder.ConnectionString);

        // when
        var refused = (
            await FluentActions.Invoking(() => connection.OpenAsync(AbortToken)).Should().ThrowAsync<SqlException>()
        ).Which;

        // then
        RelationalTransientFaults.IsTransient(refused, CancellationToken.None).Should().BeTrue();
    }

    [Fact]
    public async Task should_treat_a_failed_session_recovery_as_transient()
    {
        // given: an open connection whose server then goes away behind a proxy that still accepts connections and
        // closes each one gracefully, so no I/O error lies beneath the driver's own exception
        await using var relay = new ClosingSqlServerRelay(fixture.ConnectionString);
        var builder = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            DataSource = relay.DataSource,
            Pooling = false,
            ConnectRetryCount = 1,
            ConnectRetryInterval = 1,
        };
        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1";
        await command.ExecuteScalarAsync(AbortToken);
        await relay.CloseConnectionsAsync();

        // real-wait: SqlClient checks the link before a command only once 5 ms have passed since the server's last answer.
        await Task.Delay(TimeSpan.FromMilliseconds(100), AbortToken);

        // when: the next command finds the link broken, and the driver fails to recover the session
        var failure = (
            await FluentActions
                .Invoking(() => command.ExecuteScalarAsync(AbortToken))
                .Should()
                .ThrowAsync<SqlException>()
        ).Which;

        // then: the driver reports a statement-level error, and only its last connection attempt tells of the outage
        failure.Number.Should().Be(0);
        failure.Class.Should().Be(11);
        var attempt = failure.InnerException.Should().BeOfType<SqlException>().Which;
        // The driver may report the close under an error code that an earlier call left on its thread, over that code's
        // Win32Exception. Only an I/O error would make this a reset connection, which is a different case.
        (attempt.InnerException is IOException or SocketException).Should().BeFalse();
        RelationalTransientFaults.IsTransient(failure, CancellationToken.None).Should().BeTrue();
    }
}
