// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Transport;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Tests.Helpers;

namespace Tests.Contracts;

/// <summary>What a conformance session reports when its consumer client does not stop.</summary>
public sealed class ConformanceSessionStopTests : TestBase
{
    private readonly IConsumerClient _consumer = Substitute.For<IConsumerClient>();
    private readonly ITransport _producer = Substitute.For<ITransport>();
    private readonly List<(LogLevel Level, EventId EventId, string Message)> _clientLog = [];
    private bool _providerReleased;

    [Fact]
    public async Task should_report_what_the_client_logged_when_the_listener_does_not_stop()
    {
        // given: a client that shuts down, and says what outlived it, while its listener runs on
        var listener = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _consumer
            .ListeningAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask(listener.Task));
        await using var session = _CreateSession();
        await session.StartAsync(cancellationToken: AbortToken);
        lock (_clientLog)
        {
            _clientLog.Add((LogLevel.Warning, new EventId(4208), "1 receive loops still running"));
        }

        try
        {
            // when
            var stop = () => session.StopAsync(TimeSpan.Zero);

            // then
            (await stop.Should().ThrowAsync<TimeoutException>())
                .WithMessage("*ShutdownAsync returned after*ListeningAsync was still running*")
                .WithMessage("*Warning 4208: 1 receive loops still running*");
        }
        finally
        {
            listener.TrySetResult();
        }
    }

    [Fact]
    public async Task should_report_a_client_whose_shutdown_does_not_return()
    {
        // given
        var shutdown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _consumer
            .ShutdownAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask(shutdown.Task));
        await using var session = _CreateSession();

        // when
        var stop = () => session.StopAsync(TimeSpan.Zero);

        // then
        (await stop.Should().ThrowAsync<TimeoutException>()).WithMessage("*ShutdownAsync did not return within*");
        shutdown.TrySetResult();
    }

    [Fact]
    public async Task should_throw_a_failed_stop_from_the_disposal_when_the_test_class_takes_no_cleanup_failures()
    {
        // given
        _FailShutdown();
        var session = _CreateSession();

        // when
        var dispose = async () => await session.DisposeAsync();

        // then
        await dispose.Should().ThrowAsync<InvalidOperationException>().WithMessage("shutdown failed");
        await _AssertReleasedAsync();
    }

    [Fact]
    public async Task should_keep_the_body_failure_and_hand_the_failed_stop_to_the_test_class()
    {
        // given: a test class that takes its sessions' cleanup failures, as every conformance base does
        var cleanupFailures = SessionCleanupFailures.Register();
        _FailShutdown();

        // when
        var body = async () =>
        {
            await using var session = _CreateSession();
            throw new InvalidDataException("body failed");
        };

        // then
        await body.Should().ThrowAsync<InvalidDataException>().WithMessage("body failed");
        await _AssertReleasedAsync();
        cleanupFailures
            .Invoking(static failures => failures.ThrowIfAny())
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("shutdown failed");
    }

    [Fact]
    public async Task should_report_every_cleanup_failure_together()
    {
        // given
        _FailShutdown();
        _producer.DisposeAsync().Returns(ValueTask.FromException(new InvalidDataException("producer failed")));
        var session = _CreateSession();

        // when
        var dispose = async () => await session.DisposeAsync();

        // then
        (await dispose.Should().ThrowAsync<AggregateException>())
            .Which.InnerExceptions.Select(static failure => failure.Message)
            .Should()
            .Equal("shutdown failed", "producer failed");
    }

    private void _FailShutdown()
    {
        _consumer
            .ShutdownAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException(new InvalidOperationException("shutdown failed")));
    }

    private async Task _AssertReleasedAsync()
    {
        await _consumer.Received(1).DisposeAsync();
        await _producer.Received(1).DisposeAsync();
        _providerReleased.Should().BeTrue("a failed stop must not leak the provider's resources");
    }

    private TransportConsumerConformanceSession _CreateSession()
    {
        return new TransportConsumerConformanceSession(
            "orders",
            _producer,
            _consumer,
            TimeSpan.FromSeconds(1),
            () =>
            {
                _providerReleased = true;
                return ValueTask.CompletedTask;
            },
            clientLog: _clientLog
        );
    }
}
