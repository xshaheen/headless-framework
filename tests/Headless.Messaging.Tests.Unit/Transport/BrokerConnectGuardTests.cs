// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Transport;
using Headless.Testing.Tests;

namespace Tests.Transport;

public sealed class BrokerConnectGuardTests : TestBase
{
    [Fact]
    public void should_preserve_original_exception_when_connect_fails_under_cancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var original = new InvalidOperationException("socket closed during connect");

        var result = BrokerConnectGuard.ConnectFailure(original, cts.Token);

        var oce = result.Should().BeOfType<OperationCanceledException>().Which;
        oce.CancellationToken.Should().Be(cts.Token);
        oce.InnerException.Should().BeSameAs(original);
        oce.Message.Should().Be(original.Message);
    }

    [Fact]
    public void should_return_same_instance_when_failure_is_already_oce_for_cancellation_token()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var original = new OperationCanceledException("cancelled connect", cts.Token);

        var result = BrokerConnectGuard.ConnectFailure(original, cts.Token);

        result.Should().BeSameAs(original);
    }

    [Fact]
    public void should_wrap_oce_from_different_token_preserving_inner_exception()
    {
        using var callerCts = new CancellationTokenSource();
        using var sdkCts = new CancellationTokenSource();
        callerCts.Cancel();
        sdkCts.Cancel();
        var sdkOce = new OperationCanceledException("sdk connect timeout", sdkCts.Token);

        var result = BrokerConnectGuard.ConnectFailure(sdkOce, callerCts.Token);

        var oce = result.Should().BeOfType<OperationCanceledException>().Which;
        oce.CancellationToken.Should().Be(callerCts.Token);
        oce.InnerException.Should().BeSameAs(sdkOce);
    }

    [Fact]
    public void should_wrap_non_cancelled_failure_as_broker_connection_exception()
    {
        var original = new InvalidOperationException("connection refused");

        var result = BrokerConnectGuard.ConnectFailure(original, CancellationToken.None);

        var wrapped = result.Should().BeOfType<BrokerConnectionException>().Which;
        wrapped.InnerException.Should().BeSameAs(original);
    }
}
