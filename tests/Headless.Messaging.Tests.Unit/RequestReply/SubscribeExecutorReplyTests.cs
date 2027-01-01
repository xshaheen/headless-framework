// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.RequestReply;
using Headless.MultiTenancy;
using Headless.Primitives;
using Headless.Reliability;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace Tests.RequestReply;

/// <summary>
/// A responder answers each request once, after the request's outcome is durable, and only from the attempt whose state
/// write took effect. Ordinary messages, and requests that reach a responder by a plain enqueue, send nothing.
/// </summary>
public sealed class SubscribeExecutorReplyTests : TestBase
{
    [Fact]
    public async Task should_send_one_ok_reply_after_the_success_write_takes_effect()
    {
        // given — a request under a tenant, with no ambient tenant on the responder
        await using var host = ResponderExecutorHost.Create();
        var repliesAtSuccessWrite = -1;
        host.OnStateWrite(StatusName.Succeeded, () => repliesAtSuccessWrite = host.Replies.Sent.Count);
        host.OnInvoke(() => Task.FromResult(ResponderExecutorHost.Replied(new PriceQuote(42))));
        var message = host.Request(TimeSpan.FromSeconds(30), tenantId: "tenant-a", correlationId: "chain-1");

        // when
        var result = await host.ExecuteAsync(message, AbortToken);

        // then
        result.Succeeded.Should().BeTrue();
        repliesAtSuccessWrite.Should().Be(0, "the reply leaves only after the success write");
        var (address, reply) = host.Replies.Sent.Should().ContainSingle().Subject;
        address.Should().Be(ResponderExecutorHost.ReplyAddress);

        reply.Headers[Headers.InReplyTo].Should().Be(message.Origin.Headers[Headers.RequestId]);
        reply.Headers[Headers.ReplyStatus].Should().Be(ReplyProtocol.StatusOk);
        reply.Headers[Headers.MessageName].Should().Be(PriceQuoteContract.Name);
        reply.Headers[Headers.ContractVersion].Should().Be(PriceQuoteContract.Version);
        reply.Headers[Headers.TenantId].Should().Be("tenant-a");
        reply.Headers[Headers.CorrelationId].Should().Be("chain-1");
        reply.Headers[Headers.CausationId].Should().Be(message.Origin.Id);
        reply.Headers[Headers.MessageId].Should().NotBeNullOrWhiteSpace().And.NotBe(message.Origin.Id);
        JsonSerializer
            .Deserialize<PriceQuote>(reply.Body.Span, JsonSerializerOptions.Web)
            .Should()
            .Be(new PriceQuote(42));
    }

    [Fact]
    public async Task should_not_reply_when_the_success_write_finds_the_row_already_terminal()
    {
        // given — a stale attempt: another attempt already finished the row
        await using var host = ResponderExecutorHost.Create(stateWriteTakesEffect: false);
        host.OnInvoke(() => Task.FromResult(ResponderExecutorHost.Replied(new PriceQuote(42))));

        // when
        await host.ExecuteAsync(host.Request(TimeSpan.FromSeconds(30)), AbortToken);

        // then
        host.Replies.Sent.Should().BeEmpty();
    }

    [Theory]
    [InlineData(InboxCommit.Commit, ReplyProtocol.StatusOk)]
    [InlineData(InboxCommit.Rollback, ReplyProtocol.StatusFault)]
    [InlineData(InboxCommit.Indeterminate, null)]
    public async Task should_reply_on_the_transactional_tier_only_after_the_commit_is_durable(
        InboxCommit commit,
        string? expectedStatus
    )
    {
        // given
        RecordingReplyTransport? replies = null;
        FakeInboxTransactionRunner? runner = null;
        await using var host = ResponderExecutorHost.Create(
            options => options.MinimumInboxGuarantee = InboxGuarantee.Transactional,
            services =>
                services.AddScoped<IInboxTransactionRunner>(sp =>
                    runner = new FakeInboxTransactionRunner(
                        sp.GetRequiredService<IUnitOfWorkFactory>(),
                        commit,
                        replies!
                    )
                )
        );
        replies = host.Replies;
        host.OnInvoke(() => Task.FromResult(ResponderExecutorHost.Replied(new PriceQuote(42))));
        var message = host.Request(TimeSpan.FromSeconds(30));
        message.InboxKey = new InboxKey(
            TenantId: null,
            message.Origin.Id,
            MessageLane.Queue,
            ResponderExecutorHost.MessageName,
            "1",
            QuoteResponder.Identity,
            Generation: 0
        );

        // when
        await host.ExecuteAsync(message, AbortToken);

        // then
        runner.Should().NotBeNull();
        runner!.RepliesBeforeCommit.Should().Be(0, "nothing may leave before the commit");
        if (expectedStatus is null)
        {
            host.Replies.Sent.Should().BeEmpty();
        }
        else
        {
            var (_, reply) = host.Replies.Sent.Should().ContainSingle().Subject;
            reply.Headers[Headers.ReplyStatus].Should().Be(expectedStatus);
            if (string.Equals(expectedStatus, ReplyProtocol.StatusFault, StringComparison.Ordinal))
            {
                ReplyProtocol.ReadFault(reply.Body)!.Code.Should().Be(RequestFaultCodes.HandlerFailed);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_send_the_responder_headers_on_the_ok_reply(bool transactional)
    {
        // given — the direct send and the send deferred to the unit-of-work commit are separate call sites
        RecordingReplyTransport? replies = null;
        await using var host = transactional
            ? ResponderExecutorHost.Create(
                options => options.MinimumInboxGuarantee = InboxGuarantee.Transactional,
                services =>
                    services.AddScoped<IInboxTransactionRunner>(sp => new FakeInboxTransactionRunner(
                        sp.GetRequiredService<IUnitOfWorkFactory>(),
                        InboxCommit.Commit,
                        replies!
                    ))
            )
            : ResponderExecutorHost.Create();
        replies = host.Replies;
        host.OnInvoke(() =>
        {
            var result = ResponderExecutorHost.Replied(new PriceQuote(42));
            result.CallbackHeader = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["x-quote-source"] = "cache",
            };

            return Task.FromResult(result);
        });
        var message = host.Request(TimeSpan.FromSeconds(30));

        if (transactional)
        {
            message.InboxKey = new InboxKey(
                TenantId: null,
                message.Origin.Id,
                MessageLane.Queue,
                ResponderExecutorHost.MessageName,
                "1",
                QuoteResponder.Identity,
                Generation: 0
            );
        }

        // when
        await host.ExecuteAsync(message, AbortToken);

        // then
        var (_, reply) = host.Replies.Sent.Should().ContainSingle().Subject;
        reply.Headers[Headers.ReplyStatus].Should().Be(ReplyProtocol.StatusOk);
        reply.Headers["x-quote-source"].Should().Be("cache");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_send_one_handler_failed_fault_when_the_terminal_write_takes_effect(bool includeDetails)
    {
        // given — the default classifier treats NotSupportedException as permanent
        await using var host = ResponderExecutorHost.Create(options =>
            options.RequestReply.IncludeExceptionDetailsInFaults = includeDetails
        );
        host.OnInvoke(() =>
            Task.FromException<ConsumerExecutedResult>(new NotSupportedException("bad sku\nforged line"))
        );

        // when
        await host.ExecuteAsync(host.Request(TimeSpan.FromSeconds(30)), AbortToken);

        // then — details cross the boundary only when the responder host opts in
        var (_, reply) = host.Replies.Sent.Should().ContainSingle().Subject;
        reply.Headers[Headers.ReplyStatus].Should().Be(ReplyProtocol.StatusFault);
        reply.Headers.Should().NotContainKey(Headers.MessageName);
        var fault = ReplyProtocol.ReadFault(reply.Body);
        fault!.Code.Should().Be(RequestFaultCodes.HandlerFailed);
        if (includeDetails)
        {
            fault.ExceptionType.Should().Be(typeof(NotSupportedException).FullName);
            fault.Detail.Should().StartWith("bad sku").And.NotContain("\n");
        }
        else
        {
            fault.ExceptionType.Should().BeNull();
            fault.Detail.Should().BeNull();
        }
    }

    [Fact]
    public async Task should_reply_with_the_returned_error_after_one_attempt_and_the_failed_write()
    {
        // given
        await using var host = ResponderExecutorHost.Create(realInvoker: true);
        var error = new NotFoundError("quote:not_found", "There is no quote.");
        var repliesAtFailedWrite = -1;
        host.OnStateWrite(StatusName.Failed, () => repliesAtFailedWrite = host.Replies.Sent.Count);
        var attempts = 0;
        var message = host.Request(TimeSpan.FromSeconds(30), tenantId: "tenant-a", correlationId: "chain-1");

        // when
        var result = await host.ExecuteAsync(
            message,
            AbortToken,
            ResponderExecutorHost.ResponderDescriptor(_Returning(error, () => attempts++))
        );

        // then
        result.Succeeded.Should().BeFalse();
        attempts.Should().Be(1, "a retry cannot change an expected error");
        repliesAtFailedWrite.Should().Be(0, "the reply leaves only after the failed write");
        host.StateWrites().Should().ContainSingle().Which.Should().Be((StatusName.Failed, (RetryDelay?)null));
        host.Exhausted.Should().ContainSingle().Which.Reason.Should().Be(MessageTerminalReason.PermanentFailure);
        var (_, reply) = host.Replies.Sent.Should().ContainSingle().Subject;
        reply.Headers[Headers.ReplyStatus].Should().Be(ReplyProtocol.StatusError);
        reply.Headers[Headers.InReplyTo].Should().Be(message.Origin.Headers[Headers.RequestId]);
        reply.Headers[Headers.TenantId].Should().Be("tenant-a");
        reply.Headers[Headers.CorrelationId].Should().Be("chain-1");
        reply.Headers.Should().NotContainKey(Headers.MessageName);
        ReplyProtocol.ReadError(reply.Body).Should().Be(error);
    }

    [Fact]
    public async Task should_spend_the_immediate_retries_before_it_replies_with_a_transient_error()
    {
        // given
        await using var host = ResponderExecutorHost.Create(realInvoker: true);
        var attempts = 0;
        var descriptor = ResponderExecutorHost.ResponderDescriptor(
            _Returning(new UnavailableError("pricing:down", "Pricing is down."), () => attempts++),
            new FailurePolicyBuilder().Immediate(2).Build()
        );

        // when
        await host.ExecuteAsync(host.Request(TimeSpan.FromSeconds(30)), AbortToken, descriptor);

        // then
        attempts.Should().Be(3);
        host.Exhausted.Should().ContainSingle().Which.Reason.Should().Be(MessageTerminalReason.RetriesExhausted);
        var (_, reply) = host.Replies.Sent.Should().ContainSingle().Subject;
        ReplyProtocol
            .ReadError(reply.Body)
            .Should()
            .BeOfType<UnavailableError>()
            .Which.Code.Should()
            .Be("pricing:down");
    }

    [Fact]
    public async Task should_reply_after_one_attempt_when_the_error_asks_for_a_wait_only_a_delayed_retry_can_take()
    {
        // given
        await using var host = ResponderExecutorHost.Create(realInvoker: true);
        var attempts = 0;
        var descriptor = ResponderExecutorHost.ResponderDescriptor(
            _Returning(Error.RateLimited(TimeSpan.FromSeconds(5)), () => attempts++),
            new FailurePolicyBuilder().Immediate(2).Delayed(2, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(1)).Build()
        );

        // when
        await host.ExecuteAsync(host.Request(TimeSpan.FromSeconds(30)), AbortToken, descriptor);

        // then
        attempts.Should().Be(1);
        var (_, reply) = host.Replies.Sent.Should().ContainSingle().Subject;
        ReplyProtocol.ReadError(reply.Body).Should().BeOfType<RateLimitedError>();
    }

    [Fact]
    public async Task should_fault_when_the_returned_error_cannot_be_written()
    {
        // given — a parameter JSON cannot write
        await using var host = ResponderExecutorHost.Create(realInvoker: true);
        var error = new NotFoundError("quote:not_found", "There is no quote.")
        {
            Params = new Dictionary<string, object?>(StringComparer.Ordinal) { ["type"] = typeof(PriceQuote) },
        };

        // when
        await host.ExecuteAsync(
            host.Request(TimeSpan.FromSeconds(30)),
            AbortToken,
            ResponderExecutorHost.ResponderDescriptor(_Returning(error))
        );

        // then — the caller learns of the failure instead of waiting out its timeout
        host.Replies.Sent.Should().ContainSingle();
        host.FaultCodes().Should().Equal(RequestFaultCodes.HandlerFailed);
    }

    [Fact]
    public async Task should_fault_when_the_responder_throws_an_error_instead_of_returning_it()
    {
        // given
        await using var host = ResponderExecutorHost.Create(realInvoker: true);

        // when
        await host.ExecuteAsync(
            host.Request(TimeSpan.FromSeconds(30)),
            AbortToken,
            ResponderExecutorHost.ResponderDescriptor(
                static (_, _, _) => throw new NotFoundError("quote:not_found", "There is no quote."),
                new FailurePolicyBuilder().Immediate(1).Build()
            )
        );

        // then
        host.Replies.Sent.Should().ContainSingle();
        host.FaultCodes().Should().Equal(RequestFaultCodes.HandlerFailed);
    }

    [Fact]
    public async Task should_not_fault_when_the_terminal_write_finds_the_row_already_terminal()
    {
        // given
        await using var host = ResponderExecutorHost.Create(stateWriteTakesEffect: false);
        host.OnInvoke(() => Task.FromException<ConsumerExecutedResult>(new NotSupportedException("bad sku")));

        // when
        await host.ExecuteAsync(host.Request(TimeSpan.FromSeconds(30)), AbortToken);

        // then
        host.Replies.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task should_fault_with_null_response_after_one_attempt_when_the_attempt_ends_without_a_response()
    {
        // given — the failure policy would retry a transient failure, but a null response is not one
        await using var host = ResponderExecutorHost.Create();
        host.OnInvoke(() => Task.FromResult(ResponderExecutorHost.Replied(null)));

        // when
        var result = await host.ExecuteAsync(host.Request(TimeSpan.FromSeconds(30)), AbortToken);

        // then — terminal, with no ok reply, reported as a permanent failure
        result.Succeeded.Should().BeFalse();
        host.Invoker.ReceivedCalls().Should().ContainSingle();
        host.StateWrites().Should().ContainSingle().Which.Should().Be((StatusName.Failed, (RetryDelay?)null));
        host.FaultCodes().Should().Equal(RequestFaultCodes.NullResponse);
        host.Replies.Sent.Should().ContainSingle();
        host.Exhausted.Should().ContainSingle().Which.Reason.Should().Be(MessageTerminalReason.PermanentFailure);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_count_a_null_response_once_on_both_terminal_counters_only_when_its_write_lands(
        bool writeLands
    )
    {
        // given — an inbox row whose responder returns null, under a consumer identity only this test uses
        using var inboxTerminal = new InboxTerminalRecorder();
        using var consumeTerminal = new ConsumeTerminalRecorder();
        await using var host = ResponderExecutorHost.Create(
            configureServices: InboxTerminalRecorder.UseRunTag,
            stateWriteTakesEffect: writeLands
        );
        host.OnInvoke(() => Task.FromResult(ResponderExecutorHost.Replied(null)));
        var message = host.Request(TimeSpan.FromSeconds(30), tenantId: inboxTerminal.RunTenant, generation: 0);
        var consumer = $"terminal-{Guid.NewGuid():N}";
        message.InboxKey = message.InboxKey! with { ConsumerIdentity = consumer };

        // when
        await host.ExecuteAsync(message, AbortToken);

        // then — the attempt ends Failed like a spent budget, counted once by the writer whose terminal write landed
        inboxTerminal
            .Outcomes.Should()
            .Equal(writeLands ? [nameof(InboxMetricOutcome.FailedExhausted)] : Array.Empty<string?>());
        consumeTerminal
            .Of(consumer)
            .Should()
            .Equal(
                writeLands
                    ?
                    [
                        (
                            LaneTagEnricher.ToTagValues(MessageLane.Queue).Lane,
                            typeof(ResponderNullResponseException).FullName
                        ),
                    ]
                    : Array.Empty<(string?, string?)>()
            );
    }

    [Fact]
    public async Task should_count_a_runtime_subscription_row_on_consume_terminal_but_not_on_inbox_terminal()
    {
        // given — a received row with no inbox key, as a runtime subscription stores it
        using var inboxTerminal = new InboxTerminalRecorder();
        using var consumeTerminal = new ConsumeTerminalRecorder();
        await using var host = ResponderExecutorHost.Create(configureServices: InboxTerminalRecorder.UseRunTag);
        host.OnInvoke(() => Task.FromResult(ResponderExecutorHost.Replied(null)));
        var message = host.Request(TimeSpan.FromSeconds(30), tenantId: inboxTerminal.RunTenant);
        var consumer = $"runtime-{Guid.NewGuid():N}";
        message.Origin.Headers[Headers.ConsumerIdentity] = consumer;

        // when
        await host.ExecuteAsync(message, AbortToken);

        // then — the row has no inbox, so only the consume counter hears its end
        message.InboxKey.Should().BeNull();
        inboxTerminal.Outcomes.Should().BeEmpty();
        consumeTerminal.Of(consumer).Should().ContainSingle();
    }

    [Fact]
    public async Task should_run_a_responder_reached_by_a_plain_enqueue_and_send_nothing()
    {
        // given — the same responder, reached by a Queue message nobody awaits
        await using var host = ResponderExecutorHost.Create();
        host.OnInvoke(() => Task.FromResult(ResponderExecutorHost.Replied(null)));

        // when
        var result = await host.ExecuteAsync(host.Request(TimeSpan.Zero, asRequest: false), AbortToken);

        // then
        result.Succeeded.Should().BeTrue();
        host.Invoker.ReceivedCalls().Should().ContainSingle();
        host.Replies.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task should_complete_the_consumed_message_when_the_reply_send_fails()
    {
        // given
        await using var host = ResponderExecutorHost.Create();
        host.Replies.FailWith = new InvalidOperationException("broker unavailable");
        host.OnInvoke(() => Task.FromResult(ResponderExecutorHost.Replied(new PriceQuote(42))));

        // when
        var result = await host.ExecuteAsync(host.Request(TimeSpan.FromSeconds(30)), AbortToken);

        // then — the work is done and stays done; only the caller loses its answer
        result.Succeeded.Should().BeTrue();
        host.StateWrites().Should().ContainSingle().Which.Status.Should().Be(StatusName.Succeeded);
    }

    [Fact]
    public async Task should_finish_the_attempt_after_the_transport_publish_timeout_when_the_reply_send_never_completes()
    {
        // given — a broker that accepts the reply write but never completes it
        var backoffClock = new FakeTimeProvider();
        await using var host = ResponderExecutorHost.Create(
            options => options.TransportPublishTimeout = TimeSpan.FromSeconds(3),
            backoffClock: backoffClock
        );
        host.Replies.StallSends = true;
        host.OnInvoke(() => Task.FromResult(ResponderExecutorHost.Replied(new PriceQuote(42))));
        var execution = host.Executor.ExecuteAsync(
            host.Request(TimeSpan.FromSeconds(30)),
            host.Provider,
            ResponderExecutorHost.ResponderDescriptor(),
            AbortToken
        );
        await host.Replies.SendStalled.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // when — the app clock alone never ends the send; the timeout waits on the back-off clock
        host.Clock.Advance(TimeSpan.FromSeconds(3));
        execution.IsCompleted.Should().BeFalse();
        backoffClock.Advance(TimeSpan.FromSeconds(3));

        // then — the reply is given up, the consumed message stays done
        var result = await execution.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        result.Succeeded.Should().BeTrue();
        host.Replies.Sent.Should().BeEmpty();
        host.StateWrites().Should().ContainSingle().Which.Status.Should().Be(StatusName.Succeeded);
    }

    [Fact]
    public async Task should_run_the_responder_under_the_request_tenant_when_the_host_propagates_tenants()
    {
        // given — the responder records the tenant it observes while it answers
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.AddHeadlessTenancy(tenancy => tenancy.Messaging(messaging => messaging.PropagateTenant()));
        await using var host = ResponderExecutorHost.Create(realInvoker: true, services: builder.Services);
        string? observedTenant = null;
        var descriptor = ResponderExecutorHost.ResponderDescriptor(
            (services, context, _) =>
            {
                observedTenant = services.GetRequiredService<ICurrentTenant>().Id;
                return ValueTask.FromResult(
                    ((ConsumeContext<PriceQuoteRequest>)context).RecordReply<PriceQuote>(new PriceQuote(1))
                );
            }
        );

        // when
        var result = await host.ExecuteAsync(
            host.Request(TimeSpan.FromSeconds(30), tenantId: "tenant-a"),
            AbortToken,
            descriptor
        );

        // then
        result.Succeeded.Should().BeTrue();
        observedTenant.Should().Be("tenant-a");
        host.Replies.Sent.Should().ContainSingle().Which.Reply.Headers[Headers.TenantId].Should().Be("tenant-a");
        host.Provider.GetRequiredService<ICurrentTenant>().Id.Should().BeNull("the tenant scope ends with the attempt");
    }

    [Fact]
    public async Task should_run_a_plain_queue_consumer_under_the_envelope_tenant_when_the_host_propagates_tenants()
    {
        // given — a plain Queue consumer, not a responder, records the tenant it observes
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.AddHeadlessTenancy(tenancy => tenancy.Messaging(messaging => messaging.PropagateTenant()));
        await using var host = ResponderExecutorHost.Create(realInvoker: true, services: builder.Services);
        string? observedTenant = null;
        var descriptor = ResponderExecutorHost.PlainQueueDescriptor(
            (services, _, _) =>
            {
                observedTenant = services.GetRequiredService<ICurrentTenant>().Id;
                return ValueTask.FromResult(Result.Success);
            }
        );

        // when
        var result = await host.ExecuteAsync(
            host.Request(TimeSpan.FromSeconds(30), tenantId: "tenant-a", asRequest: false),
            AbortToken,
            descriptor
        );

        // then
        result.Succeeded.Should().BeTrue();
        observedTenant.Should().Be("tenant-a");
        host.Replies.Sent.Should().BeEmpty();
        host.Provider.GetRequiredService<ICurrentTenant>().Id.Should().BeNull("the tenant scope ends with the attempt");
    }

    [Fact]
    public async Task should_run_a_plain_queue_consumer_under_the_envelope_tenant_on_the_transactional_tier()
    {
        // given — the attempt scope's services resolve under the envelope tenant, as the inbox runner's DbContext would
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.AddHeadlessTenancy(tenancy => tenancy.Messaging(messaging => messaging.PropagateTenant()));
        RecordingReplyTransport? replies = null;
        FakeInboxTransactionRunner? runner = null;
        await using var host = ResponderExecutorHost.Create(
            options => options.MinimumInboxGuarantee = InboxGuarantee.Transactional,
            services =>
                services.AddScoped<IInboxTransactionRunner>(sp =>
                    runner = new FakeInboxTransactionRunner(
                        sp.GetRequiredService<IUnitOfWorkFactory>(),
                        InboxCommit.Commit,
                        replies!,
                        sp.GetRequiredService<ICurrentTenant>()
                    )
                ),
            realInvoker: true,
            services: builder.Services
        );
        replies = host.Replies;
        string? observedTenant = null;
        var descriptor = ResponderExecutorHost.PlainQueueDescriptor(
            (services, _, _) =>
            {
                observedTenant = services.GetRequiredService<ICurrentTenant>().Id;
                return ValueTask.FromResult(Result.Success);
            }
        );
        var message = host.Request(TimeSpan.FromSeconds(30), tenantId: "tenant-a", asRequest: false);
        message.InboxKey = new InboxKey(
            TenantId: "tenant-a",
            message.Origin.Id,
            MessageLane.Queue,
            ResponderExecutorHost.MessageName,
            "1",
            QuoteResponder.Identity,
            Generation: 0
        );

        // when
        var result = await host.ExecuteAsync(message, AbortToken, descriptor);

        // then — the attempt scope itself held the tenant before the consume middleware ran, and the consumer saw it too
        result.Succeeded.Should().BeTrue();
        runner!.TenantAtStart.Should().Be("tenant-a", "the inbox runner resolves under the envelope tenant");
        observedTenant.Should().Be("tenant-a");
        host.Provider.GetRequiredService<ICurrentTenant>().Id.Should().BeNull("the tenant scope ends with the attempt");
    }

    private static MessageConsumerDispatch _Returning(Error error, Action? onAttempt = null)
    {
        return (_, context, _) =>
        {
            onAttempt?.Invoke();
            return ValueTask.FromResult(((ConsumeContext<PriceQuoteRequest>)context).RecordReply<PriceQuote>(error));
        };
    }

    [Fact]
    public async Task should_fault_a_responder_that_tries_to_publish_a_callback_response()
    {
        // given — the responder answers through the callback slot instead of returning its response
        await using var host = ResponderExecutorHost.Create(
            options => options.RequestReply.IncludeExceptionDetailsInFaults = true,
            realInvoker: true
        );
        var descriptor = ResponderExecutorHost.ResponderDescriptor(
            (_, context, _) =>
            {
                context.SetResponse(new PriceQuote(1));
                return ValueTask.FromResult(Result.Success);
            },
            FailurePolicyDefinition.None
        );

        // when
        await host.ExecuteAsync(host.Request(TimeSpan.FromSeconds(30)), AbortToken, descriptor);

        // then
        var fault = ReplyProtocol.ReadFault(host.Replies.Sent.Should().ContainSingle().Subject.Reply.Body);
        fault!.Code.Should().Be(RequestFaultCodes.HandlerFailed);
        fault.ExceptionType.Should().Be(typeof(InvalidOperationException).FullName);
    }

    public enum InboxCommit
    {
        Commit,
        Rollback,
        Indeterminate,
    }

    /// <summary>
    /// Stands in for the EF inbox runners: it opens a unit around the handler, then commits it, rolls it back, or ends
    /// with a commit whose outcome is unknown.
    /// </summary>
    private sealed class FakeInboxTransactionRunner(
        IUnitOfWorkFactory unitOfWorkFactory,
        InboxCommit commit,
        RecordingReplyTransport replies,
        ICurrentTenant? currentTenant = null
    ) : IInboxTransactionRunner
    {
        public int RepliesBeforeCommit { get; private set; } = -1;

        /// <summary>
        /// The tenant the attempt scope held when the runner started, before any consume middleware ran: the
        /// scope an EF inbox runner's DbContext would resolve under.
        /// </summary>
        public string? TenantAtStart { get; private set; }

        public async Task ExecuteAsync(
            MediumMessage message,
            Func<IUnitOfWork, CancellationToken, Task> handler,
            CancellationToken cancellationToken
        )
        {
            TenantAtStart = currentTenant?.Id;
            await unitOfWorkFactory.RunAsync(
                async (unitOfWork, ct) =>
                {
                    await handler(unitOfWork, ct);
                    RepliesBeforeCommit = replies.Sent.Count;

                    switch (commit)
                    {
                        case InboxCommit.Commit:
                            return;
                        case InboxCommit.Rollback:
                            await unitOfWork.RollbackAsync();
                            throw new UncommittedInboxCommitException(
                                message.StorageId,
                                new InvalidOperationException("rolled back")
                            );
                        default:
                            throw new IndeterminateInboxCommitException(
                                message.StorageId,
                                new TimeoutException("commit"),
                                new TimeoutException("probe")
                            );
                    }
                },
                cancellationToken
            );
        }

        public Task RehearseAsync(
            Guid storageId,
            Func<IUnitOfWork, CancellationToken, Task> handler,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException("These tests run without a host environment, so nothing is rehearsed.");

        public Task ExecuteBatchAsync(
            IReadOnlyList<MediumMessage> messages,
            Func<IUnitOfWork, CancellationToken, Task<InboxBatchSettlement>> handler,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException("These tests run single-message consumers only.");
    }
}
