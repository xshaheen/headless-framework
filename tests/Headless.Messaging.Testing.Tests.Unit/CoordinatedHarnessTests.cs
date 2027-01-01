// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Messaging.Testing;
using Headless.Primitives;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

// ─── Message types ────────────────────────────────────────────────────────────

public sealed record CoordinatedOrderPlaced(string Id)
{
    public static readonly CommittedTopic<CoordinatedOrderPlaced> Topic = new("coordinated-order-placed");
}

public sealed class CoordinatedOrderPlacedConsumer : IConsume<CoordinatedOrderPlaced>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<CoordinatedOrderPlaced> context,
        CancellationToken cancellationToken
    )
    {
        return ValueTask.FromResult(Result.Success);
    }
}

public sealed record StandaloneOrderPlaced(string Id)
{
    public static readonly CommittedTopic<StandaloneOrderPlaced> Topic = new("standalone-order-placed");
}

public sealed class StandaloneOrderPlacedConsumer : IConsume<StandaloneOrderPlaced>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<StandaloneOrderPlaced> context,
        CancellationToken cancellationToken
    )
    {
        return ValueTask.FromResult(Result.Success);
    }
}

// ─── Tests ────────────────────────────────────────────────────────────────────

/// <summary>
/// <see cref="MessagingTestHarness.RunInUnitOfWorkAsync(Func{IServiceProvider, IUnitOfWork, Task})"/> opens a
/// service scope with a resource-less unit of work active and hands that unit to the delegate, so a test can
/// exercise a transaction-coordinated publish through <c>unit.Outbox</c>: a completion stores and dispatches the
/// captured rows and a rollback discards them. The same publish through <see cref="IBus"/> is autonomous and
/// survives the rollback, which is what these cases fail on. Coordination is independent of the consumer inbox
/// tier, so a coordinated publish sits beside a durable consumer even on in-memory storage's ProcessLocal inbox.
/// </summary>
public sealed class CoordinatedHarnessTests : TestBase
{
    private static Task<MessagingTestHarness> _CreatePublishOnlyHarnessAsync()
    {
        return MessagingTestHarness.CreateAsync(services =>
        {
            services.AddHeadlessMessaging(setup =>
            {
                setup.UseInMemory();
                setup.UseInMemoryStorage();
            });
            services.ConfigureMessaging(messaging => messaging.Message(CoordinatedOrderPlaced.Topic, MessageLanes.Bus));
        });
    }

    private static Task<MessagingTestHarness> _CreateConsumerHarnessAsync()
    {
        return MessagingTestHarness.CreateAsync(services =>
        {
            services.AddHeadlessMessaging(setup =>
            {
                setup.UseInMemory();
                setup.UseInMemoryStorage();
                setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
                services.ConfigureMessaging(messaging =>
                {
                    messaging.Message(StandaloneOrderPlaced.Topic, MessageLanes.Bus);
                    messaging.AddModule<StandaloneOrderPlacedModule>();
                });
            });
        });
    }

    [Fact]
    public async Task should_record_coordinated_message_when_scope_commits()
    {
        await using var harness = await _CreatePublishOnlyHarnessAsync();

        await harness.RunInUnitOfWorkAsync(
            (_, unit) =>
                unit.Outbox.PublishAsync(CoordinatedOrderPlaced.Topic, new CoordinatedOrderPlaced("C1"), AbortToken)
        );

        var published = await harness.WaitForPublishedAsync<CoordinatedOrderPlaced>(
            TimeSpan.FromSeconds(5),
            AbortToken
        );

        published.Message.Should().BeOfType<CoordinatedOrderPlaced>().Which.Id.Should().Be("C1");
        published.RequestedDeliveryMode.Should().Be(DeliveryMode.Durable);
        published.ResolvedDeliveryMode.Should().Be(DeliveryMode.Durable);
        published.IsEnlisted.Should().BeTrue();
        harness.Published.Should().ContainSingle();
    }

    [Fact]
    public async Task should_roll_back_and_return_the_error_when_the_action_returns_a_failed_result()
    {
        await using var harness = await _CreatePublishOnlyHarnessAsync();
        Error refused = new ConflictError("test:refused", "The action refused.");
        UnitOfWorkFailure? failure = null;

        var result = await harness.RunInUnitOfWorkAsync<Result>(
            async (_, unit) =>
            {
                unit.OnFailed(f =>
                {
                    failure = f;
                    return ValueTask.CompletedTask;
                });
                await unit.Outbox.PublishAsync(
                    CoordinatedOrderPlaced.Topic,
                    new CoordinatedOrderPlaced("refused"),
                    AbortToken
                );

                return refused;
            }
        );

        result.TryGetError(out var error).Should().BeTrue();
        error.Should().BeSameAs(refused);
        failure!.Reason.Should().Be(UnitOfWorkFailureReason.RolledBack);
        harness.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task should_record_nothing_when_scope_rolls_back()
    {
        await using var harness = await _CreatePublishOnlyHarnessAsync();

        var act = () =>
            harness.RunInUnitOfWorkAsync(
                async (_, unit) =>
                {
                    await unit.Outbox.PublishAsync(
                        CoordinatedOrderPlaced.Topic,
                        new CoordinatedOrderPlaced("C2"),
                        AbortToken
                    );
                    throw new InvalidOperationException("boom");
                }
            );

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("boom");

        // A later completed publish flows through the same single-threaded sender: had the rolled-back row been
        // handed to the dispatcher it would have been recorded before this one.
        await harness.RunInUnitOfWorkAsync(
            (_, unit) =>
                unit.Outbox.PublishAsync(CoordinatedOrderPlaced.Topic, new CoordinatedOrderPlaced("C3"), AbortToken)
        );
        await harness.WaitForPublishedAsync<CoordinatedOrderPlaced>(
            m => string.Equals(m.Id, "C3", StringComparison.Ordinal),
            TimeSpan.FromSeconds(5),
            AbortToken
        );

        harness
            .Published.Should()
            .ContainSingle()
            .Which.Message.Should()
            .BeOfType<CoordinatedOrderPlaced>()
            .Which.Id.Should()
            .Be("C3");

        var monitoring = harness.ServiceProvider.GetRequiredService<IDataStorage>().GetMonitoringApi();
        var page = await monitoring.GetMessagesAsync(
            new MessageQuery
            {
                MessageType = MessageType.Publish,
                CurrentPage = 0,
                PageSize = 10,
            },
            AbortToken
        );
        page.Items.Should().ContainSingle();
    }

    [Fact]
    public async Task should_return_delegate_result_after_commit()
    {
        await using var harness = await _CreatePublishOnlyHarnessAsync();

        var result = await harness.RunInUnitOfWorkAsync(
            async (_, unit) =>
            {
                await unit.Outbox.PublishAsync(
                    CoordinatedOrderPlaced.Topic,
                    new CoordinatedOrderPlaced("C4"),
                    AbortToken
                );
                return 42;
            }
        );

        result.Should().Be(42);
        await harness.WaitForPublishedAsync<CoordinatedOrderPlaced>(TimeSpan.FromSeconds(5), AbortToken);
    }

    [Fact]
    public async Task should_record_uncoordinated_publish_outside_scope()
    {
        await using var harness = await _CreatePublishOnlyHarnessAsync();

        // harness.Publisher carries no unit of work, so the same publish is recorded as standalone — the
        // counterpart to the coordinated recording above, and distinct from a row that recorded no answer.
        await harness.Publisher.PublishAsync(
            SignalTopic.FromRuntimeName<CoordinatedOrderPlaced>(CoordinatedOrderPlaced.Topic.Name),
            new CoordinatedOrderPlaced("C5"),
            cancellationToken: AbortToken
        );

        var published = await harness.WaitForPublishedAsync<CoordinatedOrderPlaced>(
            TimeSpan.FromSeconds(5),
            AbortToken
        );

        published.IsEnlisted.Should().BeFalse();
    }

    [Fact]
    public async Task should_allow_coordinated_publish_beside_consumers_on_process_local_inbox()
    {
        // Transaction coordination is independent of the consumer inbox guarantee: the registration boots fine next to
        // a durable consumer even though in-memory storage only offers the ProcessLocal inbox guarantee, and the
        // message consumes normally once published inside a unit of work.
        await using var harness = await MessagingTestHarness.CreateAsync(
            services =>
            {
                services.AddHeadlessMessaging(setup =>
                {
                    setup.UseInMemory();
                    setup.UseInMemoryStorage();
                    setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
                    services.ConfigureMessaging(messaging =>
                    {
                        messaging.Message(CoordinatedOrderPlaced.Topic, MessageLanes.Bus);
                        messaging.AddModule<CoordinatedOrderPlacedModule>();
                    });
                });
            },
            AbortToken
        );

        await harness.RunInUnitOfWorkAsync(
            (_, unit) =>
                unit.Outbox.PublishAsync(CoordinatedOrderPlaced.Topic, new CoordinatedOrderPlaced("C6"), AbortToken)
        );

        var consumed = await harness.WaitForConsumedAsync<CoordinatedOrderPlaced>(TimeSpan.FromSeconds(5), AbortToken);
        consumed.Message.Should().BeOfType<CoordinatedOrderPlaced>().Which.Id.Should().Be("C6");
    }

    [Fact]
    public async Task should_enlist_default_publish_in_scope_and_consume_after_commit()
    {
        await using var harness = await _CreateConsumerHarnessAsync();

        // An enlisted publish inside an active unit of work is captured on it, so a rollback discards it.
        var act = () =>
            harness.RunInUnitOfWorkAsync(
                async (_, unit) =>
                {
                    await unit.Outbox.PublishAsync(
                        StandaloneOrderPlaced.Topic,
                        new StandaloneOrderPlaced("S1"),
                        AbortToken
                    );
                    throw new InvalidOperationException("boom");
                }
            );
        await act.Should().ThrowAsync<InvalidOperationException>();

        await harness.RunInUnitOfWorkAsync(
            (_, unit) =>
                unit.Outbox.PublishAsync(StandaloneOrderPlaced.Topic, new StandaloneOrderPlaced("S2"), AbortToken)
        );
        var consumed = await harness.WaitForConsumedAsync<StandaloneOrderPlaced>(TimeSpan.FromSeconds(5), AbortToken);

        consumed.Message.Should().BeOfType<StandaloneOrderPlaced>().Which.Id.Should().Be("S2");
        consumed.RequestedDeliveryMode.Should().Be(DeliveryMode.Durable);
        consumed.ResolvedDeliveryMode.Should().Be(DeliveryMode.Durable);
        harness.Published.Should().ContainSingle();
        harness.Consumed.Should().ContainSingle();
    }

    [Fact]
    public async Task should_preserve_action_exception_when_the_rollback_also_faults()
    {
        // OnFailed faults are logged, never propagated; a scope-local state whose disposal throws is the one
        // rollback fault that reaches the caller, and it must travel with the action's exception, not replace it.
        await using var harness = await _CreatePublishOnlyHarnessAsync();

        var actionEx = new InvalidOperationException("action failed");
        var rollbackEx = new InvalidOperationException("scope-state disposal failed");

        var act = () =>
            harness.RunInUnitOfWorkAsync(
                async (_, unitOfWork) =>
                {
                    // The handed unit is the only way to reach it: nothing ambient carries it.
                    unitOfWork.State.Should().Be(UnitOfWorkState.Active);
                    unitOfWork.GetOrAdd(_ => new ThrowingDisposable(rollbackEx));

                    await Task.Yield();
                    throw actionEx;
                }
            );

        var ex = await act.Should().ThrowAsync<AggregateException>();
        ex.Which.InnerExceptions.Should().Contain(actionEx);
        ex.Which.InnerExceptions.Should()
            .Contain(e => ReferenceEquals(e, rollbackEx) || e.InnerException == rollbackEx);
    }

    [Fact]
    public async Task should_surface_a_completion_callback_fault()
    {
        // RunAsync only logs this fault; a test that asked the harness to complete a unit has to see it.
        await using var harness = await _CreatePublishOnlyHarnessAsync();
        var fault = new InvalidOperationException("completion callback failed");

        var act = () =>
            harness.RunInUnitOfWorkAsync(
                (_, unitOfWork) =>
                {
                    unitOfWork.OnCompleted(() => ValueTask.FromException(fault));

                    return Task.CompletedTask;
                }
            );

        (await act.Should().ThrowAsync<Exception>())
            .Which.Should()
            .Match<Exception>(e => e == fault || e.InnerException == fault);
    }

    [Fact]
    public async Task should_surface_a_rollback_fault_after_a_failed_result()
    {
        await using var harness = await _CreatePublishOnlyHarnessAsync();
        var fault = new InvalidOperationException("scope-state disposal failed");
        Error refused = new ConflictError("test:refused", "The action refused.");

        var act = () =>
            harness.RunInUnitOfWorkAsync<Result>(
                (_, unitOfWork) =>
                {
                    unitOfWork.GetOrAdd(_ => new ThrowingDisposable(fault));

                    return Task.FromResult<Result>(refused);
                }
            );

        (await act.Should().ThrowAsync<Exception>())
            .Which.Should()
            .Match<Exception>(e => e == fault || e.InnerException == fault);
    }

    private sealed class ThrowingDisposable(Exception fault) : IDisposable
    {
        public void Dispose() => throw fault;
    }
}
