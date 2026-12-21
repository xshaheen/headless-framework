// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Notifications.Internal;
using Headless.Serializer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Headless.Notifications;

/// <summary>
/// Executes one claimed notification send: acquires a <c>FencedRows</c> (<c>LeaseTakeover.AfterSweep</c>) lease,
/// renders the payload, invokes the matching <see cref="INotificationChannelSender"/> without holding a database
/// connection, and commits the generation-fenced outcome back to the ledger.
/// </summary>
internal sealed class NotificationSendExecutor(
    INotificationLedgerStore store,
    IServiceScopeFactory scopeFactory,
    NotificationRequestResolver resolver,
    IGuidGenerator guidGenerator,
    IEnumerable<INotificationSendObserver> observers,
    ILogger<NotificationSendExecutor> logger
)
{
    // Bounded budget for settling Unknown/Retrying when the caller's token was already cancelled mid-flight, so the
    // ledger records the outcome immediately instead of waiting for the abandonment sweep.
    private static readonly TimeSpan _SettlementShutdownBudget = TimeSpan.FromSeconds(5);

    public async ValueTask ExecuteAsync(NotificationDispatchMessage message, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(message);

        // If already cancelled before touching the ledger, fail fast without claiming.
        cancellationToken.ThrowIfCancellationRequested();

        var leaseDuration = resolver.ResolveLeaseDuration();
        var holder = resolver.ResolveAttemptLeaseHolder(guidGenerator);
        var maxAttempts = resolver.CurrentOptions.MaxAttempts;

        var claim = await store
            .ClaimForSendAsync(message.SendId, leaseDuration, holder, cancellationToken)
            .ConfigureAwait(false);

        switch (claim.Status)
        {
            case NotificationClaimStatus.AlreadyTerminal:
                logger.LogSendSkippedTerminal(message.SendId, message.Channel, claim.CurrentSendStatus);
                return;

            case NotificationClaimStatus.Held:
                logger.LogSendSkippedHeld(message.SendId, message.Channel);
                return;

            case NotificationClaimStatus.ExpiredLease:
                logger.LogSendSkippedExpiredLease(message.SendId, message.Channel);
                return;

            case NotificationClaimStatus.ExpiredBeforeSend:
                logger.LogSendExpiredBeforeDelivery(message.SendId, message.Channel);
                return;

            case NotificationClaimStatus.NotFound:
                logger.LogSendRowNotFound(message.SendId, message.Channel);
                return;

            case NotificationClaimStatus.Claimed:
                break;

            default:
                throw new InvalidOperationException($"Unsupported claim status '{claim.Status}'.");
        }

        var ledgerKey = claim.Key
            ?? new NotificationLedgerKey
            {
                TenantId = message.TenantId ?? string.Empty,
                EventId = message.EventId,
                Channel = message.Channel,
                RecipientKind = message.Recipient.Kind,
                RecipientId = message.Recipient.Id,
            };

        await using var scope = scopeFactory.CreateAsyncScope();
        var sendersByChannel = _BuildSenderMap(scope.ServiceProvider.GetServices<INotificationChannelSender>());
        var renderer = scope.ServiceProvider.GetService<INotificationRenderer>();

        // Pre-send validation: missing channel sender or missing renderer never called a provider -> permanent Failed.
        if (!sendersByChannel.TryGetValue(message.Channel, out var sender))
        {
            var missingSender = NotificationChannelSendResult.Fail(
                "ChannelSenderNotRegistered",
                $"No INotificationChannelSender is registered for channel '{message.Channel}'."
            );
            await _FinishAsync(
                    message.SendId,
                    claim.LeaseGeneration,
                    ledgerKey,
                    missingSender,
                    canRetry: false,
                    cancellationToken
                )
                .ConfigureAwait(false);
            return;
        }

        if (renderer is null)
        {
            var missingRenderer = NotificationChannelSendResult.Fail(
                "RendererNotRegistered",
                "No INotificationRenderer is registered to render notification payloads."
            );
            await _FinishAsync(
                    message.SendId,
                    claim.LeaseGeneration,
                    ledgerKey,
                    missingRenderer,
                    canRetry: false,
                    cancellationToken
                )
                .ConfigureAwait(false);
            return;
        }

        // Apply the resolved recipient/request culture scope around rendering so composition runs in the recipient's
        // language (beating any publisher ambient culture restored by Messaging). Fall back to ambient culture when
        // message.Locale is null, or NotificationsOptions.DefaultLocale if ambient culture is invariant.
        var options = resolver.CurrentOptions;
        var overrideLocale = message.Locale;

        if (
            string.IsNullOrWhiteSpace(overrideLocale)
            && string.IsNullOrEmpty(CultureInfo.CurrentUICulture.Name)
            && !string.IsNullOrWhiteSpace(options.DefaultLocale)
        )
        {
            overrideLocale = options.DefaultLocale;
        }

        var effectiveLocale =
            !string.IsNullOrWhiteSpace(overrideLocale) ? overrideLocale
            : !string.IsNullOrEmpty(CultureInfo.CurrentUICulture.Name) ? CultureInfo.CurrentUICulture.Name
            : null;

        var renderContext = new NotificationRenderContext
        {
            SendId = message.SendId,
            TenantId = message.TenantId,
            EventId = message.EventId,
            NotificationType = message.NotificationType,
            TemplateCode = message.TemplateCode,
            Channel = message.Channel,
            Recipient = message.Recipient,
            Locale = effectiveLocale,
            Parameters = NotificationRequestResolver.DeserializeParameters(message.ParametersJson),
            CallbackToken = message.CallbackToken,
            CallbackUrl = resolver.BuildCallbackUrl(message.CallbackToken),
            SenderName = message.SenderName,
            Metadata = message.Metadata,
            ParameterSerializerOptions = JsonConstants.DefaultStorageJsonOptions,
        };

        // Render runs before the provider call. A cancellation here means nothing left the process, so releasing the
        // lease as Retrying is safe even on the final configured attempt. Any other renderer exception is treated as a
        // permanent template/render failure.
        RenderedNotification rendered;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var cultureScope = !string.IsNullOrWhiteSpace(overrideLocale)
                ? CultureHelper.Use(overrideLocale)
                : null;

            rendered = await renderer.RenderAsync(renderContext, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await _ReleasePreSendCancellationAsync(message.SendId, claim.LeaseGeneration, ledgerKey)
                .ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogRenderFailed(ex, message.SendId, message.Channel, message.TemplateCode);
            var renderFailed = NotificationChannelSendResult.Fail("RenderFailed", $"{ex.GetType().Name}: {ex.Message}");
            await _FinishAsync(
                    message.SendId,
                    claim.LeaseGeneration,
                    ledgerKey,
                    renderFailed,
                    canRetry: false,
                    cancellationToken
                )
                .ConfigureAwait(false);
            return;
        }

        // Check one final time before calling the provider so an already-cancelled token never starts external I/O.
        if (cancellationToken.IsCancellationRequested)
        {
            await _ReleasePreSendCancellationAsync(message.SendId, claim.LeaseGeneration, ledgerKey)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }

        // INVARIANT: once sender.SendAsync starts, the request may have left the process. Any cancellation, timeout,
        // or unexpected exception from here on MUST become Unknown and MUST NEVER be auto-retried.
        NotificationChannelSendResult sendResult;
        var cancelledDuringSend = false;

        try
        {
            sendResult = await sender.SendAsync(renderContext, rendered, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            cancelledDuringSend = true;
            logger.LogSendAmbiguousOutcome(ex, message.SendId, message.Channel, "CancelledInFlight");
            sendResult = NotificationChannelSendResult.Unknown(
                "CancelledInFlight",
                "Send attempt was cancelled or timed out after the provider call started; outcome is unknown."
            );
        }
        catch (TimeoutException ex)
        {
            logger.LogSendAmbiguousOutcome(ex, message.SendId, message.Channel, "Timeout");
            sendResult = NotificationChannelSendResult.Unknown("Timeout", $"{ex.GetType().Name}: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogSendAmbiguousOutcome(ex, message.SendId, message.Channel, ex.GetType().Name);
            sendResult = NotificationChannelSendResult.Unknown(ex.GetType().Name, $"{ex.GetType().Name}: {ex.Message}");
        }

        var canRetry =
            sendResult.Outcome == NotificationChannelSendOutcome.Retrying && claim.AttemptCount < maxAttempts;

        // If the attempt was cancelled mid-send, commit Unknown under a bounded non-cancelled token so the row does
        // not remain Pending/Active until the abandonment sweep runs.
        CancellationToken settleToken = cancellationToken;
        CancellationTokenSource? boundedCts = null;

        if (cancelledDuringSend || cancellationToken.IsCancellationRequested)
        {
            boundedCts = new CancellationTokenSource(_SettlementShutdownBudget);
            settleToken = boundedCts.Token;
        }

        NotificationOutcomeWriteResult writeResult;

        try
        {
            writeResult = await _FinishAsync(
                    message.SendId,
                    claim.LeaseGeneration,
                    ledgerKey,
                    sendResult,
                    canRetry,
                    settleToken
                )
                .ConfigureAwait(false);
        }
        finally
        {
            boundedCts?.Dispose();
        }

        if (canRetry && writeResult.Applied)
        {
            throw new NotificationRetryableSendException(message.SendId, message.Channel, sendResult.FailureKind);
        }
    }

    private async ValueTask<NotificationOutcomeWriteResult> _FinishAsync(
        Guid sendId,
        long leaseGeneration,
        NotificationLedgerKey key,
        NotificationChannelSendResult result,
        bool canRetry,
        CancellationToken cancellationToken
    )
    {
        var writeResult = await store
            .CompleteSendAsync(sendId, leaseGeneration, result, canRetry, cancellationToken)
            .ConfigureAwait(false);

        if (!writeResult.Applied)
        {
            logger.LogOutcomeWriteRefused(sendId, key.Channel, writeResult.RefusalReason ?? "stale_lease");
            return writeResult;
        }

        var effectiveResult =
            result.Outcome == NotificationChannelSendOutcome.Retrying && !canRetry
                ? NotificationChannelSendResult.Fail(
                    result.FailureKind ?? "RetriesExhausted",
                    result.FailureError ?? "Notification send exhausted maximum retry attempts."
                )
                : result;

        foreach (var observer in observers)
        {
            try
            {
                await observer
                    .OnAttemptCompletedAsync(sendId, key, effectiveResult, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogObserverFailed(
                    ex,
                    observer.GetType().Name,
                    nameof(INotificationSendObserver.OnAttemptCompletedAsync)
                );
            }
        }

        return writeResult;
    }

    private async ValueTask _ReleasePreSendCancellationAsync(
        Guid sendId,
        long leaseGeneration,
        NotificationLedgerKey ledgerKey
    )
    {
        var cancelledBeforeSend = NotificationChannelSendResult.Retry(
            "CancelledBeforeSend",
            "Send attempt was cancelled before calling the provider."
        );
        using var shutdownCts = new CancellationTokenSource(_SettlementShutdownBudget);
        await _FinishAsync(sendId, leaseGeneration, ledgerKey, cancelledBeforeSend, canRetry: true, shutdownCts.Token)
            .ConfigureAwait(false);
    }

    private static Dictionary<string, INotificationChannelSender> _BuildSenderMap(
        IEnumerable<INotificationChannelSender> senders
    )
    {
        // Application-registered senders beat built-in channel senders regardless of DI registration order; among
        // custom senders for the same channel, the last registration wins.
        var map = new Dictionary<string, INotificationChannelSender>(StringComparer.Ordinal);
        var custom = new Dictionary<string, INotificationChannelSender>(StringComparer.Ordinal);

        foreach (var sender in senders)
        {
            if (
                sender
                is EmailNotificationChannelSender
                    or SmsNotificationChannelSender
                    or PushNotificationChannelSender
            )
            {
                map[sender.Channel] = sender;
            }
            else
            {
                custom[sender.Channel] = sender;
            }
        }

        foreach (var (channel, sender) in custom)
        {
            map[channel] = sender;
        }

        return map;
    }
}
