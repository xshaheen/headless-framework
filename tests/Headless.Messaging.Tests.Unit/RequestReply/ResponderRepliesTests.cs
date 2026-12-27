// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.RequestReply;
using Headless.Messaging.Transport;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tests.Helpers;

namespace Tests.RequestReply;

/// <summary>
/// A fault reply carries what the caller may learn about the failure, bounded so a responder's exception never floods
/// the caller's logs, and a response that cannot be built or sent becomes a fault, never a lost consumed message.
/// </summary>
public sealed class ResponderRepliesTests : TestBase
{
    [Fact]
    public async Task should_truncate_a_long_failure_detail_to_the_protocol_limit()
    {
        // given — the host opts in to exception details, and the failure message is far longer than the limit
        await using var host = ResponderExecutorHost.Create(configure: options =>
            options.RequestReply.IncludeExceptionDetailsInFaults = true
        );
        var request = host.Request(TimeSpan.FromSeconds(30)).Origin;
        var failure = new InvalidOperationException(new string('x', ReplyProtocol.MaxFaultDetailLength * 2));

        // when
        await _Replies(host).SendFaultAsync(request, RequestFaultCodes.HandlerFailed, failure);

        // then
        var fault = _SingleFault(host);
        fault.Code.Should().Be(RequestFaultCodes.HandlerFailed);
        fault.ExceptionType.Should().Be(typeof(InvalidOperationException).FullName);
        fault.Detail.Should().HaveLength(ReplyProtocol.MaxFaultDetailLength).And.EndWith("...");
    }

    [Fact]
    public async Task should_report_the_handler_exception_inside_the_executor_wrapper()
    {
        // given — the executor wraps the handler's exception before the fault is built
        await using var host = ResponderExecutorHost.Create(configure: options =>
            options.RequestReply.IncludeExceptionDetailsInFaults = true
        );
        var request = host.Request(TimeSpan.FromSeconds(30)).Origin;
        var wrapped = new SubscriberExecutionFailedException("wrapper", new TimeoutException("db slow"));

        // when
        await _Replies(host).SendFaultAsync(request, RequestFaultCodes.HandlerFailed, wrapped);

        // then — the caller sees the handler's own failure, not the wrapper
        var fault = _SingleFault(host);
        fault.ExceptionType.Should().Be(typeof(TimeoutException).FullName);
        fault.Detail.Should().Be("db slow");
    }

    [Fact]
    public async Task should_keep_the_detail_out_of_the_fault_unless_the_host_opts_in()
    {
        // given — the default host
        await using var host = ResponderExecutorHost.Create();
        var request = host.Request(TimeSpan.FromSeconds(30)).Origin;

        // when
        await _Replies(host).SendFaultAsync(request, RequestFaultCodes.HandlerFailed, new TimeoutException("db slow"));

        // then
        var fault = _SingleFault(host);
        fault.ExceptionType.Should().BeNull();
        fault.Detail.Should().BeNull();
    }

    [Fact]
    public async Task should_send_a_response_not_sent_fault_when_the_response_cannot_be_serialized()
    {
        // given — a serializer that fails on the response body
        using var log = new RecordingLoggerProvider();
        var serializer = Substitute.For<IMessageSerializer>();
        serializer
            .SerializeToTransportMessageAsync(Arg.Any<Message>(), Arg.Any<CancellationToken>())
            .Returns<TransportMessage>(_ => throw new InvalidOperationException("cannot serialize"));
        await using var host = ResponderExecutorHost.Create(configureServices: services =>
        {
            services.AddSingleton(serializer);
            services.AddLogging(logging => logging.AddProvider(log));
        });
        var request = host.Request(TimeSpan.FromSeconds(30)).Origin;

        // when
        var act = () =>
            _Replies(host)
                .SendResponseAsync(request, new PriceQuote(1), typeof(PriceQuote), responseHeaders: null, default)
                .AsTask();

        // then — the consumed message is not at risk, and the caller learns the work ran instead of timing out
        await act.Should().NotThrowAsync();
        _SingleFault(host).Code.Should().Be(RequestFaultCodes.ResponseNotSent);
        log.Entries.Should().Contain(entry => entry.EventId.Id == 117 && entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task should_send_a_response_not_sent_fault_when_the_transport_refuses_the_response()
    {
        // given — a broker that refuses the ok reply, as one over its size limit would, and takes the small fault
        await using var host = ResponderExecutorHost.Create();
        host.Replies.FailWith = new InvalidOperationException("maximum payload exceeded");
        host.Replies.FailOnlyStatus = ReplyProtocol.StatusOk;
        var request = host.Request(TimeSpan.FromSeconds(30)).Origin;

        // when
        await _Replies(host)
            .SendResponseAsync(request, new PriceQuote(1), typeof(PriceQuote), responseHeaders: null, default);

        // then
        _SingleFault(host).Code.Should().Be(RequestFaultCodes.ResponseNotSent);
    }

    [Theory]
    [InlineData(typeof(TimeoutException))]
    [InlineData(typeof(OperationCanceledException))]
    public async Task should_not_send_a_response_not_sent_fault_when_transport_throws_timeout_or_unlinked_cancellation(
        Type transportExceptionType
    )
    {
        // given — the transport SDK throws its own TimeoutException or unlinked OCE while sendTimeout has not fired
        await using var host = ResponderExecutorHost.Create();
        host.Replies.FailWith = (Exception)Activator.CreateInstance(transportExceptionType, "transport timed out")!;
        host.Replies.FailOnlyStatus = ReplyProtocol.StatusOk;
        var request = host.Request(TimeSpan.FromSeconds(30)).Origin;

        // when
        await _Replies(host)
            .SendResponseAsync(request, new PriceQuote(1), typeof(PriceQuote), responseHeaders: null, default);

        // then — outcome at the broker is ambiguous, so no ResponseNotSent fault may race the in-flight reply
        host.Replies.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task should_not_send_a_fault_after_a_response_whose_reply_address_was_refused()
    {
        // given — a reply address outside the reply namespace, which a fault would be refused for too
        using var log = new RecordingLoggerProvider();
        await using var host = ResponderExecutorHost.Create(configureServices: services =>
            services.AddLogging(logging => logging.AddProvider(log))
        );
        var request = host.Request(TimeSpan.FromSeconds(30)).Origin;
        request.Headers[Headers.ReplyTo] = "orders.placed";

        // when
        await _Replies(host)
            .SendResponseAsync(request, new PriceQuote(1), typeof(PriceQuote), responseHeaders: null, default);

        // then — refused once, for the response alone
        host.Replies.Sent.Should().BeEmpty();
        log.Entries.Where(entry => entry.EventId.Id == 112).Should().ContainSingle();
    }

    [Fact]
    public async Task should_send_the_responder_headers_on_an_ok_reply_under_the_framework_headers()
    {
        // given — responder headers, one of which collides with a framework header
        await using var host = ResponderExecutorHost.Create();
        var request = host.Request(TimeSpan.FromSeconds(30)).Origin;
        var responseHeaders = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["x-quote-source"] = "cache",
            [Headers.ReplyStatus] = "forged",
        };

        // when
        await _Replies(host)
            .SendResponseAsync(request, new PriceQuote(1), typeof(PriceQuote), responseHeaders, default);

        // then — the responder's header travels, and the framework's own value wins the collision
        var (_, reply) = host.Replies.Sent.Should().ContainSingle().Subject;
        reply.Headers["x-quote-source"].Should().Be("cache");
        reply.Headers[Headers.ReplyStatus].Should().Be(ReplyProtocol.StatusOk);
    }

    private static ResponderReplies _Replies(ResponderExecutorHost host) =>
        host.Provider.GetRequiredService<ResponderReplies>();

    private static ReplyFault _SingleFault(ResponderExecutorHost host)
    {
        var (address, reply) = host.Replies.Sent.Should().ContainSingle().Subject;
        address.Should().Be(ResponderExecutorHost.ReplyAddress);
        reply.Headers[Headers.ReplyStatus].Should().Be(ReplyProtocol.StatusFault);
        var fault = ReplyProtocol.ReadFault(reply.Body);
        fault.Should().NotBeNull();
        return fault!;
    }
}
