// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using System.Reflection;
using Headless.Messaging;
using Headless.Notifications;
using Headless.Notifications.Internal;
using Headless.Notifications.Testing;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>What happens to a send that never reached a provider when the ledger cannot record that.</summary>
public sealed class NotificationOutcomeWriteTests : TestBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_retry_a_send_when_the_ledger_first_fails_to_record_the_failed_preparation(bool writeLands)
    {
        await using var provider = _BuildProvider(TimeSpan.FromMinutes(2));
        var (executor, store) = _CreateExecutor(provider, writeLands);
        var sendId = await _InsertAsync(provider);

        var act = async () => await _ExecuteAsync(executor, sendId, AbortToken);

        // Only this exception makes the delivery run the send again.
        await act.Should().ThrowAsync<NotificationRetryableSendException>();
        store.Writes.Should().Be(2);
        var record = await _GetRecordAsync(provider, sendId);
        record.SendStatus.Should().Be(NotificationSendStatus.Retrying);
        record.FailureKind.Should().Be("PreparationFailed");
    }

    [Fact]
    public async Task should_write_the_outcome_once_more_when_the_host_stops_during_the_outage()
    {
        using var shutdown = new CancellationTokenSource();
        await using var provider = _BuildProvider(TimeSpan.FromMinutes(2));
        var (executor, store) = _CreateExecutor(provider, writeLands: false, onFailure: shutdown.Cancel);
        var sendId = await _InsertAsync(provider);

        var act = async () => await _ExecuteAsync(executor, sendId, shutdown.Token);

        await act.Should().ThrowAsync<NotificationRetryableSendException>();
        store.Writes.Should().Be(2);
        (await _GetRecordAsync(provider, sendId)).SendStatus.Should().Be(NotificationSendStatus.Retrying);
    }

    [Fact]
    public async Task should_not_try_the_write_again_when_the_lease_would_be_over()
    {
        // The shortest wait between two tries is one second, so this lease leaves no room for a second try.
        await using var provider = _BuildProvider(TimeSpan.FromSeconds(1));
        var (executor, store) = _CreateExecutor(provider, writeLands: false);
        var sendId = await _InsertAsync(provider);

        var act = async () => await _ExecuteAsync(executor, sendId, AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("ledger down");
        store.Writes.Should().Be(1);
    }

    [Fact]
    public async Task should_measure_no_delay_when_the_ledger_refuses_the_second_write_of_a_sent_outcome()
    {
        var clock = new FakeTimeProvider();
        var leaseDuration = TimeSpan.FromMinutes(2);
        await using var provider = _BuildProvider(leaseDuration, services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<INotificationChannelSender, AcceptingSender>();
            services.AddSingleton<INotificationRenderer>(
                new DelegateNotificationRenderer(
                    static (_, _) => ValueTask.FromResult(RenderedNotification.ForCustom("body"))
                )
            );
        });
        using var recorder = TelemetryRecorder.ForMeterFactory(
            provider.GetRequiredService<IMeterFactory>(),
            NotificationsDiagnostics.MeterName
        );
        // The lease ends on the ledger's clock between the two writes.
        var (executor, store) = _CreateExecutor(provider, writeLands: false, onFailure: () =>
            clock.Advance(leaseDuration + TimeSpan.FromSeconds(1))
        );
        var sendId = await _InsertAsync(provider);

        await _ExecuteAsync(executor, sendId, AbortToken);

        store.Writes.Should().Be(2);
        recorder.Of(NotificationsMetrics.SendAttemptsName).Should().BeEmpty();
        recorder.Of(NotificationsMetrics.SendDelayName).Should().BeEmpty();
    }

    private static ServiceProvider _BuildProvider(TimeSpan leaseDuration, Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<ICommittedQueue>());
        services.AddHeadlessNotifications(setup =>
        {
            setup.UseInMemory().UseMessagingDelivery();
            setup.ConfigureOptions(options => options.SendLeaseDuration = leaseDuration);
            setup.Services.AddSingleton<INotificationRenderer>(
                new DelegateNotificationRenderer((_, _) => throw new InvalidOperationException("database down"))
            );
        });
        configure?.Invoke(services);

        return services.BuildServiceProvider();
    }

    private static (NotificationSendExecutor Executor, FirstWriteFailsStore Store) _CreateExecutor(
        ServiceProvider provider,
        bool writeLands,
        Action? onFailure = null
    )
    {
        var store = DispatchProxy.Create<INotificationLedgerStore, FirstWriteFailsStore>();
        var control = (FirstWriteFailsStore)store;
        control.Inner = provider.GetRequiredService<INotificationLedgerStore>();
        control.WriteLands = writeLands;
        control.OnFailure = onFailure;

        return (ActivatorUtilities.CreateInstance<NotificationSendExecutor>(provider, store), control);
    }

    private async Task<Guid> _InsertAsync(ServiceProvider provider)
    {
        var sendId = Guid.CreateVersion7();
        await provider
            .GetRequiredService<INotificationLedgerStore>()
            .TryInsertAsync(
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
                },
                null,
                AbortToken
            );

        return sendId;
    }

    private static ValueTask _ExecuteAsync(
        NotificationSendExecutor executor,
        Guid sendId,
        CancellationToken cancellationToken
    ) => executor.ExecuteAsync(new NotificationDispatchMessage { SendId = sendId }, cancellationToken);

    private async Task<NotificationSendRecord> _GetRecordAsync(ServiceProvider provider, Guid sendId) =>
        (await provider.GetRequiredService<INotificationLedgerInspector>().GetByIdAsync(sendId, AbortToken))!;

    private sealed class AcceptingSender : INotificationChannelSender
    {
        public string Channel => NotificationChannels.Email;

        public ValueTask<NotificationChannelSendResult> SendAsync(
            NotificationRenderContext context,
            RenderedNotification notification,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(NotificationChannelSendResult.Sent("pm-1"));
    }

    /// <summary>Forwards every call, but reports the first outcome write as failed, whether or not it landed.</summary>
#pragma warning disable CA1852 // False positive: DispatchProxy.Create derives a type from this class at run time.
    internal class FirstWriteFailsStore : DispatchProxy
#pragma warning restore CA1852
    {
        public INotificationLedgerStore Inner { get; set; } = null!;

        public bool WriteLands { get; set; }

        public Action? OnFailure { get; set; }

        public int Writes { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (
                !string.Equals(
                    targetMethod!.Name,
                    nameof(INotificationLedgerStore.CompleteSendAsync),
                    StringComparison.Ordinal
                )
                || ++Writes > 1
            )
            {
                return targetMethod.Invoke(Inner, args);
            }

            return _FailAsync(targetMethod, args);
        }

        private async ValueTask<NotificationOutcomeWriteResult> _FailAsync(MethodInfo method, object?[]? args)
        {
            if (WriteLands)
            {
                await (ValueTask<NotificationOutcomeWriteResult>)method.Invoke(Inner, args)!;
            }

            OnFailure?.Invoke();

            throw new InvalidOperationException("ledger down");
        }
    }
}
