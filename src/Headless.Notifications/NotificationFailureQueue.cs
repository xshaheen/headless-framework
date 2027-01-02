// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.MultiTenancy;
using Headless.Notifications.Internal;
using Microsoft.Extensions.Logging;

namespace Headless.Notifications;

/// <summary>
/// Decides which outcomes are failures the application's handler hears about, and queues each one after the ledger
/// recorded it. Without a handler it raises and queues nothing.
/// </summary>
internal sealed class NotificationFailureQueue(
    INotificationLedgerStore store,
    INotificationDelivery delivery,
    ICurrentTenant currentTenant,
    TimeProvider timeProvider,
    ILogger<NotificationFailureQueue> logger,
    NotificationFailureHandlerRegistration? handler = null
)
{
    // The write that raised a failure is followed at once by its queueing. The sweep waits this long, so it does not
    // queue what another worker is queueing right now.
    private static readonly TimeSpan _SweepDelay = TimeSpan.FromMinutes(1);

    // While the queue's store is down, each try can last a full connection timeout. Without a limit, a full batch would
    // hold the sweep for many minutes, and its next runs, which end abandoned sends, would be skipped.
    private static readonly TimeSpan _MaxPassDuration = TimeSpan.FromSeconds(30);

    /// <summary>The failure a callback event reports, or <see langword="null"/> when the handler has no use for it.</summary>
    public NotificationFailureMark? Detect(NotificationCallbackEvent callbackEvent)
    {
        NotificationDeliveryFailureKind? kind = callbackEvent.DeliveryStatus switch
        {
            NotificationDeliveryStatus.Bounced when callbackEvent.IsPermanent is not false =>
                NotificationDeliveryFailureKind.HardBounce,
            NotificationDeliveryStatus.Complained => NotificationDeliveryFailureKind.Complaint,
            _ => null,
        };

        return handler is not null && kind is { } raised
            ? new NotificationFailureMark(raised, callbackEvent.OccurredAt ?? timeProvider.GetUtcNow())
            : null;
    }

    /// <summary>The failure that ends a send, or <see langword="null"/> when the handler has no use for it.</summary>
    /// <param name="result">The outcome of the attempt.</param>
    /// <param name="attemptStartedAt">When the attempt started, before the application looked up the token.</param>
    public NotificationFailureMark? Detect(NotificationChannelSendResult result, DateTimeOffset attemptStartedAt)
    {
        return
            handler is not null
            && result is { IsUnregisteredToken: true, Outcome: NotificationChannelSendOutcome.Failed }
            ? new NotificationFailureMark(NotificationDeliveryFailureKind.UnregisteredToken, attemptStartedAt)
            : null;
    }

    /// <summary>
    /// Queues a failure the ledger recorded. It never throws: when queueing fails, the ledger still has the failure and
    /// the sweep queues it, so a webhook that was already applied is not answered with an error.
    /// </summary>
    public async ValueTask<bool> EnqueueAsync(NotificationDeliveryFailure failure, CancellationToken cancellationToken)
    {
        // A webhook can arrive under a tenant of its own. The failure belongs to the send's.
        using var tenantScope = currentTenant.Change(NotificationFailureTenant.Of(failure));

        try
        {
            await delivery.EnqueueFailureAsync(new() { Failure = failure }, cancellationToken).ConfigureAwait(false);
            await store.ClearPendingFailureAsync(failure.SendId, failure.Kind, cancellationToken).ConfigureAwait(false);

            return true;
        }
        catch (Exception ex)
        {
            logger.LogFailureEnqueueFailed(ex, failure.Kind, failure.SendId, failure.Key.Channel);

            return false;
        }
    }

    /// <summary>Queues the failures whose first queueing failed or never ran.</summary>
    public async ValueTask EnqueuePendingAsync(int batchSize, CancellationToken cancellationToken)
    {
        if (handler is null)
        {
            return;
        }

        var sends = await store
            .ListPendingFailuresAsync(_SweepDelay, batchSize, cancellationToken)
            .ConfigureAwait(false);
        var startedAt = timeProvider.GetTimestamp();
        var queued = 0;

        foreach (var send in sends)
        {
            if (timeProvider.GetElapsedTime(startedAt) >= _MaxPassDuration)
            {
                break;
            }

            foreach (var kind in Enum.GetValues<NotificationDeliveryFailureKind>())
            {
                if ((send.Kinds & (int)kind) == 0)
                {
                    continue;
                }

                cancellationToken.ThrowIfCancellationRequested();

                var failure = new NotificationDeliveryFailure
                {
                    SendId = send.SendId,
                    Key = send.Key,
                    Kind = kind,
                    OccurredAt = send.OccurredAt,
                    FailureCode = _FindCode(send, kind),
                    Reference = send.Reference,
                };

                if (await EnqueueAsync(failure, cancellationToken).ConfigureAwait(false))
                {
                    queued++;
                }
            }
        }

        if (queued > 0)
        {
            logger.LogPendingFailuresQueued(queued);
        }
    }

    // The ledger keeps one delivery code, the one of the current status. A bounce that a complaint followed has lost its
    // own, and the complaint's would be wrong.
    private static string? _FindCode(NotificationPendingFailures send, NotificationDeliveryFailureKind kind)
    {
        return kind switch
        {
            NotificationDeliveryFailureKind.UnregisteredToken => send.FailureCode,
            NotificationDeliveryFailureKind.HardBounce when send.DeliveryStatus == NotificationDeliveryStatus.Bounced =>
                send.DeliveryFailureCode,
            NotificationDeliveryFailureKind.Complaint
                when send.DeliveryStatus == NotificationDeliveryStatus.Complained => send.DeliveryFailureCode,
            _ => null,
        };
    }
}

/// <summary>The application's handler type; registered only when the application chose one.</summary>
internal sealed record NotificationFailureHandlerRegistration(Type HandlerType);
