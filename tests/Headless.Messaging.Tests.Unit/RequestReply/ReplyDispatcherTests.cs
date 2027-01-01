// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.Messaging;
using Headless.Messaging.RequestReply;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests.RequestReply;

/// <summary>
/// Covers how a received reply is matched to its call: at most one reply completes a call, and every other reply is
/// dropped and counted under the reason it could not answer the call.
/// </summary>
[Collection(RequestReplyCollection.Name)]
public sealed class ReplyDispatcherTests : TestBase
{
    private const string _ResponseName = "pricing.quote";
    private const string _ResponseVersion = "2";
    private static readonly TimeSpan _Timeout = TimeSpan.FromSeconds(5);

    private readonly FakeTimeProvider _time = new();
    private readonly PendingRequests _pending = new();
    private readonly ReplyDispatcher _dispatcher;

    public ReplyDispatcherTests()
    {
        _dispatcher = new ReplyDispatcher(
            _pending,
            new JsonUtf8Serializer(Options.Create(new MessagingOptions())),
            NullLogger<ReplyDispatcher>.Instance
        );
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        _pending.Dispose();
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_complete_the_call_with_the_response_of_a_matching_ok_reply()
    {
        // given
        var call = _Register("request-1", tenantId: null);

        // when
        await _dispatcher.DispatchAsync(_Ok("request-1", """{"Price":12.5}"""), AbortToken);

        // then
        (await call.Outcome).GetValueOrThrow().Message.Should().Be(new PriceQuote(12.5m));
        call.State.Should().Be(PendingRequestState.Replied);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("never-sent")]
    public async Task should_drop_a_reply_naming_no_known_request_as_unknown(string? requestId)
    {
        // given
        using var measurements = new RequestReplyMeasurements();
        var call = _Register("request-1", tenantId: null);

        // when
        await _dispatcher.DispatchAsync(_Ok(requestId, """{"Price":1}"""), AbortToken);

        // then
        measurements.Drops.Should().Equal("unknown");
        call.State.Should().Be(PendingRequestState.Pending);
    }

    [Fact]
    public async Task should_drop_a_reply_to_a_request_that_has_not_left_the_process_as_unknown()
    {
        // given
        using var measurements = new RequestReplyMeasurements();
        var call = _Register("request-1", tenantId: null, prepared: false);

        // when
        await _dispatcher.DispatchAsync(_Ok("request-1", """{"Price":1}"""), AbortToken);

        // then
        measurements.Drops.Should().Equal("unknown");
        call.State.Should().Be(PendingRequestState.Pending);
    }

    [Fact]
    public async Task should_drop_a_second_reply_for_a_completed_call_as_duplicate()
    {
        // given
        using var measurements = new RequestReplyMeasurements();
        var call = _Register("request-1", tenantId: null);
        await _dispatcher.DispatchAsync(_Ok("request-1", """{"Price":1}"""), AbortToken);

        // when
        await _dispatcher.DispatchAsync(_Ok("request-1", """{"Price":2}"""), AbortToken);

        // then
        measurements.Drops.Should().Equal("duplicate");
        (await call.Outcome).GetValueOrThrow().Message.Should().Be(new PriceQuote(1m));
    }

    [Fact]
    public async Task should_drop_a_reply_for_a_timed_out_call_as_late()
    {
        // given
        using var measurements = new RequestReplyMeasurements();
        var call = _Register("request-1", tenantId: null);
        _time.Advance(_Timeout);
        await call.Awaiting(x => x.Outcome).Should().ThrowAsync<RequestTimeoutException>();

        // when
        await _dispatcher.DispatchAsync(_Ok("request-1", """{"Price":1}"""), AbortToken);

        // then
        measurements.Drops.Should().Equal("late");
    }

    [Theory]
    [InlineData("tenant-a", "tenant-b")]
    [InlineData("tenant-a", null)]
    [InlineData(null, "tenant-b")]
    public async Task should_drop_a_reply_whose_tenant_differs_and_keep_the_call_waiting(
        string? requestTenant,
        string? replyTenant
    )
    {
        // given
        using var measurements = new RequestReplyMeasurements();
        var call = _Register("request-1", requestTenant);

        // when
        await _dispatcher.DispatchAsync(_Ok("request-1", """{"Price":1}""", replyTenant), AbortToken);

        // then
        measurements.Drops.Should().Equal("tenant_mismatch");
        call.State.Should().Be(PendingRequestState.Pending);
    }

    [Fact]
    public async Task should_complete_the_call_when_the_reply_carries_the_request_tenant()
    {
        // given
        var call = _Register("request-1", "tenant-a");

        // when
        await _dispatcher.DispatchAsync(_Ok("request-1", """{"Price":4}""", "tenant-a"), AbortToken);

        // then
        (await call.Outcome).GetValueOrThrow().Message.Should().Be(new PriceQuote(4m));
    }

    [Fact]
    public async Task should_fail_with_the_fault_code_only_when_the_fault_shares_no_details()
    {
        // given
        var call = _Register("request-1", tenantId: null);

        // when
        await _dispatcher.DispatchAsync(_Fault("request-1", """{"code":"no_responder"}"""), AbortToken);

        // then
        var thrown = await call.Awaiting(x => x.Outcome).Should().ThrowAsync<RequestFaultedException>();
        thrown.Which.Code.Should().Be(RequestFaultCodes.NoResponder);
        thrown.Which.RemoteExceptionType.Should().BeNull();
        thrown.Which.Detail.Should().BeNull();
        thrown.Which.RequestId.Should().Be("request-1");
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{"code":""}""")]
    public async Task should_fail_with_handler_failed_when_the_fault_body_is_unreadable(string body)
    {
        // given
        var call = _Register("request-1", tenantId: null);

        // when
        await _dispatcher.DispatchAsync(_Fault("request-1", body), AbortToken);

        // then
        var thrown = await call.Awaiting(x => x.Outcome).Should().ThrowAsync<RequestFaultedException>();
        thrown.Which.Code.Should().Be(RequestFaultCodes.HandlerFailed);
    }

    [Fact]
    public async Task should_complete_the_call_with_the_error_of_an_error_reply()
    {
        // given
        var call = _Register("request-1", tenantId: null);

        // when
        await _dispatcher.DispatchAsync(
            _Error("request-1", """{"kind":"conflict","code":"quote:expired","message":"The quote expired."}"""),
            AbortToken
        );

        // then
        (await call.Outcome).TryGetError(out var error).Should().BeTrue();
        error.Should().Be(new ConflictError("quote:expired", "The quote expired."));
        call.State.Should().Be(PendingRequestState.Replied);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{"kind":"conflict","code":"","message":"m"}""")]
    [InlineData("""{"kind":"from_a_newer_version","code":"c","message":"m"}""")]
    public async Task should_fail_with_handler_failed_when_the_error_body_is_unreadable(string body)
    {
        // given
        var call = _Register("request-1", tenantId: null);

        // when
        await _dispatcher.DispatchAsync(_Error("request-1", body), AbortToken);

        // then — the caller must never mistake an error it cannot read for a success
        var thrown = await call.Awaiting(x => x.Outcome).Should().ThrowAsync<RequestFaultedException>();
        thrown.Which.Code.Should().Be(RequestFaultCodes.HandlerFailed);
    }

    [Fact]
    public async Task should_fail_with_null_response_when_an_ok_reply_has_no_body()
    {
        // given
        var call = _Register("request-1", tenantId: null);

        // when
        await _dispatcher.DispatchAsync(_Ok("request-1", body: ""), AbortToken);

        // then
        var thrown = await call.Awaiting(x => x.Outcome).Should().ThrowAsync<RequestFaultedException>();
        thrown.Which.Code.Should().Be(RequestFaultCodes.NullResponse);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("pending")]
    public async Task should_fail_with_a_contract_mismatch_when_the_reply_status_is_not_recognized(string? status)
    {
        // given
        var call = _Register("request-1", tenantId: null);
        var reply = _Ok("request-1", """{"Price":1}""");
        if (status is null)
        {
            reply.Headers.Remove(Headers.ReplyStatus);
        }
        else
        {
            reply.Headers[Headers.ReplyStatus] = status;
        }

        // when
        await _dispatcher.DispatchAsync(reply, AbortToken);

        // then
        await call.Awaiting(x => x.Outcome).Should().ThrowAsync<ResponseContractMismatchException>();
    }

    [Fact]
    public async Task should_fail_the_call_when_the_reply_body_cannot_be_read_as_the_response()
    {
        // given
        var call = _Register("request-1", tenantId: null);

        // when
        await _dispatcher.DispatchAsync(_Ok("request-1", "not json"), AbortToken);

        // then
        await call.Awaiting(x => x.Outcome).Should().ThrowAsync<MessageDeserializationException>();
    }

    [Fact]
    public async Task should_abort_the_call_when_the_listener_stops_while_reading_its_reply()
    {
        // given — the listener's token is cancelled while the reply body is being read.
        using var stopping = new CancellationTokenSource();
        var dispatcher = new ReplyDispatcher(
            _pending,
            new StoppingSerializer(stopping),
            NullLogger<ReplyDispatcher>.Instance
        );
        var call = _Register("request-1", tenantId: null);

        // when
        await dispatcher.DispatchAsync(_Ok("request-1", """{"Price":1}"""), stopping.Token);

        // then — the reply was fine; the requester stopped, which is how a stopping requester ends a waiting call.
        await call.Awaiting(x => x.Outcome).Should().ThrowAsync<RequestAbortedException>();
    }

    [Fact]
    public async Task should_complete_the_caller_continuation_off_the_listener_thread()
    {
        // given: a caller whose continuation blocks until released
        var call = _Register("request-1", tenantId: null);
        using var release = new ManualResetEventSlim();
        var continuation = call.Outcome.ContinueWith(
            // Bounded, so a continuation that wrongly runs on the listener's stack fails the test instead of hanging it.
            _ => release.Wait(TimeSpan.FromSeconds(5), AbortToken),
            AbortToken,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );

        // when: the dispatch returns although the caller's continuation is still blocked
        await _dispatcher.DispatchAsync(_Ok("request-1", """{"Price":1}"""), AbortToken);

        // then
        continuation.IsCompleted.Should().BeFalse();
        release.Set();
        await continuation;
    }

    /// <summary>Stops the listener while a reply body is being read, then observes the cancelled token.</summary>
    private sealed class StoppingSerializer(CancellationTokenSource stopping) : IMessageSerializer
    {
        public string Serialize(Message message) => throw new NotSupportedException();

        public ValueTask<TransportMessage> SerializeToTransportMessageAsync(
            Message message,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();

        public Message Deserialize(string json) => throw new NotSupportedException();

        public async ValueTask<Message> DeserializeAsync(
            TransportMessage transportMessage,
            Type? valueType,
            CancellationToken cancellationToken = default
        )
        {
            await stopping.CancelAsync();
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The listener token was expected to be cancelled.");
        }

        public object Deserialize(object value, Type valueType) => throw new NotSupportedException();

        public bool IsJsonType(object jsonObject) => false;
    }

    private PendingRequest _Register(string requestId, string? tenantId, bool prepared = true)
    {
        var call = new PendingRequest(requestId, typeof(PriceQuote), _ResponseName, _ResponseVersion, _Timeout, _time);
        _pending.TryRegister(call, _Timeout, AbortToken).Should().Be(PendingRegistration.Registered);

        if (prepared)
        {
            call.Prepare(tenantId);
        }

        return call;
    }

    [Fact]
    public async Task should_hand_the_caller_only_the_headers_the_responder_set()
    {
        // given — a reply carrying a responder header beside framework, trace, forged framework-looking, and
        // null-valued headers
        var call = _Register("request-1", tenantId: null);
        var reply = _Ok("request-1", """{"Price":1}""");
        reply.Headers[Headers.CorrelationId] = "corr-1";
        reply.Headers["x-quote-source"] = "cache";
        reply.Headers[Headers.TraceParent] = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
        reply.Headers["tracestate"] = "vendor=1";
        reply.Headers["baggage"] = "user=1";
        reply.Headers["Headless-Forged"] = "x";
        reply.Headers["x-empty"] = null;

        // when
        await _dispatcher.DispatchAsync(reply, AbortToken);

        // then
        var received = (await call.Outcome).GetValueOrThrow();
        received
            .Headers.Should()
            .Equal(new Dictionary<string, string?>(StringComparer.Ordinal) { ["x-quote-source"] = "cache" });
        received.MessageId.Should().Be(reply.Headers[Headers.MessageId]);
        received.CorrelationId.Should().Be("corr-1");
    }

    private static TransportMessage _Ok(string? requestId, string body, string? tenantId = null)
    {
        var headers = _Headers(requestId, "ok", tenantId);
        headers[Headers.MessageName] = _ResponseName;
        headers[Headers.ContractVersion] = _ResponseVersion;
        return new TransportMessage(headers, Encoding.UTF8.GetBytes(body));
    }

    private static TransportMessage _Error(string requestId, string body)
    {
        return new TransportMessage(_Headers(requestId, "error", tenantId: null), Encoding.UTF8.GetBytes(body));
    }

    private static TransportMessage _Fault(string requestId, string body)
    {
        return new TransportMessage(_Headers(requestId, "fault", tenantId: null), Encoding.UTF8.GetBytes(body));
    }

    private static Dictionary<string, string?> _Headers(string? requestId, string status, string? tenantId)
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = Guid.NewGuid().ToString("D"),
            [Headers.ReplyStatus] = status,
        };

        if (requestId is not null)
        {
            headers[Headers.InReplyTo] = requestId;
        }

        if (tenantId is not null)
        {
            headers[Headers.TenantId] = tenantId;
        }

        return headers;
    }
}
