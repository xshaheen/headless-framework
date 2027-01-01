// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Processor;
using Headless.Messaging.Retry;
using Headless.MultiTenancy;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Tests.Simulation;

namespace Tests.Consume;

/// <summary>
/// A batch consumer run end to end by the real batch executor, against the simulated broker and store: how each row of a
/// batch settles when the handler returns, fails some rows, fails all of them, or throws; the rows the executor ends
/// before the handler runs; and the retry pickup running a failed row again as a batch of one.
/// </summary>
public sealed class BatchConsumerExecutionTests : TestBase
{
    private static readonly TimeSpan _MaxWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan _RetryDelay = TimeSpan.FromSeconds(5);

    private readonly BatchExecutionProbe _probe = new();

    [Fact]
    public async Task should_hand_the_whole_batch_to_the_handler_once_and_complete_every_row_in_one_write()
    {
        // given
        await using var host = await _StartAsync(maxSize: 5);
        var ids = _Ids(5);

        // when
        await _EnqueueAndRunAsync(host, ids);

        // then
        _probe.Calls.Should().ContainSingle().Which.Ids.Should().Equal(ids);
        var rows = await _RowsAsync(host);
        rows.Should().HaveCount(5).And.OnlyContain(static row => row.StatusName == StatusName.Succeeded);
        host.Storage.CallsFinished(StorageOperation.LeaseReceivesAndReserveAttempts).Should().Be(1);
        host.Storage.CallsFinished(StorageOperation.ChangeReceiveRetryStates).Should().Be(1);
        host.Storage.CallsFinished(StorageOperation.ChangeReceiveRetryState).Should().Be(0);
        host.Storage.CallsFinished(StorageOperation.LeaseReceiveAndReserveAttempt).Should().Be(0);
    }

    [Fact]
    public async Task should_retry_a_thrown_batch_together_then_give_each_row_its_own_delayed_retry()
    {
        // given: two immediate retries before the delayed one
        _probe.Behavior = static (_, _, _) => throw new TimeoutException("dependency timed out");
        await using var host = await _StartAsync(maxSize: 3, tune: consumer =>
            consumer.FailurePolicy(policy => policy.Immediate(2).Delayed(1, _RetryDelay, _RetryDelay))
        );
        var ids = _Ids(3);

        // when
        await _EnqueueAndRunAsync(host, ids);

        // then: every attempt ran the whole batch, nothing ended, and each row waits for its own retry
        _probe.Calls.Should().HaveCount(3).And.OnlyContain(call => call.Ids.SequenceEqual(ids));
        var rows = await _RowsAsync(host);
        rows.Should().HaveCount(3);
        rows.Should().OnlyContain(static row => row.Retries == 1 && row.NextRetryAt != null);
        rows.Should().OnlyContain(static row => row.StatusName != StatusName.Succeeded);
        _probe.Terminal.Should().BeEmpty();

        // then: the circuit heard one failure per attempt, not one per row
        _Circuit(host).ConsecutiveFailures.Should().Be(3);

        // and: the two immediate retries reserved the already-leased rows in bulk instead of one by one
        host.Storage.CallsFinished(StorageOperation.LeaseReceivesAndReserveAttempts).Should().Be(1);
        host.Storage.CallsFinished(StorageOperation.ReserveReceiveAttempts).Should().Be(2);
        host.Storage.CallsFinished(StorageOperation.ReserveReceiveAttempt).Should().Be(0);
    }

    [Fact]
    public async Task should_not_end_rows_on_a_permanent_exception_thrown_for_the_batch_but_end_each_row_run_alone()
    {
        // given: an exception the failure policy treats as permanent, thrown on every attempt, under a budget of two
        // delayed retries so only the classification can end a row after its first retry
        _probe.Behavior = static (batch, _, _) => throw new ArgumentException("bad input", nameof(batch));
        await using var host = await _StartAsync(maxSize: 3, tune: consumer =>
            consumer.FailurePolicy(policy => policy.Delayed(2, _RetryDelay, _RetryDelay))
        );
        var ids = _Ids(3);

        // when: the batch fails once
        await _EnqueueAndRunAsync(host, ids);

        // then: no row ended on it, because the exception named no row
        _probe.Terminal.Should().BeEmpty();
        (await _RowsAsync(host)).Should().OnlyContain(static row => row.Retries == 1 && row.NextRetryAt != null);

        // when: the retry pickup runs each row again
        await host.RunRetryPickupsUntilAsync(_probe.WhenTerminalAsync(3), polls: 20, AbortToken);

        // then: each retry ran one row alone, where the exception ends it, and OnTerminal ran once per row
        _probe.Calls.Skip(1).Should().HaveCount(3).And.OnlyContain(static call => call.Ids.Count == 1);
        _probe.Calls.Skip(1).Select(static call => call.Ids[0]).Should().BeEquivalentTo(ids);
        _probe.Terminal.Should().HaveCount(3).And.OnlyHaveUniqueItems(static info => info.StorageId);
        (await _RowsAsync(host))
            .Should()
            .OnlyContain(static row => row.StatusName == StatusName.Failed && row.Retries == 1);
    }

    [Fact]
    public async Task should_end_only_the_row_the_handler_failed_with_a_permanent_exception()
    {
        // given
        _probe.Behavior = static (batch, _, _) =>
        {
            batch.Fail(batch.Messages[1], new ArgumentException("row 2 is invalid", nameof(batch)));
            return ValueTask.CompletedTask;
        };
        await using var host = await _StartAsync(maxSize: 3);
        var ids = _Ids(3);

        // when
        await _EnqueueAndRunAsync(host, ids);

        // then
        var rows = await _RowsAsync(host);
        _Row(rows, "m-1").StatusName.Should().Be(StatusName.Succeeded);
        _Row(rows, "m-3").StatusName.Should().Be(StatusName.Succeeded);
        var failed = _Row(rows, "m-2");
        failed.StatusName.Should().Be(StatusName.Failed);
        failed.NextRetryAt.Should().BeNull();
        _probe.Terminal.Should().ContainSingle().Which.StorageId.Should().Be(failed.StorageId);
        _probe.Calls.Should().ContainSingle();
    }

    [Fact]
    public async Task should_judge_each_row_by_the_kind_of_the_error_the_handler_failed_it_with()
    {
        // given
        _probe.Outcome = static batch =>
        {
            batch.Fail(batch.Messages[0], Error.Conflict("stock:negative", "The stock cannot be negative."));
            batch.Fail(batch.Messages[1], Error.Unavailable());
            return Result.Success;
        };
        await using var host = await _StartAsync(maxSize: 3);

        // when
        await _EnqueueAndRunAsync(host, _Ids(3));

        // then: the business error ended its row, the one that can pass waits for its retry, and the rest committed
        var rows = await _RowsAsync(host);
        var ended = _Row(rows, "m-1");
        ended.StatusName.Should().Be(StatusName.Failed);
        ended.NextRetryAt.Should().BeNull();
        _Row(rows, "m-2").Should().Match<MessageView>(static row => row.Retries == 1 && row.NextRetryAt != null);
        _Row(rows, "m-3").StatusName.Should().Be(StatusName.Succeeded);
        _probe.Terminal.Should().ContainSingle().Which.StorageId.Should().Be(ended.StorageId);
    }

    [Fact]
    public async Task should_not_end_rows_on_a_business_error_returned_for_the_batch_but_end_each_row_run_alone()
    {
        // given: an error that ends a message, returned on every attempt
        _probe.Outcome = static _ => Error.Conflict("stock:closed", "The stock is closed.");
        await using var host = await _StartAsync(maxSize: 3, tune: consumer =>
            consumer.FailurePolicy(policy => policy.Delayed(2, _RetryDelay, _RetryDelay))
        );
        var ids = _Ids(3);

        // when: the batch fails once
        await _EnqueueAndRunAsync(host, ids);

        // then: no row ended or completed, because the error named no row
        _probe.Terminal.Should().BeEmpty();
        (await _RowsAsync(host)).Should().OnlyContain(static row => row.Retries == 1 && row.NextRetryAt != null);

        // when: the retry pickup runs each row again
        await host.RunRetryPickupsUntilAsync(_probe.WhenTerminalAsync(3), polls: 20, AbortToken);

        // then: each retry ran one row alone, where the error ends it
        _probe.Calls.Skip(1).Should().HaveCount(3).And.OnlyContain(static call => call.Ids.Count == 1);
        (await _RowsAsync(host))
            .Should()
            .OnlyContain(static row => row.StatusName == StatusName.Failed && row.Retries == 1);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task should_count_a_circuit_failure_for_a_batch_that_returns_unavailable_but_not_rate_limited(
        bool rateLimited,
        int expectedFailures
    )
    {
        // given
        Error error = rateLimited ? Error.RateLimited(_RetryDelay) : Error.Unavailable();
        _probe.Outcome = _ => error;
        await using var host = await _StartAsync(maxSize: 3);

        // when
        await _EnqueueAndRunAsync(host, _Ids(3));

        // then
        _Circuit(host).ConsecutiveFailures.Should().Be(expectedFailures);
    }

    [Fact]
    public async Task should_complete_the_rest_and_retry_the_failed_rows_when_the_handler_fails_two_of_ten()
    {
        // given
        string[] failing = ["m-3", "m-7"];
        _probe.Behavior = (batch, _, _) =>
        {
            foreach (var message in batch.Messages.Where(m => failing.Contains(m.Message.Id, StringComparer.Ordinal)))
            {
                batch.Fail(message, new TimeoutException("dependency timed out"));
            }

            return ValueTask.CompletedTask;
        };
        await using var host = await _StartAsync(maxSize: 10);

        // when
        await _EnqueueAndRunAsync(host, _Ids(10));

        // then: one success write for the eight, one failure write for the two
        var rows = await _RowsAsync(host);
        rows.Where(row => !failing.Contains(row.MessageId, StringComparer.Ordinal))
            .Should()
            .HaveCount(8)
            .And.OnlyContain(static row => row.StatusName == StatusName.Succeeded);
        rows.Where(row => failing.Contains(row.MessageId, StringComparer.Ordinal))
            .Should()
            .HaveCount(2)
            .And.OnlyContain(static row => row.Retries == 1 && row.NextRetryAt != null);
        host.Storage.CallsFinished(StorageOperation.ChangeReceiveRetryStates).Should().Be(2);
        _probe.Terminal.Should().BeEmpty();

        // then: a partial failure still counts as the dependency answering
        _Circuit(host).ConsecutiveFailures.Should().Be(0);
    }

    [Fact]
    public async Task should_retry_every_row_and_count_one_circuit_failure_when_the_handler_fails_them_all()
    {
        // given
        _probe.Behavior = static (batch, _, _) =>
        {
            foreach (var message in batch.Messages)
            {
                batch.Fail(message, new TimeoutException("dependency timed out"));
            }

            return ValueTask.CompletedTask;
        };
        await using var host = await _StartAsync(maxSize: 4);

        // when
        await _EnqueueAndRunAsync(host, _Ids(4));

        // then
        var rows = await _RowsAsync(host);
        rows.Should().HaveCount(4).And.OnlyContain(static row => row.Retries == 1 && row.NextRetryAt != null);
        host.Storage.CallsFinished(StorageOperation.ChangeReceiveRetryStates).Should().Be(1);
        _Circuit(host).ConsecutiveFailures.Should().Be(1);
    }

    [Fact]
    public async Task should_batch_the_rows_retry_pickup_recovers_when_no_attempt_ever_ran_them()
    {
        // given: rows stored and never run, as a host's buffer leaves them when it stops or crashes, so only the retry
        // pickup can take them, once their dispatch grace runs out
        await using var host = await _StartAsync(maxSize: 3);
        var descriptor = _Descriptor(host);
        foreach (var id in _Ids(3))
        {
            await _AdmitAsync(host, descriptor, id, new BatchExecutionOrder(id));
        }

        // when
        await host.RunRetryPickupsUntilAsync(_Executor(host).WhenFinishedAsync(1), polls: 60, AbortToken);

        // then: the handler got them together, as one full batch, and every row completed
        _probe.Calls.Should().ContainSingle().Which.Ids.Should().BeEquivalentTo(_Ids(3));
        (await _RowsAsync(host))
            .Should()
            .HaveCount(3)
            .And.OnlyContain(static row => row.StatusName == StatusName.Succeeded && row.Retries == 0);
    }

    [Fact]
    public async Task should_end_an_unreadable_row_on_its_own_and_run_the_rest()
    {
        // given: rows stored before the handover, one whose body no longer reads as the consumer's message type, as after
        // a contract change; the receive path dead-letters such a body on arrival, so the rows are admitted directly
        await using var host = await _StartAsync(maxSize: 3, configure: PipelineHosts.QuietRetryPickup);
        var descriptor = _Descriptor(host);
        List<MediumMessage> rows =
        [
            await _AdmitAsync(host, descriptor, "m-1", new BatchExecutionOrder("m-1")),
            await _AdmitAsync(host, descriptor, "m-2", "{ not json"),
            await _AdmitAsync(host, descriptor, "m-3", new BatchExecutionOrder("m-3")),
        ];

        // when
        await _Executor(host)
            .ExecuteAsync(
                new ClosedConsumeBatch(descriptor, rows, TenantId: null, ConsumeBatchCompletion.Size),
                AbortToken
            );

        // then
        _probe.Calls.Should().ContainSingle().Which.Ids.Should().Equal("m-1", "m-3");
        var stored = await _RowsAsync(host);
        _Row(stored, "m-1").StatusName.Should().Be(StatusName.Succeeded);
        _Row(stored, "m-3").StatusName.Should().Be(StatusName.Succeeded);
        var unreadable = _Row(stored, "m-2");
        unreadable.StatusName.Should().Be(StatusName.Failed);
        unreadable.NextRetryAt.Should().BeNull();
        _probe.Terminal.Should().ContainSingle().Which.StorageId.Should().Be(unreadable.StorageId);
    }

    [Fact]
    public async Task should_end_rows_past_their_delivery_deadline_without_running_them()
    {
        // given: two rows that must be delivered within a second, buffered in a batch that waits two
        await using var host = await _StartAsync(maxSize: 4, configure: PipelineHosts.QuietRetryPickup);
        await _EnqueueAsync(host, "m-1", deliverWithin: TimeSpan.FromSeconds(1));
        await _EnqueueAsync(host, "m-2");
        await _EnqueueAsync(host, "m-3", deliverWithin: TimeSpan.FromSeconds(1));
        await _WhenBufferedAsync(host, 3);

        // when
        host.Advance(_MaxWait);
        await host.WithinBoundAsync(_Executor(host).WhenFinishedAsync(1), AbortToken);

        // then
        _probe.Calls.Should().ContainSingle().Which.Ids.Should().Equal("m-2");
        var rows = await _RowsAsync(host);
        _Row(rows, "m-2").StatusName.Should().Be(StatusName.Succeeded);
        _Row(rows, "m-1").StatusName.Should().Be(StatusName.Failed);
        _Row(rows, "m-3").StatusName.Should().Be(StatusName.Failed);
    }

    [Fact]
    public async Task should_never_call_the_handler_when_every_row_is_past_its_delivery_deadline()
    {
        // given
        await using var host = await _StartAsync(maxSize: 3, configure: PipelineHosts.QuietRetryPickup);
        await _EnqueueAsync(host, "m-1", deliverWithin: TimeSpan.FromSeconds(1));
        await _EnqueueAsync(host, "m-2", deliverWithin: TimeSpan.FromSeconds(1));
        await _WhenBufferedAsync(host, 2);

        // when
        host.Advance(_MaxWait);
        await host.WithinBoundAsync(_Executor(host).WhenFinishedAsync(1), AbortToken);

        // then
        _probe.Calls.Should().BeEmpty();
        (await _RowsAsync(host))
            .Should()
            .HaveCount(2)
            .And.OnlyContain(static row => row.StatusName == StatusName.Failed);
    }

    [Fact]
    public async Task should_run_the_handler_under_the_batch_tenant_with_no_ambient_consume_context()
    {
        // given
        await using var host = await _StartAsync(maxSize: 2, configureServices: static services =>
            new MessagingBuilder(services).AddTenantPropagationServices()
        );
        var currentTenant = host.GetRequiredService<ICurrentTenant>();

        // when
        using (currentTenant.Change("acme"))
        {
            await _EnqueueAsync(host, "m-1");
            await _EnqueueAsync(host, "m-2");
        }

        await host.WithinBoundAsync(_Executor(host).WhenFinishedAsync(1), AbortToken);

        // then
        var call = _probe.Calls.Should().ContainSingle().Subject;
        call.BatchTenant.Should().Be("acme");
        call.AmbientTenant.Should().Be("acme");
        call.HasAmbientConsumeContext.Should().BeFalse();
        (await _RowsAsync(host)).Should().OnlyContain(static row => row.StatusName == StatusName.Succeeded);
    }

    [Fact]
    public async Task should_run_a_tenantless_batch_with_no_tenant_when_the_batcher_runs_under_one()
    {
        // given
        await using var host = await _StartAsync(maxSize: 2, configureServices: static services =>
            new MessagingBuilder(services).AddTenantPropagationServices()
        );
        var descriptor = _Descriptor(host);
        List<MediumMessage> rows = [await _AdmitAsync(host, descriptor, "m-1", new BatchExecutionOrder("m-1"))];
        var currentTenant = host.GetRequiredService<ICurrentTenant>();

        // when
        using (currentTenant.Change("ambient"))
        {
            await _Executor(host)
                .ExecuteAsync(
                    new ClosedConsumeBatch(descriptor, rows, TenantId: null, ConsumeBatchCompletion.Size),
                    AbortToken
                );
        }

        // then
        var call = _probe.Calls.Should().ContainSingle().Subject;
        call.BatchTenant.Should().BeNull();
        call.AmbientTenant.Should().BeNull();
    }

    [Fact]
    public async Task should_cancel_the_handler_and_settle_nothing_when_a_row_lease_is_lost()
    {
        // given: leases the store loses three seconds after granting them, renewed every five
        _probe.Behavior = static (_, _, cancellationToken) =>
            new(new TaskCompletionSource().Task.WaitAsync(cancellationToken));
        await using var host = await _StartAsync(maxSize: 2, configure: static setup =>
        {
            PipelineHosts.QuietRetryPickup(setup);
            setup.Options.RetryPolicy.LeaseRenewalInterval = TimeSpan.FromSeconds(5);
        });
        host.Faults.ExpireLeasesAfter(TimeSpan.FromSeconds(3));
        await _EnqueueAsync(host, "m-1");
        await _EnqueueAsync(host, "m-2");
        await host.WithinBoundAsync(_probe.WhenCalledAsync(1), AbortToken);

        // when: the renewal falls due after the leases were lost
        host.Advance(TimeSpan.FromSeconds(5));
        await host.WithinBoundAsync(_Executor(host).WhenFinishedAsync(1), AbortToken);

        // then: the handler was cancelled, no row was charged or settled, and the rows still held were let go
        _probe.Calls.Should().ContainSingle().Which.Token.IsCancellationRequested.Should().BeTrue();
        host.Storage.LostLeases.Should().NotBeEmpty();
        var rows = await _RowsAsync(host);
        rows.Should().HaveCount(2);
        rows.Should().OnlyContain(static row => row.StatusName != StatusName.Succeeded && row.Retries == 0);
        host.Storage.CallsFinished(StorageOperation.ChangeReceiveRetryStates).Should().Be(0);
        host.Storage.CallsFinished(StorageOperation.ReleaseReceiveLeases).Should().Be(1);
        _probe.Terminal.Should().BeEmpty();
    }

    private Task<SimulationHost> _StartAsync(
        int maxSize,
        Action<ConsumerTuningBuilder>? tune = null,
        Action<MessagingSetupBuilder>? configure = null,
        Action<IServiceCollection>? configureServices = null
    )
    {
        return SimulationHost.StartAsync(
            setup =>
            {
                setup.AddModule<BatchExecutionModule>();
                setup.Options.RetryProcessor.AdaptivePolling = false;
                setup.Options.RetryProcessor.BaseInterval = PipelineHosts.PollInterval;
                setup.Options.RetryPolicy.OnTerminal = _probe.RecordTerminalAsync;
                setup.Tune(BatchExecutionConsumer.Identity, consumer =>
                {
                    consumer
                        .Batch(maxSize, _MaxWait)
                        .FailurePolicy(policy => policy.Delayed(1, _RetryDelay, _RetryDelay));
                    tune?.Invoke(consumer);
                });
                configure?.Invoke(setup);
            },
            services =>
            {
                services.AddSingleton(_probe);

                // The real executor, behind a wrapper that tells the test when each batch finished settling.
                services.AddSingleton<BatchSubscribeExecutor>();
                services.AddSingleton<SettledBatchSignal>();
                services.AddSingleton<IConsumeBatchExecutor>(static sp => sp.GetRequiredService<SettledBatchSignal>());
                services.ConfigureMessaging(messaging =>
                    messaging.Message(BatchExecutionOrder.Topic, MessageLanes.Queue)
                );
                configureServices?.Invoke(services);
            },
            broker: null,
            AbortToken
        );
    }

    private static string[] _Ids(int count) => [.. Enumerable.Range(1, count).Select(static i => $"m-{i}")];

    private static async Task _EnqueueAndRunAsync(SimulationHost host, IReadOnlyList<string> ids)
    {
        foreach (var id in ids)
        {
            await _EnqueueAsync(host, id);
        }

        await host.WithinBoundAsync(_Executor(host).WhenFinishedAsync(1), AbortToken);
    }

    private static async Task _EnqueueAsync(SimulationHost host, string id, TimeSpan? deliverWithin = null)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<IQueue>()
            .EnqueueAsync(
                BatchExecutionOrder.Topic,
                new BatchExecutionOrder(id),
                new QueueOptions { MessageId = id, DeliverWithin = deliverWithin },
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

    private static async Task<MediumMessage> _AdmitAsync(
        SimulationHost host,
        ConsumerExecutorDescriptor descriptor,
        string id,
        object body
    )
    {
        var origin = new Message(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = id,
                [Headers.MessageName] = descriptor.MessageName,
                [Headers.ConsumerIdentity] = descriptor.ConsumerIdentity,
            },
            body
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
        return admitted.Message;
    }

    // A delivery's callback returns only once its message is buffered, so once the store admitted every message and no
    // callback runs, every one of them is in the batcher.
    private static async Task _WhenBufferedAsync(SimulationHost host, int count)
    {
        await host.WaitForCallsAsync(StorageOperation.AdmitReceivedMessages, count, AbortToken);
        await host.WithinBoundAsync(host.Broker.WhenQuiescentAsync(AbortToken), AbortToken);
    }

    private static SettledBatchSignal _Executor(SimulationHost host) => host.GetRequiredService<SettledBatchSignal>();

    private static CircuitBreakerSnapshot _Circuit(SimulationHost host) =>
        host.GetRequiredService<ICircuitBreakerMonitor>()
            .GetSnapshot(MessageLane.Queue, BatchExecutionConsumer.Identity)
        ?? throw new InvalidOperationException($"{BatchExecutionConsumer.Identity} has no circuit.");

    private static MessageView _Row(IReadOnlyList<MessageView> rows, string id) =>
        rows.Single(row => string.Equals(row.MessageId, id, StringComparison.Ordinal));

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

/// <summary>A queue message the batch execution tests publish; <see cref="Id"/> names it in the probe's records.</summary>
public sealed record BatchExecutionOrder(string Id)
{
    public const string Name = "tests.batch.execution-order";

    public static readonly SignalTopic<BatchExecutionOrder> Topic = new(Name);
}

/// <summary>The batch consumer under test; its dispatch hands every batch to the test's probe.</summary>
public sealed class BatchExecutionConsumer(BatchExecutionProbe probe, IServiceProvider services)
    : IConsumeBatch<BatchExecutionOrder>
{
    public const string Identity = "tests.batch.execution";

    public async ValueTask<Result> ConsumeAsync(
        ConsumeBatchContext<BatchExecutionOrder> context,
        CancellationToken cancellationToken
    )
    {
        await probe.HandleAsync(context, services, cancellationToken);

        return probe.Outcome(context);
    }
}

public sealed class BatchExecutionModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog)
    {
        catalog.AddTopic(BatchExecutionOrder.Topic);

        catalog.AddQueueBatchConsumer<BatchExecutionConsumer, BatchExecutionOrder>(
            BatchExecutionConsumer.Identity,
            static (services, context, cancellationToken) =>
                ActivatorUtilities
                    .CreateInstance<BatchExecutionConsumer>(services)
                    .ConsumeAsync((ConsumeBatchContext<BatchExecutionOrder>)context, cancellationToken)
        );
    }
}

/// <summary>One call of the batch handler, as the handler saw it.</summary>
public sealed record BatchExecutionCall(
    IReadOnlyList<string> Ids,
    string? BatchTenant,
    string? AmbientTenant,
    bool HasAmbientConsumeContext,
    CancellationToken Token
);

/// <summary>
/// What a batch execution test observes: each handler call and each <c>OnTerminal</c> call, each awaitable so a test
/// waits on the effect instead of on time.
/// </summary>
public sealed class BatchExecutionProbe
{
    private readonly ConcurrentQueue<BatchExecutionCall> _calls = new();
    private readonly ConcurrentQueue<TerminalMessageInfo> _terminal = new();
    private readonly Lock _gate = new();
    private readonly List<(Func<bool> Reached, TaskCompletionSource Signal)> _waiters = [];

    /// <summary>What the handler does on each call, given the call's number from one; it succeeds when the test sets nothing.</summary>
    public Func<ConsumeBatchContext<BatchExecutionOrder>, int, CancellationToken, ValueTask> Behavior { get; set; } =
        static (_, _, _) => ValueTask.CompletedTask;

    /// <summary>What the handler answers once <see cref="Behavior"/> returned.</summary>
    public Func<ConsumeBatchContext<BatchExecutionOrder>, Result> Outcome { get; set; } = static _ => Result.Success;

    /// <summary>Gets every handler call, oldest first.</summary>
    public IReadOnlyList<BatchExecutionCall> Calls => [.. _calls];

    /// <summary>Gets every <c>OnTerminal</c> call, oldest first.</summary>
    public IReadOnlyList<TerminalMessageInfo> Terminal => [.. _terminal];

    /// <summary>Completes once the handler has been called <paramref name="count"/> times.</summary>
    public Task WhenCalledAsync(int count) => _When(() => _calls.Count >= count);

    /// <summary>Completes once <c>OnTerminal</c> has been called <paramref name="count"/> times.</summary>
    public Task WhenTerminalAsync(int count) => _When(() => _terminal.Count >= count);

    internal ValueTask HandleAsync(
        ConsumeBatchContext<BatchExecutionOrder> batch,
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        _calls.Enqueue(
            new BatchExecutionCall(
                [.. batch.Messages.Select(static message => message.Message.Id)],
                batch.TenantId,
                services.GetService<ICurrentTenant>()?.Id,
                services.GetRequiredService<IConsumeContextAccessor>().Current is not null,
                cancellationToken
            )
        );
        var number = _calls.Count;
        _Notify();

        return Behavior(batch, number, cancellationToken);
    }

    internal Task RecordTerminalAsync(TerminalMessageInfo info, CancellationToken _)
    {
        _terminal.Enqueue(info);
        _Notify();
        return Task.CompletedTask;
    }

    private Task _When(Func<bool> reached)
    {
        lock (_gate)
        {
            if (reached())
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((reached, signal));
            return signal.Task;
        }
    }

    private void _Notify()
    {
        lock (_gate)
        {
            for (var i = _waiters.Count - 1; i >= 0; i--)
            {
                if (_waiters[i].Reached())
                {
                    _waiters[i].Signal.TrySetResult();
                    _waiters.RemoveAt(i);
                }
            }
        }
    }
}
