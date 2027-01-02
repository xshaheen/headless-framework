// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Text.Json;
using Headless.Jobs;
using Headless.Jobs.Testing;
using Headless.Messaging;
using Headless.MultiTenancy;
using Headless.Notifications;
using Headless.Notifications.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Tests.Simulation;

namespace Tests;

/// <summary>A failure that ends an address or a device reaches the application's handler, whatever stops in between.</summary>
public sealed class NotificationDeliveryFailureHandlerTests : TestBase
{
    private const string _Provider = "test";
    private const string _Address = "patient@example.com";
    private static readonly DateTimeOffset _BouncedAt = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly NotificationReference _Reference = new("receipt", "r-1");

    [Theory]
    [InlineData("acme")]
    [InlineData(null)]
    public async Task should_call_the_handler_in_the_tenant_of_the_send_when_jobs_deliver(string? tenantId)
    {
        // given
        await using var harness = _CreateJobsHarness();
        var send = await _DispatchAsync(harness.Services, tenantId);

        // when
        var outcome = await _PostAsync(harness.Services, send, NotificationDeliveryStatus.Bounced);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        // then
        outcome.Should().Be(NotificationCallbackOutcome.Applied);
        var call = harness.Services.GetRequiredService<HandlerLog>().Calls.Should().ContainSingle().Subject;
        call.TenantId.Should().Be(tenantId);
        call.Failure.Should().Be(_ExpectedBounce(send, tenantId));
    }

    [Theory]
    [InlineData("acme")]
    [InlineData(null)]
    public async Task should_call_the_handler_in_the_tenant_of_the_send_when_messaging_delivers(string? tenantId)
    {
        // given
        await using var host = await SimulationHost.StartAsync(
            static _ => { },
            static services => _AddNotifications(services, static setup => setup.UseMessagingDelivery()),
            cancellationToken: AbortToken
        );
        var send = await _DispatchAsync(host.Services, tenantId);

        // when
        var outcome = await _PostAsync(host.Services, send, NotificationDeliveryStatus.Bounced);
        var call = await host
            .Services.GetRequiredService<HandlerLog>()
            .FirstCall.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // then
        outcome.Should().Be(NotificationCallbackOutcome.Applied);
        call.TenantId.Should().Be(tenantId);
        call.Failure.Should().Be(_ExpectedBounce(send, tenantId));
    }

    [Fact]
    public async Task should_call_the_handler_again_until_it_succeeds()
    {
        // given
        await using var harness = _CreateJobsHarness();
        var log = harness.Services.GetRequiredService<HandlerLog>();
        log.FailuresLeft = 2;
        var send = await _DispatchAsync(harness.Services);

        // when
        await _PostAsync(harness.Services, send, NotificationDeliveryStatus.Complained);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);
        await harness.AdvanceClockAsync(TimeSpan.FromHours(2), cancellationToken: AbortToken);

        // then
        log.Calls.Should().HaveCount(3);
        log.Calls.Select(static call => call.Failure).Distinct().Should().ContainSingle();
        log.Calls[0].Failure.Kind.Should().Be(NotificationDeliveryFailureKind.Complaint);
    }

    [Fact]
    public async Task should_call_the_handler_with_the_start_of_the_attempt_when_the_token_is_unregistered()
    {
        // given
        await using var harness = _CreateJobsHarness(static setup =>
            setup.Services.AddSingleton<INotificationChannelSender>(
                new StubSender(
                    NotificationChannels.Push,
                    NotificationChannelSendResult.Fail(
                        "Unregistered",
                        "gone",
                        isUnregisteredToken: true,
                        failureCode: "UNREGISTERED"
                    )
                )
            )
        );
        var startedAt = harness.Clock.GetUtcNow();

        // when
        var send = await _DispatchAsync(harness.Services, channel: NotificationChannels.Push);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        // then
        var call = harness.Services.GetRequiredService<HandlerLog>().Calls.Should().ContainSingle().Subject;
        call.Failure.SendId.Should().Be(send.SendId!.Value);
        call.Failure.Kind.Should().Be(NotificationDeliveryFailureKind.UnregisteredToken);
        call.Failure.OccurredAt.Should().Be(startedAt);
        call.Failure.FailureCode.Should().Be("UNREGISTERED");
    }

    [Fact]
    public async Task should_queue_the_failure_at_a_later_sweep_when_queueing_fails()
    {
        // given
        var clock = new FakeTimeProvider(_BouncedAt + TimeSpan.FromHours(1));
        var queue = new StubScheduler { Fails = true };
        await using var provider = _BuildProvider(queue.Scheduler, clock);
        var sweeper = provider.GetRequiredService<INotificationAbandonmentSweeper>();
        var send = await _DispatchAsync(provider, "acme");

        // when
        var outcome = await _PostAsync(provider, send, NotificationDeliveryStatus.Bounced);

        // then the webhook is accepted, because the ledger holds both the bounce and the failure still to queue
        outcome.Should().Be(NotificationCallbackOutcome.Applied);

        queue.Fails = false;
        await sweeper.SweepAsync(AbortToken);
        queue.Failures.Should().BeEmpty("another worker may be queueing a failure this fresh");

        clock.Advance(TimeSpan.FromMinutes(2));
        await sweeper.SweepAsync(AbortToken);
        var (message, options) = queue.Failures.Should().ContainSingle().Subject;
        message.Failure.Should().Be(_ExpectedBounce(send, "acme"));
        options!.TenantId.Should().Be("acme");

        clock.Advance(TimeSpan.FromMinutes(2));
        await sweeper.SweepAsync(AbortToken);
        queue.Failures.Should().ContainSingle("it is queued once");
    }

    [Fact]
    public async Task should_give_the_code_only_to_the_complaint_when_a_bounce_waited_with_it()
    {
        // given a bounce and then a complaint, neither of which could be queued
        var clock = new FakeTimeProvider(_BouncedAt + TimeSpan.FromHours(1));
        var queue = new StubScheduler { Fails = true };
        await using var provider = _BuildProvider(queue.Scheduler, clock);
        var send = await _DispatchAsync(provider);
        await _PostAsync(provider, send, NotificationDeliveryStatus.Bounced, failureCode: "bounce-code");
        await _PostAsync(provider, send, NotificationDeliveryStatus.Complained, failureCode: "complaint-code");

        // when
        queue.Fails = false;
        clock.Advance(TimeSpan.FromMinutes(2));
        await provider.GetRequiredService<INotificationAbandonmentSweeper>().SweepAsync(AbortToken);

        // then the bounce has no code, because the ledger keeps only the one of the latest status
        queue
            .Failures.Select(static x => (x.Message.Failure.Kind, x.Message.Failure.FailureCode))
            .Should()
            .BeEquivalentTo([
                (NotificationDeliveryFailureKind.HardBounce, (string?)null),
                (NotificationDeliveryFailureKind.Complaint, "complaint-code"),
            ]);
    }

    [Fact]
    public async Task should_end_the_pass_and_keep_the_rest_waiting_when_each_try_to_queue_times_out()
    {
        // given five waiting failures, and a queue whose every try lasts a connection timeout
        var clock = new FakeTimeProvider(_BouncedAt + TimeSpan.FromHours(1));
        var queue = new StubScheduler { Fails = true };
        await using var provider = _BuildProvider(queue.Scheduler, clock);
        var sweeper = provider.GetRequiredService<INotificationAbandonmentSweeper>();

        for (var i = 1; i <= 5; i++)
        {
            var send = await _DispatchAsync(provider, eventId: $"evt-{i}");
            await _PostAsync(provider, send, NotificationDeliveryStatus.Bounced);
        }

        clock.Advance(TimeSpan.FromMinutes(2));
        queue.Tries = 0;
        queue.OnFailure = () => clock.Advance(TimeSpan.FromSeconds(15));

        // when
        await sweeper.SweepAsync(AbortToken);

        // then
        queue.Tries.Should().Be(2);

        queue.Fails = false;
        await sweeper.SweepAsync(AbortToken);
        queue.Failures.Should().HaveCount(5);
    }

    [Theory]
    [InlineData("acme", false)]
    [InlineData("", true)]
    public async Task should_mark_a_failure_without_a_tenant_as_a_system_message(string keyTenantId, bool isSystem)
    {
        // given
        var queue = Substitute.For<ICommittedQueue>();
        var delivery = new MessagingNotificationDelivery(queue);

        // when
        await delivery.EnqueueFailureAsync(new() { Failure = _CreateFailure(keyTenantId) }, AbortToken);

        // then an app that requires a tenant on every publish accepts both
        await queue
            .Received(1)
            .EnqueueAsync(
                NotificationTopics.DeliveryFailure,
                Arg.Any<NotificationFailureMessage>(),
                Arg.Is<QueueOptions?>(x => x!.IsSystemMessage == isSystem && x.TenantId == (isSystem ? null : "acme")),
                AbortToken
            );
    }

    [Fact]
    public async Task should_queue_a_repeated_bounce_once()
    {
        // given
        var queue = new StubScheduler();
        await using var provider = _BuildProvider(queue.Scheduler);
        var send = await _DispatchAsync(provider);

        // when
        await _PostAsync(provider, send, NotificationDeliveryStatus.Bounced);
        await _PostAsync(provider, send, NotificationDeliveryStatus.Bounced);

        // then
        queue.Failures.Should().ContainSingle();
    }

    [Theory]
    [InlineData(NotificationDeliveryStatus.Bounced, false)]
    [InlineData(NotificationDeliveryStatus.Failed, null)]
    [InlineData(NotificationDeliveryStatus.Delivered, null)]
    public async Task should_queue_nothing_when_the_address_may_still_work(
        NotificationDeliveryStatus status,
        bool? isPermanent
    )
    {
        // given
        var queue = new StubScheduler();
        await using var provider = _BuildProvider(queue.Scheduler);
        var send = await _DispatchAsync(provider);

        // when
        await _PostAsync(provider, send, status, isPermanent);

        // then
        queue.Failures.Should().BeEmpty();
    }

    [Fact]
    public async Task should_queue_and_record_nothing_when_there_is_no_handler()
    {
        // given
        var clock = new FakeTimeProvider(_BouncedAt + TimeSpan.FromHours(1));
        var queue = new StubScheduler();
        await using var provider = _BuildProvider(queue.Scheduler, clock, withHandler: false);
        var send = await _DispatchAsync(provider);

        // when
        await _PostAsync(provider, send, NotificationDeliveryStatus.Bounced);
        clock.Advance(TimeSpan.FromMinutes(2));
        await provider.GetRequiredService<INotificationAbandonmentSweeper>().SweepAsync(AbortToken);

        // then
        queue.Failures.Should().BeEmpty();
        (
            await provider
                .GetRequiredService<INotificationLedgerStore>()
                .ListPendingFailuresAsync(TimeSpan.Zero, batchSize: 10, AbortToken)
        )
            .Should()
            .BeEmpty();
    }

    [Fact]
    public async Task should_fail_the_run_when_the_host_that_gets_the_failure_has_no_handler()
    {
        await using var provider = _BuildProvider(new StubScheduler().Scheduler, withHandler: false);
        var failure = _CreateFailure(tenantId: "");

        var act = async () =>
            await provider.GetRequiredService<NotificationFailureHandlerInvoker>().InvokeAsync(failure, AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*UseDeliveryFailureHandler*");
    }

    [Fact]
    public void should_refuse_two_handlers_and_name_both()
    {
        var act = static () =>
            new ServiceCollection().AddHeadlessNotifications(static setup =>
                setup
                    .UseInMemory()
                    .UseJobsDelivery()
                    .UseDeliveryFailureHandler<RecordingHandler>()
                    .UseDeliveryFailureHandler<OtherHandler>()
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage($"*{nameof(RecordingHandler)}*{nameof(OtherHandler)}*");
    }

    [Fact]
    public async Task should_keep_the_address_out_of_the_queued_failure()
    {
        // given a provider that puts the address in the reason
        var queue = new StubScheduler();
        await using var provider = _BuildProvider(queue.Scheduler);
        var send = await _DispatchAsync(provider);

        // when
        await _PostAsync(provider, send, NotificationDeliveryStatus.Bounced, failureCode: $"550 {_Address} unknown");

        // then
        var (message, _) = queue.Failures.Should().ContainSingle().Subject;
        var payload = JsonSerializer.Serialize(message);
        payload.Should().Contain("u-1").And.NotContain(_Address).And.NotContain(send.CallbackToken!);
    }

    private static NotificationDeliveryFailure _CreateFailure(string tenantId) =>
        new()
        {
            SendId = Guid.NewGuid(),
            Key = new NotificationLedgerKey
            {
                TenantId = tenantId,
                EventId = "evt-1",
                Channel = NotificationChannels.Email,
                RecipientKind = "user",
                RecipientId = "u-1",
            },
            Kind = NotificationDeliveryFailureKind.HardBounce,
            OccurredAt = _BouncedAt,
        };

    private static NotificationDeliveryFailure _ExpectedBounce(NotificationDispatchEntry send, string? tenantId) =>
        new()
        {
            SendId = send.SendId!.Value,
            Key = new NotificationLedgerKey
            {
                TenantId = tenantId ?? "",
                EventId = "evt-1",
                Channel = NotificationChannels.Email,
                RecipientKind = "user",
                RecipientId = "u-1",
            },
            Kind = NotificationDeliveryFailureKind.HardBounce,
            OccurredAt = _BouncedAt,
            FailureCode = "Permanent.General",
            Reference = _Reference,
        };

    private async Task<NotificationDispatchEntry> _DispatchAsync(
        IServiceProvider services,
        string? tenantId = null,
        string channel = NotificationChannels.Email,
        string eventId = "evt-1"
    )
    {
        var result = await services
            .GetRequiredService<INotificationDispatcher>()
            .DispatchAsync(
                new NotificationRequest
                {
                    EventId = eventId,
                    NotificationType = "orders.shipped",
                    TemplateCode = "order_shipped",
                    TenantId = tenantId,
                    Reference = _Reference,
                    Channels = [channel],
                    Recipients = [new NotificationRecipient { Kind = "user", Id = "u-1" }],
                },
                AbortToken
            );

        return result.Entries.Should().ContainSingle().Subject;
    }

    private async Task<NotificationCallbackOutcome> _PostAsync(
        IServiceProvider services,
        NotificationDispatchEntry send,
        NotificationDeliveryStatus status,
        bool? isPermanent = null,
        string failureCode = "Permanent.General"
    )
    {
        services.GetRequiredService<StubVerifier>().Next = new NotificationCallbackEvent
        {
            CallbackToken = send.CallbackToken,
            DeliveryStatus = status,
            IsPermanent = isPermanent,
            OccurredAt = _BouncedAt,
            FailureCode = failureCode,
        };

        var result = await services
            .GetRequiredService<INotificationCallbackProcessor>()
            .ProcessAsync(
                new NotificationCallbackRequest { Provider = _Provider, Channel = NotificationChannels.Email },
                AbortToken
            );

        return result.Outcome;
    }

    private static JobWorkflowTestHarness _CreateJobsHarness(
        Action<HeadlessNotificationsSetupBuilder>? configure = null
    ) =>
        JobWorkflowTestHarness
            .Create()
            .ConfigureServices(services => _AddNotifications(services, setup =>
                {
                    setup.UseJobsDelivery();
                    configure?.Invoke(setup);
                }))
            .Build();

    private static ServiceProvider _BuildProvider(
        IJobScheduler scheduler,
        TimeProvider? clock = null,
        bool withHandler = true
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(clock ?? TimeProvider.System);
        services.AddSingleton(scheduler);
        _AddNotifications(services, static setup => setup.UseJobsDelivery(), withHandler);

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static void _AddNotifications(
        IServiceCollection services,
        Action<HeadlessNotificationsSetupBuilder> configure,
        bool withHandler = true
    )
    {
        services.AddSingleton<HandlerLog>();
        services.AddSingleton<StubVerifier>();
        services.AddSingleton<INotificationWebhookVerifier>(static provider =>
            provider.GetRequiredService<StubVerifier>()
        );
        services.AddHeadlessNotifications(setup =>
        {
            setup.UseInMemory();
            setup.Services.AddSingleton<INotificationRenderer>(
                new DelegateNotificationRenderer(
                    static (_, _) => ValueTask.FromResult(RenderedNotification.ForCustom("body"))
                )
            );
            setup.Services.AddSingleton<INotificationChannelSender>(
                new StubSender(NotificationChannels.Email, NotificationChannelSendResult.Sent("pm-1"))
            );

            // First, because the order of the calls must not matter.
            if (withHandler)
            {
                setup.UseDeliveryFailureHandler<RecordingHandler>();
            }

            configure(setup);
        });
    }

    private sealed record HandlerCall(NotificationDeliveryFailure Failure, string? TenantId);

    private sealed class HandlerLog
    {
        private readonly ConcurrentQueue<HandlerCall> _calls = new();
        private readonly TaskCompletionSource<HandlerCall> _first = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public IReadOnlyList<HandlerCall> Calls => [.. _calls];

        public Task<HandlerCall> FirstCall => _first.Task;

        public int FailuresLeft { get; set; }

        public void Add(HandlerCall call)
        {
            _calls.Enqueue(call);
            _first.TrySetResult(call);
        }
    }

    private sealed class RecordingHandler(HandlerLog log, ICurrentTenant currentTenant)
        : INotificationDeliveryFailureHandler
    {
        public ValueTask HandleAsync(NotificationDeliveryFailure failure, CancellationToken cancellationToken)
        {
            log.Add(new HandlerCall(failure, currentTenant.Id));

            return log.FailuresLeft-- > 0
                ? throw new InvalidOperationException("the handler's database is down")
                : ValueTask.CompletedTask;
        }
    }

    private sealed class OtherHandler : INotificationDeliveryFailureHandler
    {
        public ValueTask HandleAsync(NotificationDeliveryFailure failure, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }

    private sealed class StubSender(string channel, NotificationChannelSendResult result) : INotificationChannelSender
    {
        public string Channel => channel;

        public ValueTask<NotificationChannelSendResult> SendAsync(
            NotificationRenderContext context,
            RenderedNotification notification,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(result);
    }

    private sealed class StubVerifier : INotificationWebhookVerifier
    {
        public NotificationCallbackEvent? Next { get; set; }

        public string Provider => _Provider;

        public string Channel => NotificationChannels.Email;

        public ValueTask<NotificationWebhookVerificationResult> VerifyAndParseAsync(
            NotificationCallbackRequest request,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(NotificationWebhookVerificationResult.Verified([Next!]));
    }

    /// <summary>Keeps the failures queued as jobs, or refuses them while <see cref="Fails"/> is set.</summary>
    private sealed class StubScheduler
    {
        public StubScheduler()
        {
            Scheduler = Substitute.For<IJobScheduler>();
            Scheduler
                .EnqueueAsync(
                    Arg.Any<NotificationFailureMessage>(),
                    Arg.Any<JobOptions?>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(call =>
                {
                    Tries++;

                    if (Fails)
                    {
                        OnFailure?.Invoke();

                        throw new InvalidOperationException("the job store is down");
                    }

                    Failures.Add((call.Arg<NotificationFailureMessage>(), call.Arg<JobOptions?>()));

                    return Task.FromResult(Guid.CreateVersion7());
                });
        }

        public IJobScheduler Scheduler { get; }

        public bool Fails { get; set; }

        public int Tries { get; set; }

        public Action? OnFailure { get; set; }

        public List<(NotificationFailureMessage Message, JobOptions? Options)> Failures { get; } = [];
    }
}
