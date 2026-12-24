// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net.Sockets;
using Headless.Messaging.RabbitMq;
using Headless.Testing.Tests;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace Tests;

public sealed class RabbitMqBrokerFailureTests : TestBase
{
    [Fact]
    public void should_count_a_lost_or_refused_connection()
    {
        RabbitMqTransport.IsBrokerUnreachable(new BrokerUnreachableException(new SocketException())).Should().BeTrue();
        RabbitMqTransport
            .IsBrokerUnreachable(
                new AlreadyClosedException(new ShutdownEventArgs(ShutdownInitiator.Library, 0, "lost"))
            )
            .Should()
            .BeTrue();
        RabbitMqTransport
            .IsBrokerUnreachable(
                new AlreadyClosedException(
                    new ShutdownEventArgs(ShutdownInitiator.Peer, Constants.ConnectionForced, "forced")
                )
            )
            .Should()
            .BeTrue();
    }

    [Fact]
    public void should_not_count_a_channel_the_broker_closed_over_the_message()
    {
        // 404 NOT_FOUND: the exchange does not exist, so the broker answered.
        RabbitMqTransport
            .IsBrokerUnreachable(
                new AlreadyClosedException(new ShutdownEventArgs(ShutdownInitiator.Peer, 404, "NOT_FOUND"))
            )
            .Should()
            .BeFalse();
        RabbitMqTransport.IsBrokerUnreachable(new InvalidOperationException("nack")).Should().BeFalse();
    }

    [Fact]
    public void should_end_a_message_the_broker_rejected_or_a_publish_it_refused_access_to_for_good()
    {
        var rejected = new AlreadyClosedException(
            new ShutdownEventArgs(ShutdownInitiator.Peer, Constants.PreconditionFailed, "PRECONDITION_FAILED")
        );
        var denied = new AlreadyClosedException(
            new ShutdownEventArgs(ShutdownInitiator.Peer, Constants.AccessRefused, "ACCESS_REFUSED")
        );

        RabbitMqTransport.IsMessageRejected(rejected).Should().BeTrue();
        RabbitMqTransport.IsBrokerUnreachable(rejected).Should().BeFalse();
        RabbitMqTransport.IsAccessDenied(denied).Should().BeTrue();
        RabbitMqTransport.IsBrokerUnreachable(denied).Should().BeFalse();
    }

    [Fact]
    public void should_keep_retrying_a_missing_exchange_or_a_lost_connection()
    {
        var missing = new AlreadyClosedException(new ShutdownEventArgs(ShutdownInitiator.Peer, 404, "NOT_FOUND"));
        var lost = new AlreadyClosedException(new ShutdownEventArgs(ShutdownInitiator.Library, 0, "lost"));

        foreach (var exception in new Exception[] { missing, lost, new InvalidOperationException("nack") })
        {
            RabbitMqTransport.IsMessageRejected(exception).Should().BeFalse();
            RabbitMqTransport.IsAccessDenied(exception).Should().BeFalse();
        }
    }
}
