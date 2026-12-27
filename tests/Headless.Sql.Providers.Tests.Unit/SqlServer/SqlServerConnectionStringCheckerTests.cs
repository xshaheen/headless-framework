// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Sockets;
using Headless.Sql.SqlServer;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;

namespace Tests.SqlServer;

/// <summary>
/// Unit tests for <see cref="SqlServerConnectionStringChecker"/>.
/// These are structural tests; integration tests require actual database.
/// </summary>
public sealed class SqlServerConnectionStringCheckerTests : TestBase
{
    [Fact]
    public async Task should_return_false_and_log_warning_for_invalid_connection_string()
    {
        // given
        var logger = Substitute.For<ILogger<SqlServerConnectionStringChecker>>();
        // Source-generated LoggerMessage gates on IsEnabled before calling Log; default mock returns false.
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var sut = new SqlServerConnectionStringChecker(logger);

        // when - use invalid connection that will fail
        var (connected, databaseExists) = await sut.CheckAsync(
            "Server=invalid-host-that-does-not-exist;Database=test;Connect Timeout=1;TrustServerCertificate=True",
            AbortToken
        );

        // then - the check reports failure and a warning-level Log call was issued.
        connected.Should().BeFalse();
        databaseExists.Should().BeFalse();
        // Source-generated LoggerMessage uses a private state struct, so we can't match Log<object>
        // directly via NSubstitute's generic specialization. Inspect raw calls instead.
        logger
            .ReceivedCalls()
            .Should()
            .Contain(call =>
                call.GetMethodInfo().Name == nameof(ILogger.Log)
                && (LogLevel)call.GetArguments()[0]! == LogLevel.Warning
            );
    }

    [Fact]
    public async Task should_throw_operation_canceled_and_not_log_warning_when_cancelled_during_open()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var acceptTask = Task.Run(
            async () =>
            {
                using var accepted = await listener.AcceptTcpClientAsync(AbortToken);
                await cts.CancelAsync();
                // Keep the socket open briefly until the client finishes tearing down on cancel.
                try
                {
                    await accepted.GetStream().ReadExactlyAsync(new byte[1], AbortToken);
                }
                catch (OperationCanceledException) { }
                catch (IOException) { }
            },
            AbortToken
        );

        var logger = Substitute.For<ILogger<SqlServerConnectionStringChecker>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var sut = new SqlServerConnectionStringChecker(logger);

        var act = () =>
            sut.CheckAsync(
                $"Server=127.0.0.1,{port};Database=test;User ID=sa;Password=unused;Encrypt=False;TrustServerCertificate=True;Connect Timeout=10",
                cts.Token
            );

        await act.Should().ThrowAsync<OperationCanceledException>();
        listener.Stop();
        await acceptTask;

        logger
            .ReceivedCalls()
            .Should()
            .NotContain(call =>
                call.GetMethodInfo().Name == nameof(ILogger.Log)
                && (LogLevel)call.GetArguments()[0]! == LogLevel.Warning
            );
    }
}
