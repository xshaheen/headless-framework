// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net.Sockets;
using Headless.Emails;

namespace Tests;

public sealed class EmailFailureKindsTests
{
    [Fact]
    public void should_set_failure_kind_to_none_on_success_and_unknown_by_default_on_failure()
    {
        SendSingleEmailResponse.Succeeded("id-1").FailureKind.Should().Be(EmailFailureKind.None);
        SendSingleEmailResponse.Failed("boom").FailureKind.Should().Be(EmailFailureKind.Unknown);
        SendSingleEmailResponse
            .Failed("throttled", EmailFailureKind.RateLimited)
            .FailureKind.Should()
            .Be(EmailFailureKind.RateLimited);
        SendSingleEmailResponse
            .FromException(new InvalidOperationException("bad"))
            .FailureKind.Should()
            .Be(EmailFailureKind.Unknown);
        SendSingleEmailResponse
            .FromException(new InvalidOperationException("bad"), EmailFailureKind.AuthFailure)
            .FailureKind.Should()
            .Be(EmailFailureKind.AuthFailure);
    }

    [Theory]
    [InlineData(HttpRequestError.ConnectionError)]
    [InlineData(HttpRequestError.NameResolutionError)]
    [InlineData(HttpRequestError.SecureConnectionError)]
    public void should_classify_pre_send_http_request_errors_as_transient(HttpRequestError error)
    {
        var exception = new HttpRequestException(error, "cannot connect");

        EmailFailureKinds.FromException(exception).Should().Be(EmailFailureKind.Transient);
    }

    [Theory]
    [InlineData(SocketError.ConnectionRefused)]
    [InlineData(SocketError.HostNotFound)]
    [InlineData(SocketError.HostUnreachable)]
    [InlineData(SocketError.NetworkUnreachable)]
    [InlineData(SocketError.TryAgain)]
    public void should_classify_pre_send_socket_errors_as_transient(SocketError error)
    {
        var wrapped = new InvalidOperationException("sdk wrapper", new SocketException((int)error));

        EmailFailureKinds.FromException(wrapped).Should().Be(EmailFailureKind.Transient);
    }

    [Fact]
    public void should_classify_ambiguous_post_send_faults_as_unknown()
    {
        EmailFailureKinds.FromException(new TimeoutException("timed out")).Should().Be(EmailFailureKind.Unknown);
        EmailFailureKinds.FromException(new IOException("reset")).Should().Be(EmailFailureKind.Unknown);
        EmailFailureKinds
            .FromException(new SocketException((int)SocketError.ConnectionReset))
            .Should()
            .Be(EmailFailureKind.Unknown);
        EmailFailureKinds
            .FromException(new HttpRequestException(HttpRequestError.ResponseEnded, "truncated"))
            .Should()
            .Be(EmailFailureKind.Unknown);
    }

    [Fact]
    public void should_reject_null_exception()
    {
        var act = () => EmailFailureKinds.FromException(null!);

        act.Should().Throw<ArgumentNullException>().WithParameterName("exception");
    }
}
