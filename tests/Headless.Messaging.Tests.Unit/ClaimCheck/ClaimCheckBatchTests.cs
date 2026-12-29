// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Processor;
using Headless.Messaging.Transport;
using Headless.Reliability;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tests.Consume;
using Tests.Guarantees;
using Tests.Simulation;

namespace Tests.ClaimCheck;

/// <summary>
/// A batch consumer on a route that opts into the claim check, run by the real batch executor against the simulated
/// broker and store: each claimed row reaches the handler whole, and a row whose body cannot be read settles on its own
/// without holding back the rest of the batch.
/// </summary>
public sealed class ClaimCheckBatchTests : TestBase
{
    private static readonly TimeSpan _MaxWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan _RetryDelay = TimeSpan.FromSeconds(5);

    private readonly FakeMessageClaimCheck _claimCheck = new();
    private readonly BatchExecutionProbe _probe = new();

    [Fact]
    [Guarantee("MSG-PUB-12")]
    public async Task should_hand_the_handler_every_claimed_row_whole()
    {
        // given
        await using var host = await _StartAsync(maxSize: 3);

        // when
        await _EnqueueAndRunAsync(host, "m-1", "m-2", "m-3");

        // then
        _claimCheck.Stores.Should().HaveCount(3);
        _probe.Calls.Should().ContainSingle().Which.Ids.Should().Equal("m-1", "m-2", "m-3");
        (await _RowsAsync(host))
            .Should()
            .HaveCount(3)
            .And.OnlyContain(static row => row.StatusName == StatusName.Succeeded);
    }

    [Fact]
    [Guarantee("MSG-CONSUME-11")]
    public async Task should_end_only_the_row_whose_claimed_body_is_missing()
    {
        // given: the second body never reaches the store
        var stores = 0;
        _claimCheck.Tamper = body => Interlocked.Increment(ref stores) == 2 ? null : body;
        await using var host = await _StartAsync(maxSize: 3);

        // when
        await _EnqueueAndRunAsync(host, "m-1", "m-2", "m-3");

        // then: the handler ran once on the other two, and the damaged row ended without a retry
        _probe.Calls.Should().ContainSingle().Which.Ids.Should().Equal("m-1", "m-3");
        var rows = await _RowsAsync(host);
        var failed = rows.Single(static row => string.Equals(row.MessageId, "m-2", StringComparison.Ordinal));
        failed.StatusName.Should().Be(StatusName.Failed);
        var stored = await host.Storage.GetMonitoringApi().GetReceivedMessageAsync(failed.StorageId, AbortToken);
        stored!.FailureFingerprint.Should().Be(MessagingFailureFingerprints.ClaimCheckMissing);
        failed.Retries.Should().Be(0);
        rows.Where(static row => !string.Equals(row.MessageId, "m-2", StringComparison.Ordinal))
            .Should()
            .OnlyContain(static row => row.StatusName == StatusName.Succeeded);
        _probe.Terminal.Should().ContainSingle().Which.StorageId.Should().Be(failed.StorageId);
    }

    [Fact]
    [Guarantee("MSG-CONSUME-11")]
    public async Task should_retry_only_the_row_whose_claimed_body_read_failed()
    {
        // given: the second read times out
        _claimCheck.ReadFault = static read => read == 2 ? new TimeoutException("The blob store timed out.") : null;
        await using var host = await _StartAsync(maxSize: 3);

        // when
        await _EnqueueAndRunAsync(host, "m-1", "m-2", "m-3");

        // then: the other two ran, and the failed read waits for its own retry
        _probe.Calls.Should().ContainSingle().Which.Ids.Should().HaveCount(2);
        var waiting = (await _RowsAsync(host)).Should().ContainSingle(static row => row.Retries == 1).Subject;
        waiting.NextRetryAt.Should().NotBeNull();
        _probe.Terminal.Should().BeEmpty();

        // when: the retry pickup runs it again
        await host.RunRetryPickupsUntilAsync(_probe.WhenCalledAsync(2), polls: 20, AbortToken);
        await host.WithinBoundAsync(host.GetRequiredService<SettledBatchSignal>().WhenFinishedAsync(2), AbortToken);

        // then
        _probe.Calls[1].Ids.Should().Equal(waiting.MessageId);
        (await _RowsAsync(host)).Should().OnlyContain(static row => row.StatusName == StatusName.Succeeded);
    }

    [Fact]
    public async Task should_release_every_row_uncharged_when_the_host_stops_during_a_claimed_read()
    {
        // given: the host starts stopping while the second body is read
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        _claimCheck.ReadFault = read =>
        {
            if (read != 2)
            {
                return null;
            }

            stopping.Cancel();
            return new OperationCanceledException(stopping.Token);
        };
        await using var host = await _StartAsync(maxSize: 3);
        var rows = await _AdmitClaimedAsync(host, 3);
        var descriptor = _Descriptor(host);

        // when
        await host.GetRequiredService<BatchSubscribeExecutor>()
            .ExecuteAsync(
                new ClosedConsumeBatch(descriptor, rows, TenantId: null, ConsumeBatchCompletion.Size),
                stopping.Token
            );

        // then: a shutdown is no failure, so nothing ran, nothing was charged, and every lease was let go
        _probe.Calls.Should().BeEmpty();
        _probe.Terminal.Should().BeEmpty();
        (await _RowsAsync(host))
            .Should()
            .HaveCount(3)
            .And.OnlyContain(static row => row.Retries == 0 && row.LockedUntil == null);
    }

    [Fact]
    [Guarantee("MSG-CONSUME-11")]
    public async Task should_retry_a_failed_claimed_read_inline_in_the_same_dispatch()
    {
        // given: the second read times out, and the consumer has one inline retry
        _claimCheck.ReadFault = static read => read == 2 ? new TimeoutException("The blob store timed out.") : null;
        await using var host = await _StartAsync(maxSize: 3, configurePolicy: static policy =>
            policy.Immediate(1).Delayed(1, _RetryDelay, _RetryDelay)
        );

        // when: one batch dispatch runs without any retry pickup
        await _EnqueueAndRunAsync(host, "m-1", "m-2", "m-3");

        // then: the other two ran first and the failed read retried inline inside the same dispatch
        _probe.Calls.Should().HaveCount(2);
        _probe.Calls[0].Ids.Should().HaveCount(2);
        _probe.Calls[1].Ids.Should().ContainSingle();
        _probe.Calls.SelectMany(static call => call.Ids).Should().BeEquivalentTo(["m-1", "m-2", "m-3"]);
        _probe.Terminal.Should().BeEmpty();
        (await _RowsAsync(host))
            .Should()
            .HaveCount(3)
            .And.OnlyContain(static row => row.StatusName == StatusName.Succeeded);
    }

    [Fact]
    [Guarantee("MSG-CONSUME-11")]
    public async Task should_retry_a_claimed_batch_row_when_the_host_has_no_claim_check()
    {
        // given: a batch host that registered no claim check receives a claimed row
        await using var host = await _StartAsync(maxSize: 1, registerClaimCheck: false);
        var rows = await _AdmitClaimedAsync(host, 1);
        var descriptor = _Descriptor(host);

        // when
        await host.GetRequiredService<BatchSubscribeExecutor>()
            .ExecuteAsync(
                new ClosedConsumeBatch(descriptor, rows, TenantId: null, ConsumeBatchCompletion.Size),
                AbortToken
            );

        // then: the row waits for a retry instead of ending exhausted or running the handler
        _probe.Calls.Should().BeEmpty();
        _probe.Terminal.Should().BeEmpty();
        var row = (await _RowsAsync(host)).Should().ContainSingle().Subject;
        row.Retries.Should().Be(1);
        row.NextRetryAt.Should().NotBeNull();
        var stored = await host.Storage.GetMonitoringApi().GetReceivedMessageAsync(row.StorageId, AbortToken);
        stored!.FailureFingerprint.Should().NotBe(MessagingFailureFingerprints.ClaimCheckMissing);
    }

    [Fact]
    public async Task should_release_every_row_uncharged_when_a_claimed_read_is_cancelled_after_an_earlier_row_failed()
    {
        // given: the first read fails transiently, then the host starts stopping during the second read
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        _claimCheck.ReadFault = read =>
        {
            if (read == 1)
            {
                return new TimeoutException("The blob store timed out.");
            }

            if (read == 2)
            {
                stopping.Cancel();
                return new OperationCanceledException(stopping.Token);
            }

            return null;
        };
        await using var host = await _StartAsync(maxSize: 3);
        var rows = await _AdmitClaimedAsync(host, 3);
        var descriptor = _Descriptor(host);

        // when
        await host.GetRequiredService<BatchSubscribeExecutor>()
            .ExecuteAsync(
                new ClosedConsumeBatch(descriptor, rows, TenantId: null, ConsumeBatchCompletion.Size),
                stopping.Token
            );

        // then: the planned failure from the first row was never written, its in-memory counter was restored,
        // and every row's lease was released uncharged
        _probe.Calls.Should().BeEmpty();
        _probe.Terminal.Should().BeEmpty();
        rows.Should().OnlyContain(static row => row.Retries == 0);
        (await _RowsAsync(host))
            .Should()
            .HaveCount(3)
            .And.OnlyContain(static row =>
                row.Retries == 0 && row.StatusName != StatusName.Failed && row.LockedUntil == null
            );
    }

    [Fact]
    public async Task should_renew_deferred_inline_retry_leases_while_other_batch_members_run()
    {
        // given: row 2 fails claim-check resolution transiently with an inline retry while rows 1 and 3 run longer
        // than DispatchTimeout
        var dispatchTimeout = TimeSpan.FromSeconds(40);
        _claimCheck.ReadFault = static read => read == 2 ? new TimeoutException("The blob store timed out.") : null;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _probe.Behavior = async (_, callNumber, cancellationToken) =>
        {
            if (callNumber == 1)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
            }
        };
        await using var host = await _StartAsync(
            maxSize: 3,
            configurePolicy: static policy => policy.Immediate(1).Delayed(1, _RetryDelay, _RetryDelay),
            dispatchTimeout: dispatchTimeout
        );
        var rows = await _AdmitClaimedAsync(host, 3);
        var descriptor = _Descriptor(host);
        var executor = host.GetRequiredService<BatchSubscribeExecutor>();

        var policy = host.GetRequiredService<IOptions<MessagingOptions>>().Value.RetryPolicy;
        var renewalInterval = policy.ResolveLeaseRenewalInterval();
        var quarterGrace = TimeSpan.FromTicks(Math.Max(1, policy.InitialDispatchGrace.Ticks / 4));
        var waitingTick = quarterGrace < renewalInterval ? quarterGrace : renewalInterval;

        // when: the batch runs and simulated time passes DispatchTimeout while the handler holds rows 1 and 3
        var waitMark = host.Clock.WaitMark;
        var executing = executor
            .ExecuteAsync(
                new ClosedConsumeBatch(descriptor, rows, TenantId: null, ConsumeBatchCompletion.Size),
                AbortToken
            )
            .AsTask();
        await host.WithinBoundAsync(entered.Task, AbortToken);
        await host.WhenWaitArmedAsync(waitMark, due => due == waitingTick, AbortToken);

        // Step one WaitingRows tick at a time and wait for the loop to re-arm after each pass so renewals land
        // deterministically before the next retry pickup under CPU load.
        var until = host.Clock.GetUtcNow() + dispatchTimeout + TimeSpan.FromSeconds(10);
        while (host.Clock.GetUtcNow() < until)
        {
            var nextMark = host.Clock.WaitMark;
            await host.RunForAsync(waitingTick, AbortToken);
            await host.WhenWaitArmedAsync(nextMark, due => due == waitingTick, AbortToken);
        }

        // then: row 2's lease was renewed and stays active past the original DispatchTimeout
        var duringHandler = await _RowsAsync(host);
        var deferred = duringHandler.Single(static row =>
            string.Equals(row.MessageId, "m-2", StringComparison.Ordinal)
        );
        deferred.LockedUntil.Should().NotBeNull();
        deferred
            .LockedUntil!.Value.Should()
            .BeAfter(
                host.Clock.GetUtcNow(),
                "a deferred inline-retry row must stay leased while the rest of the batch runs"
            );

        // and: once the handler returns, row 2 retries inline in the same dispatch and succeeds
        release.TrySetResult();
        await host.WithinBoundAsync(executing, AbortToken);

        _probe.Calls.Should().HaveCount(2);
        _probe.Calls[0].Ids.Should().Equal("m-1", "m-3");
        _probe.Calls[1].Ids.Should().Equal("m-2");
        (await _RowsAsync(host))
            .Should()
            .HaveCount(3)
            .And.OnlyContain(static row => row.StatusName == StatusName.Succeeded);
    }

    [Fact]
    public async Task should_abandon_deferred_inline_retry_leases_when_host_stops_during_batch_attempt()
    {
        // given: row 2 fails claim-check resolution transiently with an inline retry while rows 1 and 3 are in-flight
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        _claimCheck.ReadFault = static read => read == 2 ? new TimeoutException("The blob store timed out.") : null;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _probe.Behavior = async (_, _, cancellationToken) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        };
        await using var host = await _StartAsync(maxSize: 3, configurePolicy: static policy =>
            policy.Immediate(1).Delayed(1, _RetryDelay, _RetryDelay)
        );
        var rows = await _AdmitClaimedAsync(host, 3);
        var descriptor = _Descriptor(host);
        var executor = host.GetRequiredService<BatchSubscribeExecutor>();

        // when: the host stops while the handler runs rows 1 and 3
        var executing = executor
            .ExecuteAsync(
                new ClosedConsumeBatch(descriptor, rows, TenantId: null, ConsumeBatchCompletion.Size),
                stopping.Token
            )
            .AsTask();
        await host.WithinBoundAsync(entered.Task, AbortToken);
        await stopping.CancelAsync();
        await host.WithinBoundAsync(executing, AbortToken);

        // then: both the running rows and the deferred inline-retry row had their leases released
        (await _RowsAsync(host)).Should().HaveCount(3).And.OnlyContain(static row => row.LockedUntil == null);
    }

    private Task<SimulationHost> _StartAsync(
        int maxSize,
        Action<FailurePolicyBuilder>? configurePolicy = null,
        bool registerClaimCheck = true,
        TimeSpan? dispatchTimeout = null
    )
    {
        return SimulationHost.StartAsync(
            setup =>
            {
                setup.AddModule<BatchExecutionModule>();
                setup.Options.RetryProcessor.AdaptivePolling = false;
                setup.Options.RetryProcessor.BaseInterval = PipelineHosts.PollInterval;
                setup.Options.RetryPolicy.OnTerminal = _probe.RecordTerminalAsync;
                if (dispatchTimeout is { } timeout)
                {
                    setup.Options.RetryPolicy.DispatchTimeout = timeout;
                }
                setup.Tune(BatchExecutionConsumer.Identity, consumer =>
                    consumer
                        .Batch(maxSize, _MaxWait)
                        .FailurePolicy(
                            configurePolicy ?? (static policy => policy.Delayed(1, _RetryDelay, _RetryDelay))
                        )
                );
            },
            services =>
            {
                services.AddSingleton(_probe);
                services.AddSingleton<BatchSubscribeExecutor>();
                services.AddSingleton<SettledBatchSignal>();
                services.AddSingleton<IConsumeBatchExecutor>(static sp => sp.GetRequiredService<SettledBatchSignal>());
                if (registerClaimCheck)
                {
                    services.AddSingleton<IMessageClaimCheck>(_claimCheck);
                    services.ConfigureMessaging(messaging =>
                        messaging
                            .Message(BatchExecutionOrder.Topic, MessageLanes.Queue)
                            .OnQueue(static queue =>
                                ((IMessageProviderConfigBuilder<BatchExecutionOrder>)queue).SetMessageProviderConfig(
                                    new TestClaimCheckLane(1)
                                )
                            )
                    );
                }
                else
                {
                    services.ConfigureMessaging(messaging =>
                        messaging.Message(BatchExecutionOrder.Topic, MessageLanes.Queue)
                    );
                }
            },
            broker: null,
            AbortToken
        );
    }

    private static ConsumerExecutorDescriptor _Descriptor(SimulationHost host) =>
        host.GetRequiredService<MethodMatcherCache>()
            .GetCandidatesBySubscriptionName()
            .Values.SelectMany(static descriptors => descriptors)
            .Single(static descriptor =>
                string.Equals(descriptor.ConsumerIdentity, BatchExecutionConsumer.Identity, StringComparison.Ordinal)
            );

    // Rows stored straight in the inbox with their bodies claimed, so the test hands them to the executor itself.
    private async Task<List<MediumMessage>> _AdmitClaimedAsync(SimulationHost host, int count)
    {
        var descriptor = _Descriptor(host);
        var serializer = host.GetRequiredService<IMessageSerializer>();
        var rows = new List<MediumMessage>(count);
        for (var i = 1; i <= count; i++)
        {
            var id = $"m-{i}";
            var message = new Message(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [Headers.MessageId] = id,
                    [Headers.MessageName] = descriptor.MessageName,
                    [Headers.ConsumerIdentity] = descriptor.ConsumerIdentity,
                },
                new BatchExecutionOrder(id)
            );
            var transport = await serializer.SerializeToTransportMessageAsync(message, AbortToken);
            var (origin, _) = await ClaimCheckEnvelope.ClaimAsync(
                _claimCheck,
                thresholdBytes: 1,
                message,
                descriptor.MessageName,
                descriptor.Lane,
                notBefore: null,
                transport,
                AbortToken
            );
            var admitted = await host.Storage.AdmitReceivedMessageAsync(
                descriptor.MessageName,
                descriptor.ConsumerIdentity!,
                descriptor.MessageContractVersion!,
                new MediumMessage
                {
                    StorageId = Guid.Empty,
                    Origin = origin,
                    Content = string.Empty,
                    Lane = descriptor.Lane,
                },
                cancellationToken: AbortToken
            );

            admitted.Disposition.Should().Be(InboxAdmissionDisposition.Winner);
            rows.Add(admitted.Message);
        }

        return rows;
    }

    private static async Task _EnqueueAndRunAsync(SimulationHost host, params string[] ids)
    {
        foreach (var id in ids)
        {
            await using var scope = host.Services.CreateAsyncScope();
            await scope
                .ServiceProvider.GetRequiredService<IQueue>()
                .EnqueueAsync(
                    BatchExecutionOrder.Topic,
                    new BatchExecutionOrder(id),
                    new QueueOptions { MessageId = id },
                    AbortToken
                );
        }

        await host.WithinBoundAsync(host.GetRequiredService<SettledBatchSignal>().WhenFinishedAsync(1), AbortToken);
    }

    private static async Task<IReadOnlyList<MessageView>> _RowsAsync(SimulationHost host)
    {
        var page = await host
            .Storage.GetMonitoringApi()
            .GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = MessageType.Subscribe,
                    Name = BatchExecutionOrder.Name,
                    CurrentPage = 0,
                    PageSize = 100,
                },
                AbortToken
            );

        return page.Items;
    }
}
