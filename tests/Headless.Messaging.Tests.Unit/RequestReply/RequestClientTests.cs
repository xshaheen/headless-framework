// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Globalization;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.RequestReply;
using Headless.Messaging.Transport;
using Headless.MultiTenancy;
using Headless.Primitives;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using OpenTelemetry;
using OpenTelemetry.Context.Propagation;

namespace Tests.RequestReply;

/// <summary>
/// Drives <see cref="IRequestClient"/> through a real in-memory host. The responder is simulated at the transport: it
/// sees each request exactly as it leaves the caller and answers through the caller's real reply channel.
/// </summary>
[Collection(RequestReplyCollection.Name)]
public sealed class RequestClientTests : TestBase
{
    private static readonly TimeSpan _Timeout = TimeSpan.FromSeconds(5);

    private readonly FakeTimeProvider _time = new();
    private readonly FakeResponder _responder = new();

    [Fact]
    public async Task should_complete_the_call_with_the_deserialized_response_when_a_matching_reply_arrives()
    {
        // given
        await using var provider = await _StartHostAsync();
        _responder.OnRequest = request => new ValueTask(Replies.SendOkAsync(provider, request, new PriceQuote(42m)));

        // when
        var quote = (
            await _Client(provider)
                .RequestAsync<PriceQuoteRequest, PriceQuote>(
                    SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                    new PriceQuoteRequest("sku-1"),
                    cancellationToken: AbortToken
                )
        ).GetValueOrThrow();

        // then
        quote.Should().Be(new PriceQuote(42m));
        var request = _responder.Sent.Should().ContainSingle().Subject;
        request.Headers[Headers.RequestId].Should().NotBeNullOrWhiteSpace();
        request.Headers[Headers.ReplyTo].Should().StartWith("headless.reply.");
        request.Headers[Headers.Intent].Should().Be("Queue");
        request.Headers[Headers.ResolvedDeliveryMode].Should().Be("Direct");
        _Pending(provider).TrackedCount.Should().Be(1, "the completed call stays as a tombstone for duplicates");
    }

    [Fact]
    public async Task should_return_the_reply_with_the_responder_headers_when_getting_the_reply()
    {
        // given
        await using var provider = await _StartHostAsync();
        _responder.OnRequest = request => new ValueTask(
            Replies.SendOkAsync(provider, request, new PriceQuote(42m), headers =>
            {
                headers["x-quote-source"] = "cache";
                headers[Headers.CorrelationId] = "corr-1";
            })
        );

        // when
        var reply = (
            await _Client(provider)
                .GetReplyAsync<PriceQuoteRequest, PriceQuote>(
                    SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                    new PriceQuoteRequest("sku-1"),
                    cancellationToken: AbortToken
                )
        ).GetValueOrThrow();

        // then — the caller reads what the responder set, never the reply protocol's own headers
        reply.Message.Should().Be(new PriceQuote(42m));
        reply
            .Headers.Should()
            .Equal(new Dictionary<string, string?>(StringComparer.Ordinal) { ["x-quote-source"] = "cache" });
        reply.MessageId.Should().NotBeNullOrWhiteSpace();
        reply.CorrelationId.Should().Be("corr-1");
    }

    [Fact]
    public async Task should_return_the_error_the_responder_returned_from_both_methods_and_count_it()
    {
        // given
        await using var provider = await _StartHostAsync();
        using var measurements = new RequestReplyMeasurements();
        var error = new NotFoundError("quote:not_found", "There is no quote.");
        _responder.OnRequest = request => new ValueTask(Replies.SendErrorAsync(provider, request, error));

        // when
        var response = await _Client(provider)
            .RequestAsync<PriceQuoteRequest, PriceQuote>(
                SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                new PriceQuoteRequest("sku-1"),
                cancellationToken: AbortToken
            );
        var reply = await _Client(provider)
            .GetReplyAsync<PriceQuoteRequest, PriceQuote>(
                SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                new PriceQuoteRequest("sku-1"),
                cancellationToken: AbortToken
            );

        // then — an error is an answer, so it neither throws nor counts as a fault
        response.TryGetError(out var responseError).Should().BeTrue();
        responseError.Should().Be(error);
        reply.TryGetError(out var replyError).Should().BeTrue();
        replyError.Should().Be(error);
        measurements.OutcomeValues.Should().Equal("returned_error", "returned_error");
        _Pending(provider).PendingCount.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_complete_the_call_with_the_derived_response_when_the_response_contract_is_polymorphic(
        bool found
    )
    {
        // given — the host's own responder half answers under the declared abstract base, as a responder host does
        await using var provider = await _StartHostAsync();
        PriceLookup answer = found ? new PriceFound(42m) : new PriceNotFound("sku-1");
        _responder.OnRequest = request =>
            provider
                .GetRequiredService<ResponderReplies>()
                .SendResponseAsync(
                    new Message(request.Headers, value: null),
                    answer,
                    typeof(PriceLookup),
                    responseHeaders: null,
                    default
                );

        // when
        var lookup = (
            await _Client(provider)
                .RequestAsync<PriceQuoteRequest, PriceLookup>(
                    SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                    new PriceQuoteRequest("sku-1"),
                    cancellationToken: AbortToken
                )
        ).GetValueOrThrow();

        // then — the caller gets the concrete subtype back, not a base it cannot construct
        lookup.Should().BeOfType(answer.GetType()).And.Be(answer);
    }

    [Fact]
    public async Task should_fault_the_call_as_response_not_sent_when_the_responder_returns_an_unlisted_subtype()
    {
        // given — the responder answers with a subtype its own base does not list, which it cannot serialize
        await using var provider = await _StartHostAsync();
        _responder.OnRequest = request =>
            provider
                .GetRequiredService<ResponderReplies>()
                .SendResponseAsync(
                    new Message(request.Headers, value: null),
                    new PriceUnlisted("discontinued"),
                    typeof(PriceLookup),
                    responseHeaders: null,
                    default
                );

        // when
        var act = () =>
            _Client(provider)
                .RequestAsync<PriceQuoteRequest, PriceLookup>(
                    SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                    new PriceQuoteRequest("sku-1"),
                    cancellationToken: AbortToken
                );

        // then — the caller learns the work ran without an answer, instead of waiting out its timeout
        var thrown = await act.Should().ThrowAsync<RequestFaultedException>();
        thrown.Which.Code.Should().Be(RequestFaultCodes.ResponseNotSent);
    }

    [Fact]
    public async Task should_fail_the_call_as_unreadable_when_the_reply_names_a_subtype_the_caller_does_not_know()
    {
        // given — a responder on a newer contract answers with a discriminator this caller's base does not list
        await using var provider = await _StartHostAsync();
        _responder.OnRequest = request => new ValueTask(
            Replies.SendOkAsync(
                provider,
                request,
                new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["$type"] = "discontinued",
                    ["sku"] = "sku-1",
                },
                headers =>
                {
                    headers[Headers.MessageName] = nameof(PriceLookup);
                    headers[Headers.ContractVersion] = "1";
                }
            )
        );

        // when
        var act = () =>
            _Client(provider)
                .RequestAsync<PriceQuoteRequest, PriceLookup>(
                    SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                    new PriceQuoteRequest("sku-1"),
                    cancellationToken: AbortToken
                );

        // then — the work ran, so the call ends with the unreadable-body error rather than a timeout
        var thrown = await act.Should().ThrowAsync<MessageDeserializationException>();
        thrown.Which.InnerException.Should().BeAssignableTo<JsonException>();
    }

    [Fact]
    public async Task should_stamp_a_deadline_one_timeout_after_the_call_started()
    {
        // given
        await using var provider = await _StartHostAsync();
        var startedAt = _time.GetUtcNow();

        // when
        var call = _Client(provider)
            .RequestAsync<PriceQuoteRequest, PriceQuote>(
                SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                new PriceQuoteRequest("sku-1"),
                new RequestOptions { Timeout = TimeSpan.FromSeconds(7) },
                AbortToken
            );
        var request = await _responder.NextRequestAsync(AbortToken);
        _time.Advance(TimeSpan.FromSeconds(7));
        await call.Awaiting(x => x).Should().ThrowAsync<RequestTimeoutException>();

        // then
        DateTimeOffset
            .Parse(request.Headers[Headers.RequestDeadline]!, CultureInfo.InvariantCulture)
            .Should()
            .Be(startedAt.AddSeconds(7));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_reject_an_excluded_queue_request_before_waiting_for_listener_or_registering_pending(
        bool useInlineSingleLane
    )
    {
        // given — PriceQuoteRequest is Bus-only (Queue excluded), PriceQuote is allowed, and the host is NOT
        // started so the reply listener is never ready (a wait would time out or hang instead of failing immediately)
        await using var provider = _BuildHost(configureServices: services =>
            services.ConfigureMessaging(messaging =>
            {
                if (useInlineSingleLane)
                {
                    messaging.Message(
                        SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                        MessageLanes.Bus,
                        "1"
                    );
                }
                else
                {
                    messaging.Message(
                        SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                        MessageLanes.Both,
                        "1"
                    );
                    messaging.RestrictTo<PriceQuoteRequest>(MessageLane.Bus);
                }
            })
        );

        // when
        var act = () =>
            _Client(provider)
                .RequestAsync<PriceQuoteRequest, PriceQuote>(
                    SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                    new PriceQuoteRequest("sku-1"),
                    new RequestOptions { Timeout = TimeSpan.FromMinutes(1) },
                    AbortToken
                );

        // then
        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{nameof(PriceQuoteRequest)}*Queue*Bus*");
        _Pending(provider).PendingCount.Should().Be(0);
        _Pending(provider).TrackedCount.Should().Be(0);
        _responder.Sent.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_preserve_prefixed_versioned_schema_for_a_bus_only_reply_contract(bool useInlineSingleLane)
    {
        // given — request is Queue-only, reply is a versioned Bus-only contract ("tests.quote", "2") under prefix "acme"
        await using var provider = await _StartHostAsync(
            configureServices: services =>
                services.ConfigureMessaging(messaging =>
                {
                    if (useInlineSingleLane)
                    {
                        messaging.Message(
                            SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                            MessageLanes.Queue,
                            "1"
                        );
                    }
                    else
                    {
                        messaging.Message(
                            SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                            MessageLanes.Both,
                            "1"
                        );
                        messaging.RestrictTo<PriceQuoteRequest>(MessageLane.Queue);
                        messaging.RestrictTo<PriceQuote>(MessageLane.Bus);
                    }
                }),
            configureOptions: options => options.MessageNamePrefix = "acme",
            priceQuoteLanes: useInlineSingleLane ? MessageLanes.Bus : MessageLanes.Both
        );

        // First prove the caller expects ("acme.tests.quote", "2") rather than falling back to version "1".
        _responder.OnRequest = request => new ValueTask(
            Replies.SendOkAsync(provider, request, new PriceQuote(99m), headers =>
            {
                headers[Headers.MessageName] = "acme.tests.quote";
                headers[Headers.ContractVersion] = "1";
            })
        );

        var mismatched = () =>
            _Client(provider)
                .RequestAsync<PriceQuoteRequest, PriceQuote>(
                    SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                    new PriceQuoteRequest("sku-1"),
                    cancellationToken: AbortToken
                );
        await mismatched.Should().ThrowAsync<ResponseContractMismatchException>();

        // Then prove ResponderReplies stamps the exact same prefixed versioned schema so the full round trip succeeds.
        _responder.OnRequest = request =>
            provider
                .GetRequiredService<ResponderReplies>()
                .SendResponseAsync(
                    new Message(request.Headers, value: null),
                    new PriceQuote(99m),
                    typeof(PriceQuote),
                    responseHeaders: null,
                    default
                );

        // when
        var quote = (
            await _Client(provider)
                .RequestAsync<PriceQuoteRequest, PriceQuote>(
                    SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                    new PriceQuoteRequest("sku-2"),
                    cancellationToken: AbortToken
                )
        ).GetValueOrThrow();

        // then
        quote.Should().Be(new PriceQuote(99m));
    }

    [Fact]
    public async Task should_time_out_remove_the_pending_call_and_count_a_later_reply_as_late()
    {
        // given
        await using var provider = await _StartHostAsync();
        using var measurements = new RequestReplyMeasurements();
        var call = _Client(provider)
            .RequestAsync<PriceQuoteRequest, PriceQuote>(
                SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                new PriceQuoteRequest("sku-1"),
                new RequestOptions { Timeout = _Timeout },
                AbortToken
            );
        var request = await _responder.NextRequestAsync(AbortToken);

        // when
        _time.Advance(_Timeout);

        // then
        var thrown = await call.Awaiting(x => x).Should().ThrowAsync<RequestTimeoutException>();
        thrown.Which.RequestId.Should().Be(request.Headers[Headers.RequestId]);
        thrown.Which.Timeout.Should().Be(_Timeout);
        _Pending(provider).PendingCount.Should().Be(0);

        await Replies.SendOkAsync(provider, request, new PriceQuote(1m));
        await measurements.WaitForDropAsync("late", AbortToken);
    }

    [Fact]
    public async Task should_forget_an_ended_call_after_one_more_timeout()
    {
        // given
        await using var provider = await _StartHostAsync();
        var call = _Client(provider)
            .RequestAsync<PriceQuoteRequest, PriceQuote>(
                SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                new PriceQuoteRequest("sku-1"),
                new RequestOptions { Timeout = _Timeout },
                AbortToken
            );
        await _responder.NextRequestAsync(AbortToken);
        _time.Advance(_Timeout);
        await call.Awaiting(x => x).Should().ThrowAsync<RequestTimeoutException>();

        // when
        _time.Advance(_Timeout);

        // then
        _Pending(provider).TrackedCount.Should().Be(0);
    }

    [Fact]
    public async Task should_throw_operation_canceled_and_remove_the_pending_call_when_the_caller_cancels()
    {
        // given
        await using var provider = await _StartHostAsync();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var call = _Client(provider)
            .RequestAsync<PriceQuoteRequest, PriceQuote>(
                SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                new PriceQuoteRequest("sku-1"),
                cancellationToken: cancellation.Token
            );
        await _responder.NextRequestAsync(AbortToken);

        // when
        await cancellation.CancelAsync();

        // then
        await call.Awaiting(x => x).Should().ThrowAsync<OperationCanceledException>();
        _Pending(provider).PendingCount.Should().Be(0);
    }

    [Fact]
    public async Task should_throw_not_sent_at_once_and_leave_no_timer_when_publish_middleware_suppresses_the_request()
    {
        // given
        await using var provider = await _StartHostAsync(messaging =>
            messaging.AddPublishMiddlewareFor<SuppressingMiddleware, PriceQuoteRequest>(MessageLane.Queue)
        );

        // when
        var act = () =>
            _Client(provider)
                .RequestAsync<PriceQuoteRequest, PriceQuote>(
                    SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                    new PriceQuoteRequest("sku-1"),
                    cancellationToken: AbortToken
                );

        // then
        await act.Should().ThrowAsync<RequestNotSentException>();
        _responder.Sent.Should().BeEmpty();
        _Pending(provider).TrackedCount.Should().Be(0);
    }

    [Fact]
    public async Task should_throw_not_sent_with_the_send_failure_and_remove_the_pending_call_when_the_broker_rejects_it()
    {
        // given
        await using var provider = await _StartHostAsync();
        using var measurements = new RequestReplyMeasurements();
        _responder.FailWith = new InvalidOperationException("broker unreachable");

        // when
        var act = () =>
            _Client(provider)
                .RequestAsync<PriceQuoteRequest, PriceQuote>(
                    SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                    new PriceQuoteRequest("sku-1"),
                    cancellationToken: AbortToken
                );

        // then
        var thrown = await act.Should().ThrowAsync<RequestNotSentException>();
        thrown.Which.RequestId.Should().NotBeNullOrWhiteSpace();
        thrown
            .Which.InnerException.Should()
            .BeOfType<MessageSendFailedException>()
            .Which.InnerException.Should()
            .BeOfType<InvalidOperationException>();
        _Pending(provider).TrackedCount.Should().Be(0);
        measurements.OutcomeValues.Should().Equal("not_sent");
    }

    [Fact]
    public async Task should_keep_waiting_and_return_the_reply_when_the_transport_publish_times_out()
    {
        // given — the broker took the request but never acknowledged it within the transport publish timeout
        await using var provider = await _StartHostAsync(configureOptions: options =>
            options.TransportPublishTimeout = TimeSpan.FromSeconds(2)
        );
        _responder.StallAfterSend = true;
        var call = _Client(provider)
            .RequestAsync<PriceQuoteRequest, PriceQuote>(
                SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                new PriceQuoteRequest("sku-1"),
                new RequestOptions { Timeout = _Timeout },
                AbortToken
            );
        var request = await _responder.NextRequestAsync(AbortToken);

        // when — the send times out, then the responder that did receive the request answers
        _time.Advance(TimeSpan.FromSeconds(2));
        await Replies.SendOkAsync(provider, request, new PriceQuote(11m));

        // then
        (await call.WaitAsync(TimeSpan.FromSeconds(10), AbortToken))
            .GetValueOrThrow()
            .Should()
            .Be(new PriceQuote(11m));
    }

    [Fact]
    public async Task should_time_out_when_the_transport_publish_times_out_and_no_reply_arrives()
    {
        // given
        await using var provider = await _StartHostAsync(configureOptions: options =>
            options.TransportPublishTimeout = TimeSpan.FromSeconds(2)
        );
        using var measurements = new RequestReplyMeasurements();
        _responder.StallAfterSend = true;
        var call = _Client(provider)
            .RequestAsync<PriceQuoteRequest, PriceQuote>(
                SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                new PriceQuoteRequest("sku-1"),
                new RequestOptions { Timeout = _Timeout },
                AbortToken
            );
        var request = await _responder.NextRequestAsync(AbortToken);

        // when — the send times out, and nothing answers before the call's own timeout
        _time.Advance(TimeSpan.FromSeconds(2));
        _time.Advance(_Timeout - TimeSpan.FromSeconds(2));

        // then — the call stays tracked, so a reply after the timeout is counted as late, not as unknown
        var thrown = await call.Awaiting(x => x.WaitAsync(TimeSpan.FromSeconds(10), AbortToken))
            .Should()
            .ThrowAsync<RequestTimeoutException>();
        thrown.Which.RequestId.Should().Be(request.Headers[Headers.RequestId]);
        await Replies.SendOkAsync(provider, request, new PriceQuote(1m));
        await measurements.WaitForDropAsync("late", AbortToken);
    }

    [Fact]
    public async Task should_send_nothing_and_throw_not_sent_when_the_requester_stops_while_the_request_is_being_published()
    {
        // given — shutdown begins after the call registered, while publish middleware still runs
        await using var provider = await _StartHostAsync(messaging =>
            messaging.AddPublishMiddlewareFor<ClosingPendingRequestsMiddleware, PriceQuoteRequest>(MessageLane.Queue)
        );

        // when
        var act = () =>
            _Client(provider)
                .RequestAsync<PriceQuoteRequest, PriceQuote>(
                    SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                    new PriceQuoteRequest("sku-1"),
                    cancellationToken: AbortToken
                );

        // then
        await act.Should().ThrowAsync<RequestNotSentException>();
        _responder.Sent.Should().BeEmpty();
        _Pending(provider).TrackedCount.Should().Be(0);
    }

    [Fact]
    public async Task should_drop_a_reply_from_another_tenant_and_time_out()
    {
        // given
        await using var provider = await _StartHostAsync();
        using var measurements = new RequestReplyMeasurements();
        var call = _Client(provider)
            .RequestAsync<PriceQuoteRequest, PriceQuote>(
                SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                new PriceQuoteRequest("sku-1"),
                new RequestOptions { Timeout = _Timeout, TenantId = "tenant-a" },
                AbortToken
            );
        var request = await _responder.NextRequestAsync(AbortToken);
        request.Headers[Headers.TenantId].Should().Be("tenant-a");

        // when
        await Replies.SendOkAsync(provider, request, new PriceQuote(1m), h => h[Headers.TenantId] = "tenant-b");
        await measurements.WaitForDropAsync("tenant_mismatch", AbortToken);
        _time.Advance(_Timeout);

        // then
        await call.Awaiting(x => x).Should().ThrowAsync<RequestTimeoutException>();
    }

    [Theory]
    [InlineData("other.contract", null)]
    [InlineData(null, "9")]
    [InlineData(nameof(PriceQuote), "1")]
    public async Task should_fail_with_a_contract_mismatch_when_the_reply_carries_another_response_contract(
        string? name,
        string? version
    )
    {
        // given
        await using var provider = await _StartHostAsync();
        _responder.OnRequest = request => new ValueTask(Replies.SendOkAsync(provider, request, new PriceQuote(1m), h =>
            {
                h[Headers.MessageName] = name ?? h[Headers.MessageName];
                h[Headers.ContractVersion] = version ?? h[Headers.ContractVersion];
            }));

        // when
        var act = () =>
            _Client(provider)
                .RequestAsync<PriceQuoteRequest, PriceQuote>(
                    SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                    new PriceQuoteRequest("sku-1"),
                    cancellationToken: AbortToken
                );

        // then — the caller holds the reply to the contract the host declared for the response type
        var thrown = await act.Should().ThrowAsync<ResponseContractMismatchException>();
        thrown.Which.ExpectedMessageName.Should().Be(PriceQuoteContract.Name);
        thrown.Which.ExpectedContractVersion.Should().Be(PriceQuoteContract.Version);
        thrown.Which.ActualMessageName.Should().Be(name ?? PriceQuoteContract.Name);
        thrown.Which.ActualContractVersion.Should().Be(version ?? PriceQuoteContract.Version);
    }

    [Fact]
    public async Task should_fail_with_the_fault_code_when_the_responder_answers_with_a_fault()
    {
        // given
        await using var provider = await _StartHostAsync();
        _responder.OnRequest = request => new ValueTask(
            Replies.SendFaultAsync(
                provider,
                request,
                """{"code":"handler_failed","exceptionType":"System.TimeoutException","detail":"db slow"}"""
            )
        );

        // when
        var act = () =>
            _Client(provider)
                .RequestAsync<PriceQuoteRequest, PriceQuote>(
                    SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                    new PriceQuoteRequest("sku-1"),
                    cancellationToken: AbortToken
                );

        // then
        var thrown = await act.Should().ThrowAsync<RequestFaultedException>();
        thrown.Which.Code.Should().Be(RequestFaultCodes.HandlerFailed);
        thrown.Which.RemoteExceptionType.Should().Be("System.TimeoutException");
        thrown.Which.Detail.Should().Be("db slow");
    }

    [Fact]
    public async Task should_wait_for_the_reply_listener_and_succeed_when_called_before_the_host_is_ready()
    {
        // given: a host that has not started messaging yet
        await using var provider = _BuildHost();
        _responder.OnRequest = request => new ValueTask(Replies.SendOkAsync(provider, request, new PriceQuote(5m)));
        var call = _Client(provider)
            .RequestAsync<PriceQuoteRequest, PriceQuote>(
                SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                new PriceQuoteRequest("sku-1"),
                cancellationToken: AbortToken
            );
        call.IsCompleted.Should().BeFalse();

        // when
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        // then
        (await call).GetValueOrThrow().Should().Be(new PriceQuote(5m));
    }

    [Fact]
    public async Task should_throw_not_sent_when_the_listener_is_not_ready_within_the_timeout()
    {
        // given: a host that never starts messaging
        await using var provider = _BuildHost();
        var call = _Client(provider)
            .RequestAsync<PriceQuoteRequest, PriceQuote>(
                SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                new PriceQuoteRequest("sku-1"),
                new RequestOptions { Timeout = _Timeout },
                AbortToken
            );

        // when
        _time.Advance(_Timeout);

        // then
        await call.Awaiting(x => x).Should().ThrowAsync<RequestNotSentException>();
        _responder.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task should_abort_every_pending_call_and_refuse_new_ones_when_the_host_stops()
    {
        // given
        await using var provider = await _StartHostAsync();
        var client = _Client(provider);
        var first = client.RequestAsync<PriceQuoteRequest, PriceQuote>(
            SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
            new PriceQuoteRequest("sku-1"),
            cancellationToken: AbortToken
        );
        var second = client.RequestAsync<PriceQuoteRequest, PriceQuote>(
            SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
            new PriceQuoteRequest("sku-2"),
            cancellationToken: AbortToken
        );
        await _responder.NextRequestAsync(AbortToken);
        await _responder.NextRequestAsync(AbortToken);

        // when
        await provider.GetRequiredService<Bootstrapper>().StopAsync(AbortToken);

        // then
        await first.Awaiting(x => x).Should().ThrowExactlyAsync<RequestAbortedException>();
        await second.Awaiting(x => x).Should().ThrowExactlyAsync<RequestAbortedException>();
        var late = () =>
            client.RequestAsync<PriceQuoteRequest, PriceQuote>(
                SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                new PriceQuoteRequest("sku-3"),
                cancellationToken: AbortToken
            );
        await late.Should().ThrowAsync<RequestNotSentException>();
        _responder.Sent.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_abort_the_call_when_the_host_begins_to_stop_without_waiting_for_the_confirm(
        bool transportThrows
    )
    {
        // given: the request reached the broker, whose confirm is still outstanding
        await using var provider = await _StartHostAsync();
        using var measurements = new RequestReplyMeasurements();
        var confirm = new TaskCompletionSource<OperateResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _responder.Confirm = () => confirm.Task;
        var call = _Client(provider)
            .RequestAsync<PriceQuoteRequest, PriceQuote>(
                SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                new PriceQuoteRequest("sku-1"),
                cancellationToken: AbortToken
            );
        var request = await _responder.NextRequestAsync(AbortToken);

        // when
        await provider.GetRequiredService<Bootstrapper>().StopAsync(AbortToken);

        // then: the call ended although the send has not
        var thrown = await call.Awaiting(x => x.WaitAsync(TimeSpan.FromSeconds(10), AbortToken))
            .Should()
            .ThrowExactlyAsync<RequestAbortedException>();
        thrown.Which.RequestId.Should().Be(request.Headers[Headers.RequestId]);
        confirm.Task.IsCompleted.Should().BeFalse();

        // and: the send that fails as the connection closes adds no second outcome
        var closed = new ObjectDisposedException("connection");
        if (transportThrows)
        {
            confirm.SetException(closed);
        }
        else
        {
            confirm.SetResult(OperateResult.Failed(closed));
        }

        await provider.DisposeAsync();
        measurements.OutcomeValues.Should().Equal("aborted");
    }

    [Fact]
    public async Task should_return_a_reply_that_arrived_before_the_stop_without_waiting_for_the_confirm()
    {
        // given: the responder answered while the broker's confirm is still outstanding
        await using var provider = await _StartHostAsync();
        var confirm = new TaskCompletionSource<OperateResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _responder.Confirm = () => confirm.Task;
        var call = _Client(provider)
            .RequestAsync<PriceQuoteRequest, PriceQuote>(
                SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                new PriceQuoteRequest("sku-1"),
                cancellationToken: AbortToken
            );
        var request = await _responder.NextRequestAsync(AbortToken);
        _Pending(provider).TryGet(request.Headers[Headers.RequestId]!, out var entry).Should().BeTrue();
        var outcome = entry!.Call!.Outcome;
        await Replies.SendOkAsync(provider, request, new PriceQuote(42m));
        _ = await outcome.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // when
        await provider.GetRequiredService<Bootstrapper>().StopAsync(AbortToken);

        // then
        (await call.WaitAsync(TimeSpan.FromSeconds(10), AbortToken))
            .GetValueOrThrow()
            .Should()
            .Be(new PriceQuote(42m));
        confirm.Task.IsCompleted.Should().BeFalse();
        confirm.SetResult(OperateResult.Success);
    }

    [Fact]
    public async Task should_keep_the_framework_message_id_and_request_headers_when_middleware_rewrites_the_message_id()
    {
        // given
        await using var provider = await _StartHostAsync(messaging =>
            messaging.AddPublishMiddlewareFor<MessageIdRewritingMiddleware, PriceQuoteRequest>(MessageLane.Queue)
        );
        _responder.OnRequest = request => new ValueTask(Replies.SendOkAsync(provider, request, new PriceQuote(3m)));

        // when
        var quote = (
            await _Client(provider)
                .RequestAsync<PriceQuoteRequest, PriceQuote>(
                    SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                    new PriceQuoteRequest("sku-1"),
                    cancellationToken: AbortToken
                )
        ).GetValueOrThrow();

        // then
        quote.Should().Be(new PriceQuote(3m));
        var request = _responder.Sent.Should().ContainSingle().Subject;
        request.Headers[Headers.MessageId].Should().NotBe(MessageIdRewritingMiddleware.ForgedMessageId);
        request.Headers[Headers.RequestId].Should().NotBe(MessageIdRewritingMiddleware.ForgedMessageId);
        request.Headers[Headers.ReplyTo].Should().StartWith("headless.reply.");
    }

    [Fact]
    public async Task should_refuse_to_send_when_middleware_tries_to_set_the_reply_address()
    {
        // given
        await using var provider = await _StartHostAsync(messaging =>
            messaging.AddPublishMiddlewareFor<ReplyAddressForgingMiddleware, PriceQuoteRequest>(MessageLane.Queue)
        );

        // when
        var act = () =>
            _Client(provider)
                .RequestAsync<PriceQuoteRequest, PriceQuote>(
                    SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                    new PriceQuoteRequest("sku-1"),
                    cancellationToken: AbortToken
                );

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*'{Headers.ReplyTo}' is reserved*");
        _responder.Sent.Should().BeEmpty();
        _Pending(provider).TrackedCount.Should().Be(0);
    }

    [Fact]
    public async Task should_reject_a_reserved_request_header_in_the_call_options()
    {
        // given
        await using var provider = await _StartHostAsync();
        var options = new RequestOptions
        {
            Headers = new Dictionary<string, string?>(StringComparer.Ordinal) { [Headers.RequestId] = "forged" },
        };

        // when
        var act = () =>
            _Client(provider)
                .RequestAsync<PriceQuoteRequest, PriceQuote>(
                    SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                    new PriceQuoteRequest("sku-1"),
                    options,
                    AbortToken
                );

        // then
        await act.Should().ThrowAsync<InvalidOperationException>();
        _responder.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task should_stamp_the_ambient_tenant_and_round_trip_it_when_the_host_propagates_tenants()
    {
        // given
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.AddHeadlessTenancy(tenancy => tenancy.Messaging(messaging => messaging.PropagateTenant()));
        await using var provider = await _StartHostAsync(services: builder.Services);
        _responder.OnRequest = request => new ValueTask(Replies.SendOkAsync(provider, request, new PriceQuote(7m)));
        var currentTenant = provider.GetRequiredService<ICurrentTenant>();

        // when
        PriceQuote quote;
        using (currentTenant.Change("tenant-a"))
        {
            quote = (
                await _Client(provider)
                    .RequestAsync<PriceQuoteRequest, PriceQuote>(
                        SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                        new PriceQuoteRequest("sku-1"),
                        cancellationToken: AbortToken
                    )
            ).GetValueOrThrow();
        }

        // then
        quote.Should().Be(new PriceQuote(7m));
        _responder.Sent.Should().ContainSingle().Which.Headers[Headers.TenantId].Should().Be("tenant-a");
    }

    [Fact]
    public async Task should_not_stamp_the_ambient_tenant_when_the_host_does_not_propagate_tenants()
    {
        // given
        await using var provider = await _StartHostAsync();
        _responder.OnRequest = request => new ValueTask(Replies.SendOkAsync(provider, request, new PriceQuote(7m)));
        var currentTenant = provider.GetRequiredService<ICurrentTenant>();

        // when
        using (currentTenant.Change("tenant-a"))
        {
            _ = await _Client(provider)
                .RequestAsync<PriceQuoteRequest, PriceQuote>(
                    SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                    new PriceQuoteRequest("sku-1"),
                    cancellationToken: AbortToken
                );
        }

        // then
        _responder.Sent.Should().ContainSingle().Which.Headers.Should().NotContainKey(Headers.TenantId);
    }

    [Fact]
    public async Task should_inject_the_request_span_trace_context_into_the_request()
    {
        // given: the application's OpenTelemetry setup normally assigns the W3C propagator
        Sdk.SetDefaultTextMapPropagator(
            new CompositeTextMapPropagator([new TraceContextPropagator(), new BaggagePropagator()])
        );
        await using var provider = await _StartHostAsync();
        _responder.OnRequest = request => new ValueTask(Replies.SendOkAsync(provider, request, new PriceQuote(1m)));
        var publishSpans = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source =>
                string.Equals(source.Name, MessagingDiagnostics.SourceName, StringComparison.Ordinal),
            Sample = static (ref _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (publishSpans)
                {
                    publishSpans.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        // when
        _ = await _Client(provider)
            .RequestAsync<PriceQuoteRequest, PriceQuote>(
                SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                new PriceQuoteRequest("sku-1"),
                cancellationToken: AbortToken
            );

        // then
        var traceParent = _responder.Sent.Should().ContainSingle().Subject.Headers[Headers.TraceParent];
        traceParent.Should().NotBeNullOrWhiteSpace();
        lock (publishSpans)
        {
            publishSpans.Should().Contain(span => traceParent!.Contains(span.SpanId.ToHexString()));
        }
    }

    [Fact]
    public async Task should_register_no_client_and_open_no_reply_listener_without_add_request_reply()
    {
        // given
        await using var provider = await _StartHostAsync(requests: false);

        // then
        provider.GetService<IRequestClient>().Should().BeNull();
        provider.GetService<ReplyListenerHost>().Should().BeNull();
        provider.GetService<PendingRequests>().Should().BeNull();
    }

    [Fact]
    public async Task should_throw_when_called_inside_a_transactional_inbox_unit()
    {
        // given
        await using var provider = await _StartHostAsync();
        var accessor = provider.GetRequiredService<IConsumeContextAccessor>();
        accessor.Current = _ConsumeContext(Substitute.For<IUnitOfWork>());

        // when
        var act = () =>
            _Client(provider)
                .RequestAsync<PriceQuoteRequest, PriceQuote>(
                    SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                    new PriceQuoteRequest("sku-1"),
                    cancellationToken: AbortToken
                );

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*transactional inbox unit*");
        _responder.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task should_send_from_inside_a_consumer_on_the_non_transactional_tier()
    {
        // given
        await using var provider = await _StartHostAsync();
        _responder.OnRequest = request => new ValueTask(Replies.SendOkAsync(provider, request, new PriceQuote(2m)));
        var accessor = provider.GetRequiredService<IConsumeContextAccessor>();
        accessor.Current = _ConsumeContext(unitOfWork: null);

        // when
        var quote = (
            await _Client(provider)
                .RequestAsync<PriceQuoteRequest, PriceQuote>(
                    SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                    new PriceQuoteRequest("sku-1"),
                    cancellationToken: AbortToken
                )
        ).GetValueOrThrow();

        // then
        quote.Should().Be(new PriceQuote(2m));
    }

    [Theory]
    [InlineData(3, 10, 3)] // explicit timeout capped at inbound remaining deadline
    [InlineData(5, null, 5)] // 30s default timeout capped at inbound remaining deadline
    [InlineData(30, 2, 2)] // shorter requested timeout kept under inbound remaining deadline
    public async Task should_resolve_nested_request_timeout_against_the_inbound_remaining_deadline(
        int inboundSeconds,
        int? requestedSeconds,
        int expectedSeconds
    )
    {
        // given
        await using var provider = await _StartHostAsync();
        var now = _time.GetUtcNow();
        provider.GetRequiredService<IConsumeContextAccessor>().Current = _ConsumeContext(
            unitOfWork: null,
            _InboundRequestHeaders(now.AddSeconds(inboundSeconds))
        );
        var options = requestedSeconds is { } s ? new RequestOptions { Timeout = TimeSpan.FromSeconds(s) } : null;

        // when
        var call = _Client(provider)
            .RequestAsync<PriceQuoteRequest, PriceQuote>(
                SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                new PriceQuoteRequest("sku-1"),
                options,
                AbortToken
            );
        var sent = await _responder.NextRequestAsync(AbortToken);
        var expectedTimeout = TimeSpan.FromSeconds(expectedSeconds);
        _time.Advance(expectedTimeout);

        // then
        _SentDeadline(sent).Should().Be(now + expectedTimeout, "the outbound deadline never passes the inbound one");
        (await call.Awaiting(x => x).Should().ThrowAsync<RequestTimeoutException>())
            .Which.Timeout.Should()
            .Be(expectedTimeout);
    }

    [Fact]
    public async Task should_not_send_a_nested_request_when_the_inbound_deadline_has_passed()
    {
        // given — the request being answered expired a second ago, so no downstream work can answer in time
        await using var provider = await _StartHostAsync();
        using var measurements = new RequestReplyMeasurements();
        provider.GetRequiredService<IConsumeContextAccessor>().Current = _ConsumeContext(
            unitOfWork: null,
            _InboundRequestHeaders(_time.GetUtcNow().AddSeconds(-1))
        );

        // when
        var act = () =>
            _Client(provider)
                .RequestAsync<PriceQuoteRequest, PriceQuote>(
                    SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                    new PriceQuoteRequest("sku-1"),
                    cancellationToken: AbortToken
                );

        // then
        await act.Should().ThrowAsync<RequestNotSentException>().WithMessage("*passed its deadline*");
        _responder.Sent.Should().BeEmpty();
        _Pending(provider).TrackedCount.Should().Be(0);
        measurements.OutcomeValues.Should().Equal("not_sent");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-date")]
    public async Task should_inherit_nothing_when_the_inbound_deadline_header_is_missing_or_unreadable(
        string? rawDeadline
    )
    {
        // given
        await using var provider = await _StartHostAsync();
        var now = _time.GetUtcNow();
        provider.GetRequiredService<IConsumeContextAccessor>().Current = _ConsumeContext(
            unitOfWork: null,
            _InboundRequestHeaders(deadline: null, rawDeadline)
        );

        // when
        var call = _Client(provider)
            .RequestAsync<PriceQuoteRequest, PriceQuote>(
                SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                new PriceQuoteRequest("sku-1"),
                new RequestOptions { Timeout = TimeSpan.FromSeconds(10) },
                AbortToken
            );
        var sent = await _responder.NextRequestAsync(AbortToken);

        // then
        _SentDeadline(sent).Should().Be(now.AddSeconds(10));
        _time.Advance(TimeSpan.FromSeconds(10));
        (await call.Awaiting(x => x).Should().ThrowAsync<RequestTimeoutException>())
            .Which.Timeout.Should()
            .Be(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task should_inherit_nothing_from_a_bus_message_that_carries_request_headers()
    {
        // given — request headers on a Bus message make no request, so there is no deadline to inherit
        await using var provider = await _StartHostAsync();
        var now = _time.GetUtcNow();
        provider.GetRequiredService<IConsumeContextAccessor>().Current = _ConsumeContext(
            unitOfWork: null,
            _InboundRequestHeaders(now.AddSeconds(1)),
            MessageLane.Bus
        );

        // when
        var call = _Client(provider)
            .RequestAsync<PriceQuoteRequest, PriceQuote>(
                SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                new PriceQuoteRequest("sku-1"),
                new RequestOptions { Timeout = TimeSpan.FromSeconds(10) },
                AbortToken
            );
        var sent = await _responder.NextRequestAsync(AbortToken);

        // then
        _SentDeadline(sent).Should().Be(now.AddSeconds(10));
        _time.Advance(TimeSpan.FromSeconds(10));
        await call.Awaiting(x => x).Should().ThrowAsync<RequestTimeoutException>();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(601)]
    public void should_reject_a_default_timeout_outside_the_allowed_range_at_startup(int seconds)
    {
        // given
        using var provider = _BuildHost(requests => requests.DefaultTimeout = TimeSpan.FromSeconds(seconds));

        // when
        var act = () => provider.GetRequiredService<IOptions<MessagingOptions>>().Value;

        // then
        act.Should().Throw<OptionsValidationException>().WithMessage("*RequestReply.DefaultTimeout*");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void should_reject_a_pending_request_limit_below_one_at_startup(int limit)
    {
        // given
        using var provider = _BuildHost(requests => requests.MaxPendingRequests = limit);

        // when
        var act = () => provider.GetRequiredService<IOptions<MessagingOptions>>().Value;

        // then
        act.Should().Throw<OptionsValidationException>().WithMessage("*RequestReply.MaxPendingRequests*");
    }

    [Fact]
    public async Task should_refuse_a_request_over_the_pending_limit_without_sending_it()
    {
        // given — the only slot is held by a call waiting for its reply
        await using var provider = await _StartHostAsync(configureRequests: requests =>
            requests.MaxPendingRequests = 1
        );
        var waiting = _Client(provider)
            .RequestAsync<PriceQuoteRequest, PriceQuote>(
                SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                new PriceQuoteRequest("sku-1"),
                cancellationToken: AbortToken
            );
        var held = await _responder.NextRequestAsync(AbortToken);

        // when
        var act = () =>
            _Client(provider)
                .RequestAsync<PriceQuoteRequest, PriceQuote>(
                    SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                    new PriceQuoteRequest("sku-2"),
                    cancellationToken: AbortToken
                );

        // then
        var thrown = await act.Should().ThrowExactlyAsync<RequestNotSentException>();
        thrown.Which.Message.Should().Contain("RequestReply.MaxPendingRequests");
        thrown.Which.RequestId.Should().NotBeNullOrWhiteSpace();
        _responder.Sent.Should().ContainSingle();
        _Pending(provider).PendingCount.Should().Be(1);

        // and the reply to the waiting call frees its slot for the next request
        await Replies.SendOkAsync(provider, held, new PriceQuote(1m));
        (await waiting).GetValueOrThrow().Should().Be(new PriceQuote(1m));
        _Pending(provider).PendingCount.Should().Be(0);
        _responder.OnRequest = request => new ValueTask(Replies.SendOkAsync(provider, request, new PriceQuote(2m)));
        var next = (
            await _Client(provider)
                .RequestAsync<PriceQuoteRequest, PriceQuote>(
                    SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                    new PriceQuoteRequest("sku-3"),
                    cancellationToken: AbortToken
                )
        ).GetValueOrThrow();
        next.Should().Be(new PriceQuote(2m));
    }

    [Fact]
    public void should_bound_the_default_timeout_by_the_same_limit_as_a_call()
    {
        RequestReplyOptions.MaxDefaultTimeout.Should().Be(RequestOptions.MaxTimeout);
        RequestOptions.MaxTimeout.Should().Be(TimeSpan.FromMinutes(10));
    }

    [Fact]
    public async Task should_use_the_configured_default_timeout()
    {
        // given
        await using var provider = await _StartHostAsync(configureRequests: requests =>
            requests.DefaultTimeout = TimeSpan.FromMinutes(10)
        );
        var call = _Client(provider)
            .RequestAsync<PriceQuoteRequest, PriceQuote>(
                SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
                new PriceQuoteRequest("sku-1"),
                cancellationToken: AbortToken
            );
        await _responder.NextRequestAsync(AbortToken);

        // when
        _time.Advance(TimeSpan.FromMinutes(10));

        // then
        var thrown = await call.Awaiting(x => x).Should().ThrowAsync<RequestTimeoutException>();
        thrown.Which.Timeout.Should().Be(TimeSpan.FromMinutes(10));
    }

    [Fact]
    public async Task should_record_one_outcome_per_call_without_identifier_tags()
    {
        // given
        await using var provider = await _StartHostAsync();
        using var measurements = new RequestReplyMeasurements();
        var client = _Client(provider);
        _responder.OnRequest = request => new ValueTask(Replies.SendOkAsync(provider, request, new PriceQuote(1m)));

        // when
        _ = await client.RequestAsync<PriceQuoteRequest, PriceQuote>(
            SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
            new PriceQuoteRequest("sku-1"),
            cancellationToken: AbortToken
        );
        _responder.OnRequest = null;
        var unanswered = client.RequestAsync<PriceQuoteRequest, PriceQuote>(
            SignalTopic.FromRuntimeName<PriceQuoteRequest>("pricing.quote-request"),
            new PriceQuoteRequest("sku-2"),
            new RequestOptions { Timeout = _Timeout },
            AbortToken
        );
        await _responder.NextRequestAsync(AbortToken);
        await _responder.NextRequestAsync(AbortToken);
        _time.Advance(_Timeout);
        await unanswered.Awaiting(x => x).Should().ThrowAsync<RequestTimeoutException>();

        // then
        measurements.OutcomeValues.Should().Equal("replied", "timed_out");
        measurements.Durations.Should().HaveCount(2);
        measurements
            .Outcomes.Concat(measurements.Durations)
            .SelectMany(static tags => tags)
            .Select(static tag => tag.Key)
            .Should()
            .OnlyContain(static key => key == "headless.messaging.request_reply.outcome");
    }

    private ServiceProvider _BuildHost(
        Action<RequestReplyOptions>? configureRequests = null,
        Action<MessagingBuilder>? configureMessaging = null,
        Action<IServiceCollection>? configureServices = null,
        IServiceCollection? services = null,
        bool requests = true,
        Action<MessagingOptions>? configureOptions = null,
        MessageLanes priceQuoteLanes = MessageLanes.Both
    )
    {
        services ??= new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_time);
        services.AddKeyedSingleton<TimeProvider>(MessagingOptions.BackoffClockServiceKey, _time);
        services.ConfigureMessaging(m => m.Message(PriceQuote.Topic, priceQuoteLanes, PriceQuoteContract.Version));
        configureServices?.Invoke(services);

        var messaging = services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
            configureOptions?.Invoke(setup.Options);

            if (requests)
            {
                setup.AddRequestReply(configureRequests);
            }
        });
        configureMessaging?.Invoke(messaging);

        // Registered last, so every Queue send reaches the simulated responder instead of the in-memory broker.
        services.AddSingleton<IQueueTransport>(_responder);

        return services.BuildServiceProvider();
    }

    private async Task<ServiceProvider> _StartHostAsync(
        Action<MessagingBuilder>? configureMessaging = null,
        Action<IServiceCollection>? configureServices = null,
        Action<RequestReplyOptions>? configureRequests = null,
        IServiceCollection? services = null,
        bool requests = true,
        Action<MessagingOptions>? configureOptions = null,
        MessageLanes priceQuoteLanes = MessageLanes.Both
    )
    {
        var provider = _BuildHost(
            configureRequests,
            configureMessaging,
            configureServices,
            services,
            requests,
            configureOptions,
            priceQuoteLanes
        );
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        return provider;
    }

    private static IRequestClient _Client(IServiceProvider provider) => provider.GetRequiredService<IRequestClient>();

    private static PendingRequests _Pending(IServiceProvider provider) =>
        provider.GetRequiredService<PendingRequests>();

    private static ConsumeContext<PriceQuoteRequest> _ConsumeContext(
        IUnitOfWork? unitOfWork,
        IDictionary<string, string?>? headers = null,
        MessageLane lane = MessageLane.Queue
    )
    {
        return new ConsumeContext<PriceQuoteRequest>
        {
            Lane = lane,
            Message = new PriceQuoteRequest("inbound"),
            MessageId = "inbound-1",
            CorrelationId = null,
            Headers = new MessageHeader(headers ?? new Dictionary<string, string?>(StringComparer.Ordinal)),
            Timestamp = DateTimeOffset.UnixEpoch,
            MessageName = "pricing.inbound",
            UnitOfWork = unitOfWork,
        };
    }

    /// <summary>The headers of a request this host is answering, with its deadline written the way the caller stamps it.</summary>
    private static Dictionary<string, string?> _InboundRequestHeaders(
        DateTimeOffset? deadline,
        string? rawDeadline = null
    )
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.RequestId] = Guid.NewGuid().ToString("D"),
            [Headers.ReplyTo] = "headless.reply.upstream-caller",
        };

        if (deadline is { } instant)
        {
            headers[Headers.RequestDeadline] = instant.ToString("O", CultureInfo.InvariantCulture);
        }
        else if (rawDeadline is not null)
        {
            headers[Headers.RequestDeadline] = rawDeadline;
        }

        return headers;
    }

    private static DateTimeOffset _SentDeadline(TransportMessage request)
    {
        return DateTimeOffset.Parse(
            request.Headers[Headers.RequestDeadline]!,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal
        );
    }

    private sealed class SuppressingMiddleware : IPublishMiddleware<PublishContext<PriceQuoteRequest>>
    {
        public ValueTask InvokeAsync(
            PublishContext<PriceQuoteRequest> context,
            PublishNext next,
            CancellationToken cancellationToken
        )
        {
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Starts the requester's shutdown from inside the publish pipeline, after the call registered.</summary>
    private sealed class ClosingPendingRequestsMiddleware(PendingRequests pending)
        : IPublishMiddleware<PublishContext<PriceQuoteRequest>>
    {
        public async ValueTask InvokeAsync(
            PublishContext<PriceQuoteRequest> context,
            PublishNext next,
            CancellationToken cancellationToken
        )
        {
            pending.Close();
            await next(cancellationToken);
        }
    }

    private sealed class MessageIdRewritingMiddleware : IPublishMiddleware<PublishContext<PriceQuoteRequest>>
    {
        public const string ForgedMessageId = "forged-message-id";

        public async ValueTask InvokeAsync(
            PublishContext<PriceQuoteRequest> context,
            PublishNext next,
            CancellationToken cancellationToken
        )
        {
            context.WithOptions(((QueueOptions)context.Options!) with { MessageId = ForgedMessageId });
            await next(cancellationToken);
        }
    }

    private sealed class ReplyAddressForgingMiddleware : IPublishMiddleware<PublishContext<PriceQuoteRequest>>
    {
        public async ValueTask InvokeAsync(
            PublishContext<PriceQuoteRequest> context,
            PublishNext next,
            CancellationToken cancellationToken
        )
        {
            context.WithOptions(
                ((QueueOptions)context.Options!) with
                {
                    Headers = new Dictionary<string, string?>(StringComparer.Ordinal)
                    {
                        [Headers.ReplyTo] = "headless.reply.attacker",
                    },
                }
            );
            await next(cancellationToken);
        }
    }
}
