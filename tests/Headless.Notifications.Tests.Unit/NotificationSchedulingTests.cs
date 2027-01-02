// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using System.Reflection;
using Headless.Messaging;
using Headless.Notifications;
using Headless.Notifications.Internal;
using Headless.Notifications.Testing;
using Headless.Reliability;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>When a send may go out, and how an application stops one that has not.</summary>
public sealed class NotificationSchedulingTests : TestBase
{
    private static readonly DateTimeOffset _Start = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly NotificationReference _Order = new("order", "42");

    [Fact]
    public async Task should_queue_a_planned_send_for_its_time_and_measure_its_delay_from_then()
    {
        await using var host = new Host();
        var sendAt = _Start.AddDays(3);

        var sendId = await host.DispatchAsync(AbortToken, sendAt: sendAt);

        var queued = host.Queued.Should().ContainSingle().Subject;
        queued.ScheduledAt.Should().Be(sendAt);
        queued.MessageId.Should().Be(sendId.ToString("N"));
        (await host.GetAsync(sendId, AbortToken)).DueAt.Should().Be(sendAt);

        host.Clock.Advance(TimeSpan.FromDays(3) + TimeSpan.FromSeconds(30));
        await host.ExecuteAsync(sendId, AbortToken);

        (await host.GetAsync(sendId, AbortToken)).SendStatus.Should().Be(NotificationSendStatus.Sent);
        host.Recorder.Of(NotificationsMetrics.SendDelayName)
            .Should()
            .ContainSingle()
            .Which.Value.Should()
            .BeInRange(30, 60, "the three planned days are no delay");
    }

    [Fact]
    public async Task should_send_at_once_when_the_planned_time_has_passed()
    {
        await using var host = new Host();

        var sendId = await host.DispatchAsync(AbortToken, sendAt: _Start.AddMinutes(-1));

        host.Queued.Should().ContainSingle().Which.ScheduledAt.Should().BeNull();
        (await host.GetAsync(sendId, AbortToken)).DueAt.Should().Be(_Start);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task should_refuse_a_planned_time_that_is_not_before_the_expiration(int minutesPastExpiry)
    {
        await using var host = new Host();
        var expiresAt = _Start.AddHours(1);

        var act = async () =>
            await host.DispatchAsync(AbortToken, sendAt: expiresAt.AddMinutes(minutesPastExpiry), expiresAt: expiresAt);

        await act.Should().ThrowAsync<ArgumentException>().WithParameterName(nameof(NotificationRequest.SendAt));
        host.Queued.Should().BeEmpty();
        (
            await host.Inspector.CountAsync(
                new NotificationLedgerQuery { Tenant = NotificationTenantFilter.Any },
                AbortToken
            )
        )
            .Total.Count.Should()
            .Be(0);
    }

    [Theory]
    [InlineData(2, 5, 5)]
    [InlineData(5, 2, 5)]
    [InlineData(null, 2, 2)]
    [InlineData(null, -2, null)]
    public async Task should_plan_the_later_of_the_requested_and_the_policys_time(
        int? requestedHours,
        int postponedHours,
        int? expectedHours
    )
    {
        NotificationChannelPolicyContext? seen = null;
        await using var host = new Host(context =>
        {
            seen = context;

            return NotificationChannelDecision.Postpone(NotificationChannels.Email, _Start.AddHours(postponedHours));
        });
        DateTimeOffset? sendAt = requestedHours is { } hours ? _Start.AddHours(hours) : null;

        var sendId = await host.DispatchAsync(AbortToken, sendAt: sendAt);

        seen!.SendAt.Should().Be(sendAt);
        DateTimeOffset? expected = expectedHours is { } due ? _Start.AddHours(due) : null;
        host.Queued.Should().ContainSingle().Which.ScheduledAt.Should().Be(expected);
        (await host.GetAsync(sendId, AbortToken)).DueAt.Should().Be(expected ?? _Start);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task should_deny_a_send_that_dispatch_postpones_to_its_expiration_or_past_it(int minutesPastExpiry)
    {
        var expiresAt = _Start.AddHours(1);
        await using var host = new Host(_ =>
            NotificationChannelDecision.Postpone(NotificationChannels.Email, expiresAt.AddMinutes(minutesPastExpiry))
        );

        var sendId = await host.DispatchAsync(AbortToken, expiresAt: expiresAt);

        await _ShouldBeDeniedAsync(host, sendId);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task should_deny_a_send_that_the_recheck_postpones_to_its_expiration_or_past_it(int minutesPastExpiry)
    {
        var expiresAt = _Start.AddHours(1);
        await using var host = new Host(
            _ =>
                NotificationChannelDecision.Postpone(
                    NotificationChannels.Email,
                    expiresAt.AddMinutes(minutesPastExpiry)
                ),
            recheckPolicy: true
        );
        var sendId = await host.InsertAsync(AbortToken, expiresAt: expiresAt);

        await host.ExecuteAsync(sendId, AbortToken);

        await _ShouldBeDeniedAsync(host, sendId);
    }

    [Fact]
    public async Task should_deny_a_send_that_the_recheck_postpones_past_its_expiration_by_a_few_seconds()
    {
        await using var host = new Host(
            _ => NotificationChannelDecision.Postpone(NotificationChannels.Email, _Start.AddSeconds(4)),
            recheckPolicy: true
        );
        var sendId = await host.InsertAsync(AbortToken, expiresAt: _Start.AddSeconds(3));

        await host.ExecuteAsync(sendId, AbortToken);

        await _ShouldBeDeniedAsync(host, sendId);
    }

    [Fact]
    public async Task should_queue_an_early_delivery_again_under_a_new_message_id()
    {
        await using var host = new Host();
        var dueAt = _Start.AddMinutes(1);
        var sendId = await host.InsertAsync(AbortToken, dueAt: dueAt);

        await host.ExecuteAsync(sendId, AbortToken);

        var queued = host.Queued.Should().ContainSingle().Subject;
        queued.ScheduledAt.Should().Be(dueAt);
        queued.MessageId.Should().BeNull("the inbox drops a second message under the first one's id");
        var record = await host.GetAsync(sendId, AbortToken);
        record.SendStatus.Should().Be(NotificationSendStatus.Pending);
        record.AttemptCount.Should().Be(0);
        host.Sender.Calls.Should().Be(0);
    }

    [Theory]
    [InlineData(5, 1)]
    [InlineData(6, 0)]
    public async Task should_send_a_delivery_that_is_only_a_few_seconds_early(int secondsEarly, int providerCalls)
    {
        await using var host = new Host();
        var sendId = await host.InsertAsync(AbortToken, dueAt: _Start.AddSeconds(secondsEarly));

        await host.ExecuteAsync(sendId, AbortToken);

        host.Sender.Calls.Should().Be(providerCalls);
    }

    [Fact]
    public async Task should_try_the_delivery_again_when_the_ledger_cannot_be_asked_for_the_send()
    {
        await using var host = new Host();
        var sendId = await host.InsertAsync(AbortToken);
        host.Store.FailNext(nameof(INotificationLedgerStore.ClaimForSendAsync));

        var act = async () => await host.ExecuteAsync(sendId, AbortToken);

        await act.Should().ThrowAsync<NotificationSendNotStartedException>();
        await host.ExecuteAsync(sendId, AbortToken);
        host.Sender.Calls.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_release_then_queue_a_send_the_recheck_postpones(bool refusedOnce)
    {
        var quietUntil = _Start.AddHours(8);
        var isQuiet = !refusedOnce;
        await using var host = new Host(
            _ =>
                isQuiet
                    ? NotificationChannelDecision.Postpone(NotificationChannels.Email, quietUntil)
                    : NotificationChannelDecision.Allow(NotificationChannels.Email),
            recheckPolicy: true
        );
        var sendId = await host.InsertAsync(AbortToken);

        if (refusedOnce)
        {
            host.Sender.RefuseNext();
            var refused = async () => await host.ExecuteAsync(sendId, AbortToken);
            await refused.Should().ThrowAsync<NotificationRetryableSendException>();
            isQuiet = true;
        }

        var callsBefore = host.Sender.Calls;
        await host.ExecuteAsync(sendId, AbortToken);

        var queued = host.Queued.Should().ContainSingle().Subject;
        queued.ScheduledAt.Should().Be(quietUntil);
        queued.MessageId.Should().BeNull();
        var record = await host.GetAsync(sendId, AbortToken);
        record.SendStatus.Should().Be(NotificationSendStatus.Pending);
        record.AttemptCount.Should().Be(refusedOnce ? 1 : 0);
        record.DueAt.Should().Be(quietUntil);

        host.Clock.Advance(TimeSpan.FromHours(8));
        isQuiet = false;
        await host.ExecuteAsync(sendId, AbortToken);
        host.Sender.Calls.Should().Be(callsBefore + 1);
        (await host.GetAsync(sendId, AbortToken)).SendStatus.Should().Be(NotificationSendStatus.Sent);
    }

    [Fact]
    public async Task should_send_now_when_the_recheck_postpones_to_a_time_that_passed()
    {
        await using var host = new Host(
            _ => NotificationChannelDecision.Postpone(NotificationChannels.Email, _Start.AddHours(-1)),
            recheckPolicy: true
        );
        var sendId = await host.InsertAsync(AbortToken);

        await host.ExecuteAsync(sendId, AbortToken);

        host.Sender.Calls.Should().Be(1);
    }

    [Fact]
    public async Task should_reach_the_provider_once_when_the_postponed_send_was_released_but_not_queued()
    {
        var quietUntil = _Start.AddHours(8);
        await using var host = new Host(
            context =>
                NotificationChannelDecision.Postpone(
                    context.CandidateChannels is [] ? NotificationChannels.Email : context.CandidateChannels[0],
                    quietUntil
                ),
            recheckPolicy: true
        );
        var sendId = await host.InsertAsync(AbortToken);
        host.FailNextEnqueue();

        var act = async () => await host.ExecuteAsync(sendId, AbortToken);

        // The delivery retries on this exception, finds the send not due, and queues it then.
        await act.Should().ThrowAsync<NotificationSendNotStartedException>();
        (await host.GetAsync(sendId, AbortToken)).SendStatus.Should().Be(NotificationSendStatus.Pending);
        host.Queued.Should().BeEmpty();

        await host.ExecuteAsync(sendId, AbortToken);
        host.Queued.Should().ContainSingle().Which.ScheduledAt.Should().Be(quietUntil);

        host.Clock.Advance(TimeSpan.FromHours(8));
        await host.ExecuteAsync(sendId, AbortToken);
        await host.ExecuteAsync(sendId, AbortToken);
        host.Sender.Calls.Should().Be(1);
    }

    [Theory]
    [InlineData(false, 120)]
    [InlineData(true, 120)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    public async Task should_keep_a_postponed_send_queued_when_its_ledger_write_first_fails(
        bool writeLands,
        int leaseSeconds
    )
    {
        // The shortest wait between two writes is one second, so the shorter lease leaves no room for a second one.
        var hasSecondWrite = leaseSeconds > 1;
        var quietUntil = _Start.AddHours(8);
        await using var host = new Host(
            context => NotificationChannelDecision.Postpone(context.CandidateChannels[0], quietUntil),
            recheckPolicy: true,
            leaseDuration: TimeSpan.FromSeconds(leaseSeconds)
        );
        var sendId = await host.InsertAsync(AbortToken);
        host.Store.FailNext(nameof(INotificationLedgerStore.PostponeSendAsync), writeLands);

        var act = async () => await host.ExecuteAsync(sendId, AbortToken);

        if (hasSecondWrite)
        {
            await act.Should().NotThrowAsync();
        }
        else
        {
            await act.Should()
                .ThrowAsync<NotificationSendNotStartedException>("only this makes the delivery try again");
        }

        if (!hasSecondWrite && writeLands)
        {
            await host.ExecuteAsync(sendId, AbortToken);
        }

        host.Sender.Calls.Should().Be(0);
        host.Queued.Should().HaveCount(hasSecondWrite || writeLands ? 1 : 0);
        host.Queued.Should().OnlyContain(x => x.ScheduledAt == quietUntil);
    }

    [Fact]
    public async Task should_not_queue_a_postponed_send_again_when_the_ledger_refuses_the_write()
    {
        Host? running = null;
        await using var host = new Host(
            context =>
            {
                // The attempt outlives its lease, so another delivery may hold the send by now.
                running!.Clock.Advance(TimeSpan.FromMinutes(3));

                return NotificationChannelDecision.Postpone(context.CandidateChannels[0], _Start.AddHours(8));
            },
            recheckPolicy: true
        );
        running = host;
        var sendId = await host.InsertAsync(AbortToken);

        await host.ExecuteAsync(sendId, AbortToken);

        host.Queued.Should().BeEmpty();
        host.Sender.Calls.Should().Be(0);
    }

    [Fact]
    public void should_try_a_delivery_again_only_when_its_send_did_not_start()
    {
        var policy = FailurePolicyDefinition.Create<NotificationDispatchFailurePolicy>();
        var cause = new InvalidOperationException("ledger down");

        policy
            .ShouldFail(new NotificationSendNotStartedException(Guid.NewGuid(), "claiming it in the ledger", cause))
            .Should()
            .BeFalse();
        policy.ShouldFail(cause).Should().BeTrue("the provider may already have the send");
    }

    [Theory]
    [InlineData("postponed")]
    [InlineData("refused")]
    [InlineData("shut down")]
    public async Task should_end_a_held_send_as_cancelled_when_it_is_given_back_unsent(string outcome)
    {
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        Host? running = null;
        await using var host = new Host(
            async context =>
            {
                // The attempt holds the send while the application cancels it.
                var result = await running!.Dispatcher.CancelAsync(_Order, AbortToken);
                result.Should().Be(new NotificationCancelResult { CancelledCount = 0, InFlightCount = 1 });

                if (outcome is "shut down")
                {
                    await shutdown.CancelAsync();
                }

                return outcome is "postponed"
                    ? NotificationChannelDecision.Postpone(context.CandidateChannels[0], _Start.AddHours(8))
                    : NotificationChannelDecision.Allow(context.CandidateChannels[0]);
            },
            recheckPolicy: true
        );
        running = host;
        host.Sender.RefuseNext();
        var sendId = await host.InsertAsync(AbortToken, reference: _Order);

        var act = async () => await host.ExecuteAsync(sendId, shutdown.Token);

        if (outcome is "shut down")
        {
            await act.Should().ThrowAsync<OperationCanceledException>();
        }
        else
        {
            await act.Should().NotThrowAsync("a cancelled send needs no other delivery");
        }

        host.Queued.Should().BeEmpty();
        (await host.GetAsync(sendId, AbortToken)).SendStatus.Should().Be(NotificationSendStatus.Cancelled);
        host.Sender.Calls.Should().Be(outcome is "refused" ? 1 : 0);
    }

    [Fact]
    public async Task should_send_nothing_when_the_message_of_a_cancelled_send_arrives()
    {
        await using var host = new Host();
        var sendId = await host.DispatchAsync(AbortToken, sendAt: _Start.AddDays(3), reference: _Order);

        var result = await host.Dispatcher.CancelAsync(_Order, AbortToken);
        host.Clock.Advance(TimeSpan.FromDays(3));
        await host.ExecuteAsync(sendId, AbortToken);

        result.Should().Be(new NotificationCancelResult { CancelledCount = 1, InFlightCount = 0 });
        host.Sender.Calls.Should().Be(0);
        (await host.GetAsync(sendId, AbortToken)).SendStatus.Should().Be(NotificationSendStatus.Cancelled);

        var again = await host.Dispatcher.DispatchAsync(Host.Request(reference: _Order), AbortToken);
        again.Entries.Should().ContainSingle().Which.Outcome.Should().Be(NotificationDispatchOutcome.Duplicate);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_send_once_or_never_when_a_unit_cancels_the_send(bool commit)
    {
        await using var host = new Host();
        var sendId = await host.InsertAsync(AbortToken, reference: _Order);

        await host
            .Services.GetRequiredService<IUnitOfWorkFactory>()
            .RunAsync(
                async (unit, _) =>
                {
                    (await unit.Notifications.CancelAsync(_Order, AbortToken)).CancelledCount.Should().Be(1);

                    if (!commit)
                    {
                        await unit.RollbackAsync();
                    }
                },
                AbortToken
            );
        await host.ExecuteAsync(sendId, AbortToken);
        await host.ExecuteAsync(sendId, AbortToken);

        host.Sender.Calls.Should().Be(commit ? 0 : 1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_let_an_earlier_callback_of_the_unit_reach_the_cancelled_send(bool commit)
    {
        await using var host = new Host();
        var sendId = await host.InsertAsync(AbortToken, reference: _Order);
        NotificationSendStatus? seen = null;

        await host
            .Services.GetRequiredService<IUnitOfWorkFactory>()
            .RunAsync(
                async (unit, _) =>
                {
                    // Registered before the cancellation, so it runs before anything the cancellation registers.
                    unit.OnCompleted(deliverAsync);
                    unit.OnFailed(_ => deliverAsync());
                    await unit.Notifications.CancelAsync(_Order, AbortToken);

                    if (!commit)
                    {
                        await unit.RollbackAsync();
                    }
                },
                AbortToken
            );

        seen.Should().Be(commit ? NotificationSendStatus.Cancelled : NotificationSendStatus.Sent);

        async ValueTask deliverAsync()
        {
            await host.ExecuteAsync(sendId, AbortToken);
            seen = (await host.GetAsync(sendId, AbortToken)).SendStatus;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_prevent_a_retry_only_of_a_unit_it_does_not_own_when_cancelling(bool owned)
    {
        await using var host = new Host();
        var resource = Substitute.For<IUnitOfWorkResource>();
        resource.IsOwned.Returns(owned);
        var unit = Substitute.For<IUnitOfWork>();
        unit.State.Returns(UnitOfWorkState.Active);
        unit.Resource.Returns(resource);

        await host.Services.GetRequiredService<IUnitOfWorkNotifications>().CancelAsync(unit, _Order, AbortToken);

        unit.Received(owned ? 0 : 1).PreventRetry(Arg.Any<string>());
    }

    [Fact]
    public async Task should_refuse_to_cancel_without_a_valid_reference_or_an_active_unit()
    {
        await using var host = new Host();
        IUnitOfWork? ended = null;
        await host
            .Services.GetRequiredService<IUnitOfWorkFactory>()
            .RunAsync(
                (unit, _) =>
                {
                    ended = unit;

                    return Task.CompletedTask;
                },
                AbortToken
            );

        var missing = async () => await host.Dispatcher.CancelAsync(null!, AbortToken);
        var blank = async () => await host.Dispatcher.CancelAsync(new NotificationReference("order", " "), AbortToken);
        var late = async () => await ended!.Notifications.CancelAsync(_Order, AbortToken);

        await missing.Should().ThrowAsync<ArgumentNullException>();
        await blank.Should().ThrowAsync<ArgumentException>();
        await late.Should().ThrowAsync<InvalidOperationException>();
    }

    private async Task _ShouldBeDeniedAsync(Host host, Guid sendId)
    {
        var record = await host.GetAsync(sendId, AbortToken);
        record.SendStatus.Should().Be(NotificationSendStatus.Denied);
        record.DenialReason.Should().Be("postponed_past_expiry");
        host.Queued.Should().BeEmpty();
        host.Sender.Calls.Should().Be(0);
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly ICommittedQueue _queue = Substitute.For<ICommittedQueue>();
        private readonly NotificationSendExecutor _executor;
        private bool _failNextEnqueue;

        public Host(
            Func<NotificationChannelPolicyContext, NotificationChannelDecision>? decide = null,
            bool recheckPolicy = false,
            TimeSpan? leaseDuration = null
        )
            : this(
                context =>
                    Task.FromResult(
                        decide?.Invoke(context) ?? NotificationChannelDecision.Allow(NotificationChannels.Email)
                    ),
                recheckPolicy,
                leaseDuration
            ) { }

        public Host(
            Func<NotificationChannelPolicyContext, Task<NotificationChannelDecision>> decide,
            bool recheckPolicy,
            TimeSpan? leaseDuration = null
        )
        {
            _queue
                .When(static x =>
                {
                    _ = x.EnqueueAsync(
                        NotificationTopics.Dispatch,
                        Arg.Any<NotificationDispatchMessage>(),
                        Arg.Any<QueueOptions>(),
                        Arg.Any<CancellationToken>()
                    );
                })
                .Do(call =>
                {
                    if (_failNextEnqueue)
                    {
                        _failNextEnqueue = false;

                        throw new InvalidOperationException("queue down");
                    }

                    Queued.Add(call.Arg<QueueOptions>());
                });
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<TimeProvider>(Clock);
            services.AddSingleton(_queue);
            services.AddSingleton<INotificationChannelSender>(Sender);
            services.AddHeadlessNotifications(setup =>
            {
                setup.UseInMemory().UseMessagingDelivery();
                setup.ConfigureOptions(options =>
                {
                    options.RecheckPolicyBeforeSend = recheckPolicy;
                    options.SendLeaseDuration = leaseDuration ?? options.SendLeaseDuration;
                });
                setup.Services.AddSingleton<INotificationChannelPolicy>(new DelegatePolicy(decide));
                setup.Services.AddSingleton<INotificationRenderer>(
                    new DelegateNotificationRenderer(
                        static (_, _) => ValueTask.FromResult(RenderedNotification.ForCustom("body"))
                    )
                );
            });
            Services = services.BuildServiceProvider();
            Recorder = TelemetryRecorder.ForMeterFactory(
                Services.GetRequiredService<IMeterFactory>(),
                NotificationsDiagnostics.MeterName
            );
            var store = DispatchProxy.Create<INotificationLedgerStore, FailOnceStore>();
            Store = (FailOnceStore)store;
            Store.Inner = Services.GetRequiredService<INotificationLedgerStore>();
            _executor = ActivatorUtilities.CreateInstance<NotificationSendExecutor>(Services, store);
        }

        public FakeTimeProvider Clock { get; } = new(_Start);

        public ServiceProvider Services { get; }

        public TelemetryRecorder Recorder { get; }

        public FailOnceStore Store { get; }

        public CountingSender Sender { get; } = new();

        public List<QueueOptions> Queued { get; } = [];

        public INotificationDispatcher Dispatcher => Services.GetRequiredService<INotificationDispatcher>();

        public INotificationLedgerInspector Inspector => Services.GetRequiredService<INotificationLedgerInspector>();

        public void FailNextEnqueue() => _failNextEnqueue = true;

        public static NotificationRequest Request(
            DateTimeOffset? sendAt = null,
            DateTimeOffset? expiresAt = null,
            NotificationReference? reference = null
        ) =>
            new()
            {
                EventId = "evt-1",
                NotificationType = "orders.shipped",
                TemplateCode = "order_shipped",
                Channels = [NotificationChannels.Email],
                Recipients = [new NotificationRecipient { Kind = "user", Id = "u-1" }],
                SendAt = sendAt,
                ExpiresAt = expiresAt,
                Reference = reference,
            };

        public async Task<Guid> DispatchAsync(
            CancellationToken cancellationToken,
            DateTimeOffset? sendAt = null,
            DateTimeOffset? expiresAt = null,
            NotificationReference? reference = null
        )
        {
            var result = await Dispatcher.DispatchAsync(Request(sendAt, expiresAt, reference), cancellationToken);

            return result.Entries.Single().SendId!.Value;
        }

        public async Task<Guid> InsertAsync(
            CancellationToken cancellationToken,
            DateTimeOffset? dueAt = null,
            DateTimeOffset? expiresAt = null,
            NotificationReference? reference = null
        )
        {
            var sendId = Guid.CreateVersion7();
            await Store.Inner.TryInsertAsync(
                new NotificationLedgerInsertRequest
                {
                    Id = sendId,
                    Key = new NotificationLedgerKey
                    {
                        TenantId = string.Empty,
                        EventId = $"evt-{sendId:N}",
                        Channel = NotificationChannels.Email,
                        RecipientKind = "user",
                        RecipientId = "u-1",
                    },
                    NotificationType = "orders.shipped",
                    TemplateCode = "order_shipped",
                    IsCritical = false,
                    SendStatus = NotificationSendStatus.Pending,
                    DueAt = dueAt,
                    ExpiresAt = expiresAt,
                    Reference = reference,
                },
                null,
                cancellationToken
            );

            return sendId;
        }

        public ValueTask ExecuteAsync(Guid sendId, CancellationToken cancellationToken) =>
            _executor.ExecuteAsync(new NotificationDispatchMessage { SendId = sendId }, cancellationToken);

        public async Task<NotificationSendRecord> GetAsync(Guid sendId, CancellationToken cancellationToken) =>
            (await Inspector.GetByIdAsync(sendId, cancellationToken))!;

        public async ValueTask DisposeAsync()
        {
            Recorder.Dispose();
            await Services.DisposeAsync();
        }
    }

    private sealed class DelegatePolicy(
        Func<NotificationChannelPolicyContext, Task<NotificationChannelDecision>> decide
    ) : INotificationChannelPolicy
    {
        public async ValueTask<IReadOnlyList<NotificationChannelDecision>> EvaluateAsync(
            NotificationChannelPolicyContext context,
            CancellationToken cancellationToken
        ) => [await decide(context)];
    }

    /// <summary>Counts provider calls and accepts each one, except the next when a test asks for a refusal.</summary>
    private sealed class CountingSender : INotificationChannelSender
    {
        private bool _refuseNext;

        public int Calls { get; private set; }

        public string Channel => NotificationChannels.Email;

        public void RefuseNext() => _refuseNext = true;

        public ValueTask<NotificationChannelSendResult> SendAsync(
            NotificationRenderContext context,
            RenderedNotification notification,
            CancellationToken cancellationToken
        )
        {
            Calls++;

            if (_refuseNext)
            {
                _refuseNext = false;

                return ValueTask.FromResult(NotificationChannelSendResult.Retry("RateLimited", "slow down"));
            }

            return ValueTask.FromResult(NotificationChannelSendResult.Sent($"pm-{context.SendId:N}"));
        }
    }

    /// <summary>Forwards every call, except the next one of the method a test names.</summary>
#pragma warning disable CA1852 // False positive: DispatchProxy.Create derives a type from this class at run time.
    internal class FailOnceStore : DispatchProxy
#pragma warning restore CA1852
    {
        private string? _failNext;
        private bool _callLands;

        public INotificationLedgerStore Inner { get; set; } = null!;

        /// <summary>Fails the next call of a method, which reaches the ledger first when it lands.</summary>
        public void FailNext(string method, bool callLands = false)
        {
            _failNext = method;
            _callLands = callLands;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (string.Equals(targetMethod!.Name, _failNext, StringComparison.Ordinal))
            {
                _failNext = null;

                if (_callLands)
                {
                    targetMethod.Invoke(Inner, args);
                }

                throw new InvalidOperationException("ledger down");
            }

            return targetMethod.Invoke(Inner, args);
        }
    }
}
