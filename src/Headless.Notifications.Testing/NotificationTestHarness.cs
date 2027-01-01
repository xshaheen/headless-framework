// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Notifications.Testing;

/// <summary>
/// Test harness for observing notification dispatches, send attempts, delivery callbacks, and send-ledger state per
/// recipient and channel.
/// </summary>
public sealed class NotificationTestHarness(INotificationLedgerInspector inspector) : INotificationSendObserver
{
    private readonly Lock _gate = new();
    private readonly List<RecordedNotificationDispatch> _dispatched = [];
    private readonly List<RecordedNotificationAttempt> _attempts = [];
    private readonly List<NotificationCallbackItemResult> _callbacks = [];
    private readonly List<NotificationSweepResult> _sweeps = [];
    private TaskCompletionSource _signal = _NewSignal();

    /// <summary>Gets a snapshot of all observed per-recipient, per-channel dispatches.</summary>
    public IReadOnlyList<RecordedNotificationDispatch> Dispatched
    {
        get
        {
            lock (_gate)
            {
                return [.. _dispatched];
            }
        }
    }

    /// <summary>Gets a snapshot of all observed send attempt completions.</summary>
    public IReadOnlyList<RecordedNotificationAttempt> Attempts
    {
        get
        {
            lock (_gate)
            {
                return [.. _attempts];
            }
        }
    }

    /// <summary>Gets a snapshot of all observed delivery-status callback applications.</summary>
    public IReadOnlyList<NotificationCallbackItemResult> Callbacks
    {
        get
        {
            lock (_gate)
            {
                return [.. _callbacks];
            }
        }
    }

    /// <summary>Gets a snapshot of all observed sweep runs.</summary>
    public IReadOnlyList<NotificationSweepResult> Sweeps
    {
        get
        {
            lock (_gate)
            {
                return [.. _sweeps];
            }
        }
    }

    /// <summary>Returns all observed dispatches for the specified recipient, optionally filtered by channel.</summary>
    public IReadOnlyList<RecordedNotificationDispatch> GetDispatchedFor(
        string recipientKind,
        string recipientId,
        string? channel = null
    )
    {
        Argument.IsNotNullOrWhiteSpace(recipientKind);
        Argument.IsNotNullOrWhiteSpace(recipientId);

        lock (_gate)
        {
            return
            [
                .. _dispatched.Where(entry =>
                    string.Equals(entry.RecipientKind, recipientKind, StringComparison.Ordinal)
                    && string.Equals(entry.RecipientId, recipientId, StringComparison.Ordinal)
                    && (channel is null || string.Equals(entry.Channel, channel, StringComparison.Ordinal))
                ),
            ];
        }
    }

    /// <summary>Returns all observed dispatches about the specified application record, resends included.</summary>
    public IReadOnlyList<RecordedNotificationDispatch> GetDispatchedFor(NotificationReference reference)
    {
        Argument.IsNotNull(reference);

        lock (_gate)
        {
            return [.. _dispatched.Where(entry => entry.Reference == reference)];
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when at least one dispatch matching the recipient, channel, and optional
    /// <paramref name="outcome"/> was observed.
    /// </summary>
    public bool WasDispatched(
        string recipientKind,
        string recipientId,
        string channel,
        NotificationDispatchOutcome? outcome = null
    )
    {
        Argument.IsNotNullOrWhiteSpace(recipientKind);
        Argument.IsNotNullOrWhiteSpace(recipientId);
        Argument.IsNotNullOrWhiteSpace(channel);

        lock (_gate)
        {
            return _dispatched.Exists(entry =>
                string.Equals(entry.RecipientKind, recipientKind, StringComparison.Ordinal)
                && string.Equals(entry.RecipientId, recipientId, StringComparison.Ordinal)
                && string.Equals(entry.Channel, channel, StringComparison.Ordinal)
                && (outcome is null || entry.Outcome == outcome.Value)
            );
        }
    }

    /// <summary>Reads the current send-ledger row by <paramref name="sendId"/>.</summary>
    public ValueTask<NotificationSendRecord?> GetLedgerRecordAsync(
        Guid sendId,
        CancellationToken cancellationToken = default
    )
    {
        return inspector.GetByIdAsync(sendId, cancellationToken);
    }

    /// <summary>Reads the current send-ledger row by natural key.</summary>
    public ValueTask<NotificationSendRecord?> GetLedgerRecordAsync(
        string? tenantId,
        string eventId,
        string channel,
        string recipientKind,
        string recipientId,
        CancellationToken cancellationToken = default
    )
    {
        return inspector.GetByKeyAsync(tenantId, eventId, channel, recipientKind, recipientId, cancellationToken);
    }

    /// <summary>
    /// Waits until the send-ledger row identified by <paramref name="sendId"/> reaches
    /// <paramref name="expectedStatus"/>, waking immediately on observer notifications rather than polling on a
    /// fixed delay.
    /// </summary>
    /// <exception cref="TimeoutException">The row did not reach <paramref name="expectedStatus"/> before <paramref name="timeout"/>.</exception>
    public async ValueTask<NotificationSendRecord> WaitForSendStatusAsync(
        Guid sendId,
        NotificationSendStatus expectedStatus,
        TimeSpan timeout,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotEmpty(sendId);
        Argument.IsPositiveOrZero(timeout);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        while (true)
        {
            Task nextSignal;

            lock (_gate)
            {
                nextSignal = _signal.Task;
            }

            var record = await inspector.GetByIdAsync(sendId, cancellationToken).ConfigureAwait(false);

            if (record is not null && record.SendStatus == expectedStatus)
            {
                return record;
            }

            if (timeout == TimeSpan.Zero)
            {
                throw new TimeoutException(
                    $"Notification send '{sendId}' did not reach status '{expectedStatus}' (current: '{record?.SendStatus.ToString() ?? "NotFound"}')."
                );
            }

            try
            {
                await nextSignal.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                var latest = await inspector.GetByIdAsync(sendId, cancellationToken).ConfigureAwait(false);

                if (latest is not null && latest.SendStatus == expectedStatus)
                {
                    return latest;
                }

                throw new TimeoutException(
                    $"Timed out after {timeout} waiting for notification send '{sendId}' to reach status '{expectedStatus}' (current: '{latest?.SendStatus.ToString() ?? "NotFound"}').",
                    ex
                );
            }
        }
    }

    /// <summary>Clears all captured harness observations (does not erase persisted ledger rows).</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _dispatched.Clear();
            _attempts.Clear();
            _callbacks.Clear();
            _sweeps.Clear();
        }
    }

    ValueTask INotificationSendObserver.OnDispatchedAsync(
        NotificationRequest request,
        NotificationDispatchResult result,
        CancellationToken cancellationToken
    )
    {
        lock (_gate)
        {
            foreach (var entry in result.Entries)
            {
                _dispatched.Add(
                    new RecordedNotificationDispatch
                    {
                        SendId = entry.SendId,
                        EventId = result.EventId,
                        NotificationType = request.NotificationType,
                        TemplateCode = request.TemplateCode,
                        Channel = entry.Channel,
                        RecipientKind = entry.RecipientKind,
                        RecipientId = entry.RecipientId,
                        Outcome = entry.Outcome,
                        DenialReason = entry.DenialReason,
                        CallbackToken = entry.CallbackToken,
                        Locale = entry.Locale,
                        Reference = request.Reference,
                    }
                );
            }

            _PulseLocked();
        }

        return ValueTask.CompletedTask;
    }

    ValueTask INotificationSendObserver.OnAttemptCompletedAsync(
        NotificationAttemptContext context,
        CancellationToken cancellationToken
    )
    {
        lock (_gate)
        {
            _attempts.Add(
                new RecordedNotificationAttempt
                {
                    SendId = context.SendId,
                    Key = context.Key,
                    Result = context.Result,
                    NotificationType = context.NotificationType,
                    AttemptCount = context.AttemptCount,
                    Reference = context.Reference,
                }
            );
            _PulseLocked();
        }

        return ValueTask.CompletedTask;
    }

    ValueTask INotificationSendObserver.OnDeliveryStatusUpdatedAsync(
        NotificationCallbackItemResult result,
        CancellationToken cancellationToken
    )
    {
        lock (_gate)
        {
            _callbacks.Add(result);
            _PulseLocked();
        }

        return ValueTask.CompletedTask;
    }

    ValueTask INotificationSendObserver.OnSweepCompletedAsync(
        NotificationSweepResult result,
        CancellationToken cancellationToken
    )
    {
        lock (_gate)
        {
            _sweeps.Add(result);
            _PulseLocked();
        }

        return ValueTask.CompletedTask;
    }

    private void _PulseLocked()
    {
        var previous = _signal;
        _signal = _NewSignal();
        previous.TrySetResult();
    }

    private static TaskCompletionSource _NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>Recorded dispatch observation for one <c>(event, recipient, channel)</c>.</summary>
public sealed record RecordedNotificationDispatch
{
    /// <summary>Gets the send-ledger row identifier, when created.</summary>
    public Guid? SendId { get; init; }

    /// <summary>Gets the logical event identifier.</summary>
    public required string EventId { get; init; }

    /// <summary>Gets the notification type identifier.</summary>
    public required string NotificationType { get; init; }

    /// <summary>Gets the template code.</summary>
    public required string TemplateCode { get; init; }

    /// <summary>Gets the target channel identifier.</summary>
    public required string Channel { get; init; }

    /// <summary>Gets the recipient kind.</summary>
    public required string RecipientKind { get; init; }

    /// <summary>Gets the recipient identifier.</summary>
    public required string RecipientId { get; init; }

    /// <summary>Gets the dispatch outcome.</summary>
    public required NotificationDispatchOutcome Outcome { get; init; }

    /// <summary>Gets the recorded denial reason when denied.</summary>
    public string? DenialReason { get; init; }

    /// <summary>Gets the generated callback token when enqueued.</summary>
    public string? CallbackToken { get; init; }

    /// <summary>Gets the resolved BCP-47 locale tag recorded for this send, when available.</summary>
    public string? Locale { get; init; }

    /// <summary>Gets the application record the request named, when any.</summary>
    public NotificationReference? Reference { get; init; }
}

/// <summary>Recorded send-attempt completion observation.</summary>
public sealed record RecordedNotificationAttempt
{
    /// <summary>Gets the send-ledger row identifier.</summary>
    public required Guid SendId { get; init; }

    /// <summary>Gets the natural send-ledger key.</summary>
    public required NotificationLedgerKey Key { get; init; }

    /// <summary>Gets the classified attempt result.</summary>
    public required NotificationChannelSendResult Result { get; init; }

    /// <summary>Gets the notification type of the send.</summary>
    public required string NotificationType { get; init; }

    /// <summary>
    /// Gets how many attempts have claimed the send, this one included. A send that expired before it was claimed
    /// reports only the earlier attempts.
    /// </summary>
    public required int AttemptCount { get; init; }

    /// <summary>Gets the application record the request named, when any.</summary>
    public NotificationReference? Reference { get; init; }
}

/// <summary>Inline delegate-based <see cref="INotificationRenderer"/> for tests.</summary>
public sealed class DelegateNotificationRenderer(
    Func<NotificationRenderContext, CancellationToken, ValueTask<RenderedNotification>> render
) : INotificationRenderer
{
    private readonly Func<NotificationRenderContext, CancellationToken, ValueTask<RenderedNotification>> _render =
        Argument.IsNotNull(render);

    public ValueTask<RenderedNotification> RenderAsync(
        NotificationRenderContext context,
        CancellationToken cancellationToken
    ) => _render(context, cancellationToken);
}

/// <summary>Inline delegate-based <see cref="INotificationRecipientResolver"/> for tests.</summary>
public sealed class DelegateNotificationRecipientResolver(
    Func<NotificationRecipientContext, CancellationToken, ValueTask<NotificationDestination?>> resolve
) : INotificationRecipientResolver
{
    private readonly Func<
        NotificationRecipientContext,
        CancellationToken,
        ValueTask<NotificationDestination?>
    > _resolve = Argument.IsNotNull(resolve);

    public ValueTask<NotificationDestination?> ResolveAsync(
        NotificationRecipientContext context,
        CancellationToken cancellationToken
    ) => _resolve(context, cancellationToken);
}

/// <summary>DI registration helpers for <see cref="NotificationTestHarness"/>.</summary>
public static class NotificationTestHarnessExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers <see cref="NotificationTestHarness"/> as a singleton and attaches it as an
        /// <see cref="INotificationSendObserver"/> so tests can assert dispatches and wait on send-ledger states.
        /// </summary>
        public IServiceCollection AddNotificationTestHarness()
        {
            Argument.IsNotNull(services);

            services.TryAddSingleton<NotificationTestHarness>();
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<INotificationSendObserver, NotificationTestHarness>(static sp =>
                    sp.GetRequiredService<NotificationTestHarness>()
                )
            );

            return services;
        }
    }
}
