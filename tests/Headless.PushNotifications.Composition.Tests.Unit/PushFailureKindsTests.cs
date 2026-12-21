// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net.Sockets;
using Headless.PushNotifications;
using Polly.CircuitBreaker;
using Polly.RateLimiting;
using Polly.Timeout;

namespace Tests;

public sealed class PushFailureKindsTests
{
    [Fact]
    public void should_classify_pre_send_transport_and_resilience_faults_as_transient()
    {
        PushFailureKinds.FromException(new BrokenCircuitException()).Should().Be(PushFailureKind.Transient);
        PushFailureKinds.FromException(new RateLimiterRejectedException()).Should().Be(PushFailureKind.Transient);
        PushFailureKinds
            .FromException(new HttpRequestException(HttpRequestError.ConnectionError, "refused"))
            .Should()
            .Be(PushFailureKind.Transient);
        PushFailureKinds
            .FromException(new HttpRequestException(HttpRequestError.NameResolutionError, "dns"))
            .Should()
            .Be(PushFailureKind.Transient);
        PushFailureKinds
            .FromException(
                new InvalidOperationException("wrapped", new SocketException((int)SocketError.ConnectionRefused))
            )
            .Should()
            .Be(PushFailureKind.Transient);
    }

    [Fact]
    public void should_classify_timeout_and_ambiguous_faults_as_unknown()
    {
        PushFailureKinds.FromException(new TimeoutRejectedException()).Should().Be(PushFailureKind.Unknown);
        PushFailureKinds.FromException(new TaskCanceledException("timeout")).Should().Be(PushFailureKind.Unknown);
        PushFailureKinds
            .FromException(new HttpRequestException(HttpRequestError.ResponseEnded, "reset"))
            .Should()
            .Be(PushFailureKind.Unknown);
    }
}
