// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Text;
using Headless.Messaging;
using Headless.Messaging.Transport;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Tests.Guarantees;
using Tests.Simulation;
using MessagingHeaders = Headless.Messaging.Headers;

namespace Tests.ClaimCheck;

/// <summary>
/// A route that opts into the claim check, on the real pipeline against the simulated broker and store: an
/// over-threshold body goes to the claim check before the outbox write, the row and the wire carry only its reference,
/// and the consumer still receives the whole message. A body that comes back missing or altered ends the message
/// without running the handler; a store that cannot be reached is retried.
/// </summary>
public sealed class ClaimCheckPipelineTests : TestBase
{
    private const string _OrderId = "order-1";

    private readonly FakeMessageClaimCheck _claimCheck = new();
    private readonly PipelineProbe _probe = new();
    private readonly WireBodies _wire = new();

    [Fact]
    [Guarantee("MSG-PUB-12")]
    public async Task should_claim_an_over_threshold_body_and_hand_the_consumer_the_whole_message()
    {
        // given
        await using var host = await _StartAsync(thresholdBytes: 1);

        // when
        await host.EnqueueAsync(_OrderId, AbortToken);
        await host.WithinBoundAsync(_probe.WhenCompletedAsync(_OrderId, 1), AbortToken);

        // then: the body went to the claim check once, named by its message and lane
        var store = _claimCheck.Stores.Should().ContainSingle().Subject;
        store.MessageName.Should().Be(PipelineOrder.Name);
        store.Lane.Should().Be(MessageLane.Queue);

        // and: the wire carried the placeholder and the reference, never the payload
        var delivery = _wire.Deliveries.Should().ContainSingle().Subject;
        delivery.Body.Should().Be("null");
        delivery.ClaimCheck.Should().StartWith("v1;length=");

        // and: neither stored row holds the payload
        var published = (await host.PublishedRowsAsync(AbortToken)).Should().ContainSingle().Subject;
        published.Content.Should().Contain(MessagingHeaders.ClaimCheck).And.NotContain(_OrderId);
        // The outcome is written after the handler returns, so the row is awaited rather than read once.
        var received = await host.WaitForRowAsync(static row => row.StatusName == StatusName.Succeeded, AbortToken);
        (await host.ReceivedRowsAsync(AbortToken)).Should().ContainSingle();
        received.Content.Should().Contain(MessagingHeaders.ClaimCheck).And.NotContain(_OrderId);
    }

    [Fact]
    public async Task should_keep_a_body_inline_when_it_fits_the_threshold()
    {
        // given
        await using var host = await _StartAsync(thresholdBytes: 4096);

        // when
        await host.EnqueueAsync(_OrderId, AbortToken);
        await host.WithinBoundAsync(_probe.WhenCompletedAsync(_OrderId, 1), AbortToken);

        // then
        _claimCheck.Stores.Should().BeEmpty();
        var delivery = _wire.Deliveries.Should().ContainSingle().Subject;
        delivery.ClaimCheck.Should().BeNull();
        delivery.Body.Should().Contain(_OrderId);
    }

    [Fact]
    [Guarantee("MSG-PUB-12")]
    public async Task should_claim_the_body_of_a_direct_send()
    {
        // given
        await using var host = await _StartAsync(thresholdBytes: 1);

        // when
        await host.EnqueueAsync(_OrderId, new QueueOptions { DeliveryMode = DeliveryMode.Direct }, AbortToken);
        await host.WithinBoundAsync(_probe.WhenCompletedAsync(_OrderId, 1), AbortToken);

        // then
        _claimCheck.Stores.Should().ContainSingle();
        _wire.Deliveries.Should().ContainSingle().Which.Body.Should().Be("null");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_tell_the_claim_check_when_a_delayed_or_scheduled_message_becomes_due(bool delayed)
    {
        // given
        await using var host = await _StartAsync(thresholdBytes: 1);
        var wait = TimeSpan.FromMinutes(5);
        var due = host.Clock.GetUtcNow() + wait;
        var options = delayed ? new QueueOptions { Delay = wait } : new QueueOptions { ScheduledAt = due };

        // when
        await host.EnqueueAsync(_OrderId, options, AbortToken);

        // then
        _claimCheck.Stores.Should().ContainSingle().Which.NotBefore.Should().Be(due);
    }

    // The lost commit reply keeps the publisher from handing the row to the dispatcher, so relay pickup rebuilds the
    // message from the stored row, which holds no payload.
    [Fact]
    [Guarantee("MSG-PUB-12")]
    public async Task should_send_the_placeholder_when_relay_pickup_sends_a_claimed_row_from_the_store()
    {
        // given
        await using var host = await _StartAsync(thresholdBytes: 1);
        host.Faults.LoseStoreReply(StorageOperation.StoreMessage);
        var enqueue = () => host.EnqueueAsync(_OrderId, AbortToken);
        await enqueue.Should().ThrowAsync<SimulatedStoreException>();

        // when
        await host.RunRetryPickupAsync(
            TimeSpan.FromSeconds(30) + PipelineHosts.PollInterval,
            AbortToken,
            StorageOperation.GetPublishedMessagesOfNeedRetry
        );
        await host.WithinBoundAsync(_probe.WhenCompletedAsync(_OrderId, 1), AbortToken);

        // then
        _claimCheck.Stores.Should().ContainSingle();
        var delivery = _wire.Deliveries.Should().ContainSingle().Subject;
        delivery.Body.Should().Be("null");
        delivery.ClaimCheck.Should().NotBeNull();
    }

    [Fact]
    public async Task should_keep_a_failed_published_row_reference_only()
    {
        // given: one send in all, which the broker refuses
        await using var host = await _StartAsync(
            thresholdBytes: 1,
            static setup =>
            {
                var policy = setup.Options.RetryPolicy;
                policy.RetryStrategy.MaxRetryAttempts = 0;
                policy.MaxPersistedRetries = 0;
            }
        );
        host.Faults.FailPublishes(1);

        // when
        await host.EnqueueAsync(_OrderId, AbortToken);
        var row = await host.WaitForPublishedRowAsync(static row => row.StatusName == StatusName.Failed, AbortToken);

        // then
        row.Content.Should().Contain(MessagingHeaders.ClaimCheck).And.NotContain(_OrderId);
    }

    // The resolved body goes to the handler only, so the failure write after it stores the reference, not the body.
    [Fact]
    [Guarantee("MSG-PUB-12")]
    public async Task should_keep_a_failed_received_row_reference_only_after_the_handler_throws()
    {
        // given: a handler that throws once it has the whole message
        _probe.Behavior = static (_, _, _) => throw new InvalidOperationException("The handler failed.");
        await using var host = await _StartAsync(thresholdBytes: 1);

        // when
        await host.EnqueueAsync(_OrderId, AbortToken);
        var row = await host.WaitForRowAsync(static row => row.StatusName == StatusName.Failed, AbortToken);

        // then
        _probe.Attempts(_OrderId).Should().BeGreaterThanOrEqualTo(1);
        row.Content.Should().Contain(MessagingHeaders.ClaimCheck).And.NotContain(_OrderId);
    }

    [Fact]
    public async Task should_refuse_a_publish_that_sets_the_claim_check_header()
    {
        // given
        await using var host = await PipelineHosts.StartAsync(_probe, AbortToken);
        var options = new QueueOptions
        {
            Headers = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [MessagingHeaders.ClaimCheck] = "v1;length=1;sha256=0;location=x",
            },
        };

        // when
        var enqueue = () => host.EnqueueAsync(_OrderId, options, AbortToken);

        // then
        (await enqueue.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should()
            .Contain("reserved");
    }

    [Theory]
    [Guarantee("MSG-CONSUME-11")]
    [InlineData("missing")]
    [InlineData("length")]
    [InlineData("hash")]
    public async Task should_fail_the_message_without_running_the_handler_when_its_claimed_body_is_missing_or_altered(
        string damage
    )
    {
        // given
        _claimCheck.Tamper = damage switch
        {
            "missing" => static _ => null,
            "length" => static body => [.. body, (byte)' '],
            _ => static body => [(byte)(body[0] ^ 0xFF), .. body.AsSpan(1)],
        };
        await using var host = await _StartAsync(thresholdBytes: 1);

        // when
        await host.EnqueueAsync(_OrderId, AbortToken);
        await host.WithinBoundAsync(_probe.WhenExhaustedAsync(1), AbortToken);

        // then: the message ended at once, with no retry spent and no handler run
        var row = (await host.ReceivedRowsAsync(AbortToken)).Should().ContainSingle().Subject;
        row.StatusName.Should().Be(StatusName.Failed);
        (await _FingerprintAsync(host, row)).Should().Be(MessagingFailureFingerprints.ClaimCheckMissing);
        row.Retries.Should().Be(0);
        row.NextRetryAt.Should().BeNull();
        row.Content.Should().NotContain(_OrderId);
        _probe.Attempts(_OrderId).Should().Be(0);
        _probe
            .Exhausted.Should()
            .ContainSingle()
            .Which.Exception.Should()
            .BeOfType<SubscriberExecutionFailedException>()
            .Which.InnerException.Should()
            .BeOfType<MessageClaimCheckException>();
    }

    [Fact]
    [Guarantee("MSG-CONSUME-11")]
    public async Task should_retry_a_claimed_message_whose_body_read_failed()
    {
        // given: the first read times out
        _claimCheck.ReadFault = static read => read == 1 ? new TimeoutException("The blob store timed out.") : null;
        await using var host = await _StartAsync(thresholdBytes: 1);

        // when
        await host.EnqueueAsync(_OrderId, AbortToken);
        await host.RunRetryPickupsUntilAsync(_probe.WhenCompletedAsync(_OrderId, 1), polls: 120, AbortToken);

        // then
        _claimCheck.Reads.Should().BeGreaterThanOrEqualTo(2);
        _probe.Exhausted.Should().BeEmpty();
        await host.WaitForRowAsync(static row => row.StatusName == StatusName.Succeeded, AbortToken);
        (await host.ReceivedRowsAsync(AbortToken)).Should().ContainSingle();
    }

    // A producer that turned the claim check on before this consumer registered one: the consumer cannot read the body
    // yet, so the message waits for a retry instead of ending.
    [Fact]
    [Guarantee("MSG-CONSUME-11")]
    public async Task should_retry_a_claimed_message_when_the_consumer_has_no_claim_check()
    {
        // given
        await using var host = await PipelineHosts.StartAsync(_probe, AbortToken);

        // when
        await _SendClaimedAsync(host, "v1;length=3;sha256=" + new string('a', 64) + ";location=fake/x/1");
        var row = await host.WaitForRowAsync(static row => row.Retries >= 1 || row.NextRetryAt != null, AbortToken);

        // then
        (await _FingerprintAsync(host, row))
            .Should()
            .NotBe(MessagingFailureFingerprints.ClaimCheckMissing);
        _probe.Exhausted.Should().BeEmpty();
        _probe.Attempts(_OrderId).Should().Be(0);
    }

    [Fact]
    [Guarantee("MSG-CONSUME-11")]
    public async Task should_fail_a_claimed_message_whose_reference_is_malformed()
    {
        // given
        await using var host = await PipelineHosts.StartAsync(_probe, AbortToken);

        // when
        await _SendClaimedAsync(host, "v2;location=somewhere");
        await host.WithinBoundAsync(_probe.WhenExhaustedAsync(1), AbortToken);

        // then
        var row = (await host.ReceivedRowsAsync(AbortToken)).Should().ContainSingle().Subject;
        row.StatusName.Should().Be(StatusName.Failed);
        (await _FingerprintAsync(host, row)).Should().Be(MessagingFailureFingerprints.ClaimCheckMissing);
    }

    [Fact]
    [Guarantee("MSG-REG-02")]
    public async Task should_fail_startup_when_a_claimed_route_has_no_claim_check()
    {
        // when
        var start = () =>
            PipelineHosts.StartAsync(
                _probe,
                AbortToken,
                contract: static contract => contract.OnQueue(static queue => _Claim(queue, 1))
            );

        // then
        (await start.Should().ThrowAsync<MessagingConfigurationException>())
            .Which.Message.Should()
            .Contain("UseClaimCheck");
    }

    [Fact]
    [Guarantee("MSG-REG-02")]
    public async Task should_fail_startup_when_a_raw_payload_route_is_claimed()
    {
        // when
        var start = () =>
            PipelineHosts.StartAsync(
                _probe,
                AbortToken,
                configureServices: services => services.AddSingleton<IMessageClaimCheck>(_claimCheck),
                contract: static contract =>
                    contract.OnQueue(static queue =>
                    {
                        queue.RawPayload();
                        _Claim(queue, 1);
                    })
            );

        // then
        (await start.Should().ThrowAsync<MessagingConfigurationException>())
            .Which.Message.Should()
            .Contain(nameof(IQueueContractBuilder<>.RawPayload));
    }

    private Task<SimulationHost> _StartAsync(int thresholdBytes, Action<MessagingSetupBuilder>? configure = null)
    {
        return PipelineHosts.StartAsync(
            _probe,
            AbortToken,
            configure,
            configureServices: services =>
            {
                services.AddSingleton<IMessageClaimCheck>(_claimCheck);
                services.AddSingleton(_wire);
                new MessagingBuilder(services).AddReceiveMiddleware<WireBodyRecorder>();
            },
            contract: contract => contract.OnQueue(queue => _Claim(queue, thresholdBytes))
        );
    }

    private static void _Claim(IQueueContractBuilder<PipelineOrder> queue, int thresholdBytes) =>
        ((IMessageProviderConfigBuilder<PipelineOrder>)queue).SetMessageProviderConfig(
            new TestClaimCheckLane(thresholdBytes)
        );

    // The monitoring list leaves the fingerprint out on this store, so it is read from the row itself.
    private static async Task<string?> _FingerprintAsync(SimulationHost host, MessageView row)
    {
        var stored = await host.Storage.GetMonitoringApi().GetReceivedMessageAsync(row.StorageId, AbortToken);
        return stored?.FailureFingerprint;
    }

    // A foreign or older producer's claimed message, sent straight to the broker.
    private static async Task _SendClaimedAsync(SimulationHost host, string reference)
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [MessagingHeaders.MessageId] = _OrderId,
            [MessagingHeaders.MessageName] = PipelineOrder.Name,
            [MessagingHeaders.ContractVersion] = MessageOptions.InitialContractVersion,
            [MessagingHeaders.ClaimCheck] = reference,
        };

        await using var transport = host.Broker.CreateTransport(MessageLane.Queue);
        var result = await transport.SendAsync(new TransportMessage(headers, "null"u8.ToArray()), AbortToken);
        result.Succeeded.Should().BeTrue();
    }
}

/// <summary>Each delivery's body and claim-check header as the broker delivered them.</summary>
public sealed class WireBodies
{
    private readonly ConcurrentQueue<(string Body, string? ClaimCheck)> _deliveries = new();

    public IReadOnlyList<(string Body, string? ClaimCheck)> Deliveries => [.. _deliveries];

    internal void Record(ReceiveContext context)
    {
        context.Headers.TryGetValue(MessagingHeaders.ClaimCheck, out var claimCheck);
        _deliveries.Enqueue((Encoding.UTF8.GetString(context.Body.Span), claimCheck));
    }
}

/// <summary>Records each delivery before the pipeline reads it.</summary>
public sealed class WireBodyRecorder(WireBodies bodies) : IReceiveMiddleware
{
    public ValueTask InvokeAsync(ReceiveContext context, Func<ValueTask> next)
    {
        bodies.Record(context);
        return next();
    }
}
