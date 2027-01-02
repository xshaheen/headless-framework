// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Runtime.InteropServices;
using Headless.Checks;
using Headless.MultiTenancy;
using Headless.Notifications.Internal;
using Headless.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Headless.Notifications;

/// <summary>
/// Executes one claimed notification send: acquires a <c>FencedRows</c> (<c>LeaseTakeover.AfterSweep</c>) lease,
/// queues a send that is not due for its time, rechecks the policy when asked, resolves the destination, renders the
/// payload, invokes the matching <see cref="INotificationChannelSender"/> without holding a database connection, and
/// commits the generation-fenced outcome back to the ledger.
/// </summary>
internal sealed class NotificationSendExecutor(
    INotificationLedgerStore store,
    INotificationDelivery delivery,
    IServiceScopeFactory scopeFactory,
    NotificationFailureQueue failures,
    NotificationRequestResolver resolver,
    ICurrentTenant currentTenant,
    IGuidGenerator guidGenerator,
    TimeProvider timeProvider,
    IEnumerable<INotificationSendObserver> observers,
    NotificationsMetrics metrics,
    ILogger<NotificationSendExecutor> logger
)
{
    private const string _ChannelNotSelectedReason = "channel_not_selected";
    private const string _RecipientNotFoundReason = "recipient_not_found";
    private const string _MissingDestinationReason = "missing_destination";
    private const string _StaleLeaseReason = "stale_lease";

    // Bounded budget for settling Unknown/Retrying when the caller's token was already cancelled mid-flight, so the
    // ledger records the outcome immediately instead of waiting for the abandonment sweep.
    private static readonly TimeSpan _SettlementShutdownBudget = TimeSpan.FromSeconds(5);

    public ValueTask ExecuteAsync(NotificationDispatchMessage message, CancellationToken cancellationToken)
    {
        return ExecuteAsync(message, correlationId: null, cancellationToken);
    }

    /// <param name="message">The delivery.</param>
    /// <param name="correlationId">
    /// The delivery's correlation identifier, for a lane that does not carry it over when the send is queued again.
    /// </param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    public async ValueTask ExecuteAsync(
        NotificationDispatchMessage message,
        string? correlationId,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(message);

        // If already cancelled before touching the ledger, fail fast without claiming.
        cancellationToken.ThrowIfCancellationRequested();

        var leaseDuration = resolver.ResolveLeaseDuration();
        var holder = resolver.ResolveAttemptLeaseHolder(guidGenerator);

        var lease = new LeaseWindow(Stopwatch.GetTimestamp(), timeProvider.GetUtcNow(), leaseDuration);
        var claim = await _ClaimAsync(message.SendId, leaseDuration, holder, cancellationToken).ConfigureAwait(false);

        var claimedAt = Stopwatch.GetTimestamp();
        var channel = claim.Key?.Channel ?? string.Empty;

        switch (claim.Status)
        {
            case NotificationClaimStatus.AlreadyTerminal:
                logger.LogSendSkippedTerminal(message.SendId, channel, claim.CurrentSendStatus);
                return;

            case NotificationClaimStatus.Held:
                logger.LogSendSkippedHeld(message.SendId, channel);
                return;

            case NotificationClaimStatus.ExpiredLease:
                logger.LogSendSkippedExpiredLease(message.SendId, channel);
                return;

            case NotificationClaimStatus.ExpiredBeforeSend:
                logger.LogSendExpiredBeforeDelivery(message.SendId, channel);

                if (claim.Send is { } expired)
                {
                    await _NotifyAttemptCompletedAsync(
                            message.SendId,
                            expired,
                            claim.AttemptCount,
                            NotificationChannelSendResult.Fail(
                                "Expired",
                                "Notification expired before delivery was attempted."
                            ),
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                }

                return;

            case NotificationClaimStatus.NotFound:
                logger.LogSendRowNotFound(message.SendId);
                return;

            case NotificationClaimStatus.NotDue:
                // The store's clock judged the delivery early, so the wait counts from now: under a host clock that
                // runs ahead, the due time itself may already have passed here and the delivery would come straight
                // back.
                var arriveAt = timeProvider.GetUtcNow() + claim.DueIn;
                await _RequeueAsync(message, correlationId, arriveAt, cancellationToken).ConfigureAwait(false);
                logger.LogSendQueuedForDueTime(message.SendId, channel, arriveAt);
                return;

            case NotificationClaimStatus.Claimed:
                break;

            default:
                throw new InvalidOperationException($"Unsupported claim status '{claim.Status}'.");
        }

        var send = claim.Send ?? throw new InvalidOperationException($"Claim of send '{message.SendId}' has no row.");
        var publicTenantId = string.IsNullOrEmpty(send.Key.TenantId) ? null : send.Key.TenantId;

        // The ledger row owns the tenant, not the delivery that carried it, so the application's policy, resolver,
        // renderer, and sender read the same tenant's data under either delivery.
        using var tenantScope = currentTenant.Change(publicTenantId);
        await using var scope = scopeFactory.CreateAsyncScope();

        PreparedSend prepared;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            prepared = await _PrepareAsync(
                    message.SendId,
                    send,
                    publicTenantId,
                    scope.ServiceProvider,
                    cancellationToken
                )
                .ConfigureAwait(false);
            // One final check so an already-cancelled token never starts external I/O.
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await _ReleasePreSendCancellationAsync(message.SendId, claim, lease, send, cancellationToken)
                .ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            // Nothing has left the process, so a database or template-store outage is worth another attempt. The
            // ledger records the exception type only: application code may put an address in the message.
            logger.LogPreparationFailed(ex, message.SendId, send.Key.Channel, send.TemplateCode);

            if (cancellationToken.IsCancellationRequested)
            {
                // Drivers often report a cancelled call as their own exception. Settling with the cancelled token would
                // leave the lease active, and the sweep would call a send that never happened Unknown.
                await _ReleasePreSendCancellationAsync(message.SendId, claim, lease, send, cancellationToken)
                    .ConfigureAwait(false);

                throw new OperationCanceledException(
                    "The send was cancelled before the provider call.",
                    ex,
                    cancellationToken
                );
            }

            prepared = PreparedSend.Stop(
                NotificationChannelSendResult.Retry(
                    "PreparationFailed",
                    $"{ex.GetType().Name} before the provider call; the log has the details."
                )
            );
        }

        if (prepared.PostponedUntil is { } postponedUntil)
        {
            await _PostponeAsync(message, correlationId, claim, lease, send, postponedUntil, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (prepared.Stopped is { } stopped)
        {
            await _SettleAsync(message.SendId, claim, lease, send, stopped, sinceDue: null, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        // INVARIANT: once sender.SendAsync starts, the request may have left the process. Any cancellation, timeout,
        // or unexpected exception from here on MUST become Unknown and MUST NEVER be auto-retried.
        NotificationChannelSendResult sendResult;

        try
        {
            sendResult = await prepared
                .Sender!.SendAsync(prepared.Context!, prepared.Rendered!, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            logger.LogSendAmbiguousOutcome(ex, message.SendId, send.Key.Channel, "CancelledInFlight");
            sendResult = NotificationChannelSendResult.Unknown(
                "CancelledInFlight",
                "Send attempt was cancelled or timed out after the provider call started; outcome is unknown."
            );
        }
        catch (TimeoutException ex)
        {
            logger.LogSendAmbiguousOutcome(ex, message.SendId, send.Key.Channel, "Timeout");
            sendResult = _ThrownBySender("Timeout", ex);
        }
        catch (Exception ex)
        {
            logger.LogSendAmbiguousOutcome(ex, message.SendId, send.Key.Channel, ex.GetType().Name);
            sendResult = _ThrownBySender(ex.GetType().Name, ex);
        }

        // Taken before the ledger write, which can wait out a database outage long after the provider answered.
        TimeSpan? sinceDue =
            sendResult.Outcome == NotificationChannelSendOutcome.Sent
                ? claim.SinceDue + Stopwatch.GetElapsedTime(claimedAt)
                : null;

        await _SettleAsync(message.SendId, claim, lease, send, sendResult, sinceDue, cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask<NotificationClaimResult> _ClaimAsync(
        Guid sendId,
        TimeSpan leaseDuration,
        string holder,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await store
                .ClaimForSendAsync(sendId, leaseDuration, holder, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Drivers often report a cancelled call as their own exception.
            cancellationToken.ThrowIfCancellationRequested();

            throw new NotificationSendNotStartedException(sendId, "claiming it in the ledger", ex);
        }
    }

    private async ValueTask _RequeueAsync(
        NotificationDispatchMessage message,
        string? correlationId,
        DateTimeOffset scheduledAt,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await delivery.RequeueAsync(message, correlationId, scheduledAt, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();

            throw new NotificationSendNotStartedException(message.SendId, "queueing it for its due time", ex);
        }
    }

    /// <summary>
    /// Gives the send back before the provider call and queues it for <paramref name="dueAt"/>. The ledger comes first:
    /// if the process dies in between, this delivery comes back, finds the send not due, and queues it then.
    /// </summary>
    private async ValueTask _PostponeAsync(
        NotificationDispatchMessage message,
        string? correlationId,
        NotificationClaimResult claim,
        LeaseWindow lease,
        NotificationClaimedSend send,
        DateTimeOffset dueAt,
        CancellationToken cancellationToken
    )
    {
        using var settlement = new CancellationTokenSource();
        await using var budget = _StartSettlement(settlement, cancellationToken).ConfigureAwait(false);
        NotificationOutcomeWriteResult written;

        try
        {
            (written, _) = await _WriteWhileLeasedAsync(
                    message.SendId,
                    send.Key.Channel,
                    lease,
                    ct => store.PostponeSendAsync(message.SendId, claim.LeaseGeneration, dueAt, ct),
                    settlement,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // The write may have landed without its answer, and then only another delivery queues the send.
            throw new NotificationSendNotStartedException(message.SendId, "postponing it in the ledger", ex);
        }

        if (written.Cancelled)
        {
            logger.LogHeldSendCancelled(message.SendId, send.Key.Channel);
            return;
        }

        if (!written.Applied)
        {
            logger.LogOutcomeWriteRefused(message.SendId, send.Key.Channel, written.RefusalReason ?? _StaleLeaseReason);
            return;
        }

        await _RequeueAsync(message, correlationId, dueAt, settlement.Token).ConfigureAwait(false);
        logger.LogSendPostponed(message.SendId, send.Key.Channel, dueAt);
    }

    /// <summary>
    /// Runs everything the application decides before the provider call: whether the send may still happen, where it
    /// goes, and what it says.
    /// </summary>
    private async ValueTask<PreparedSend> _PrepareAsync(
        Guid sendId,
        NotificationClaimedSend send,
        string? tenantId,
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        var channel = send.Key.Channel;
        var options = resolver.CurrentOptions;
        var sendersByChannel = _BuildSenderMap(services.GetServices<INotificationChannelSender>());

        if (!sendersByChannel.TryGetValue(channel, out var sender))
        {
            return PreparedSend.Stop(
                NotificationChannelSendResult.Fail(
                    "ChannelSenderNotRegistered",
                    $"No INotificationChannelSender is registered for channel '{channel}'."
                )
            );
        }

        if (services.GetService<INotificationRenderer>() is not { } renderer)
        {
            return PreparedSend.Stop(
                NotificationChannelSendResult.Fail(
                    "RendererNotRegistered",
                    "No INotificationRenderer is registered to render notification payloads."
                )
            );
        }

        var recipient = new NotificationRecipient
        {
            Kind = send.Key.RecipientKind,
            Id = send.Key.RecipientId,
            Locale = send.Locale,
        };

        if (options.RecheckPolicyBeforeSend)
        {
            var policyContext = new NotificationChannelPolicyContext
            {
                SendId = sendId,
                TenantId = tenantId,
                EventId = send.Key.EventId,
                NotificationType = send.NotificationType,
                TemplateCode = send.TemplateCode,
                Recipient = recipient,
                CandidateChannels = [channel],
                IsCritical = send.IsCritical,
                Reference = send.Reference,
            };
            var decisions = await services
                .GetRequiredService<INotificationChannelPolicy>()
                .EvaluateAsync(policyContext, cancellationToken)
                .ConfigureAwait(false);
            var decision = decisions.FirstOrDefault(x => string.Equals(x.Channel, channel, StringComparison.Ordinal));

            if (decision is not { IsAllowed: true })
            {
                return PreparedSend.Stop(
                    NotificationChannelSendResult.Deny(decision?.DenialReason ?? _ChannelNotSelectedReason)
                );
            }

            var now = timeProvider.GetUtcNow();

            if (decision.PostponedUntil is { } until && until > now)
            {
                if (until >= send.ExpiresAt)
                {
                    return PreparedSend.Stop(
                        NotificationChannelSendResult.Deny(NotificationSendSchedule.PostponedPastExpiryReason)
                    );
                }

                if (NotificationSendSchedule.IsTooEarly(until - now))
                {
                    return PreparedSend.Postpone(until);
                }
            }
        }

        NotificationDestination? destination = null;

        if (services.GetService<INotificationRecipientResolver>() is { } recipientResolver)
        {
            var recipientContext = new NotificationRecipientContext
            {
                SendId = sendId,
                TenantId = tenantId,
                EventId = send.Key.EventId,
                NotificationType = send.NotificationType,
                Channel = channel,
                RecipientKind = recipient.Kind,
                RecipientId = recipient.Id,
                Reference = send.Reference,
            };
            destination = await recipientResolver
                .ResolveAsync(recipientContext, cancellationToken)
                .ConfigureAwait(false);

            if (destination is null)
            {
                return PreparedSend.Stop(NotificationChannelSendResult.Deny(_RecipientNotFoundReason));
            }

            if (_IsBuiltIn(sender) && !_HasBuiltInDestination(channel, destination))
            {
                return PreparedSend.Stop(NotificationChannelSendResult.Deny(_MissingDestinationReason));
            }
        }

        // Render inside the recorded recipient/request culture, which beats any publisher culture the delivery
        // restored. Without one, the ambient culture applies, then NotificationsOptions.DefaultLocale.
        var ambientLocale = CultureInfo.CurrentUICulture.Name;
        var overrideLocale =
            !string.IsNullOrWhiteSpace(send.Locale) ? send.Locale
            : string.IsNullOrEmpty(ambientLocale) && !string.IsNullOrWhiteSpace(options.DefaultLocale)
                ? options.DefaultLocale
            : null;

        var renderContext = new NotificationRenderContext
        {
            SendId = sendId,
            TenantId = tenantId,
            EventId = send.Key.EventId,
            NotificationType = send.NotificationType,
            TemplateCode = send.TemplateCode,
            Channel = channel,
            Recipient = recipient,
            Destination = destination,
            Locale = overrideLocale ?? (string.IsNullOrEmpty(ambientLocale) ? null : ambientLocale),
            CallbackToken = send.CallbackToken,
            CallbackUrl = resolver.BuildCallbackUrl(send.CallbackToken),
            SenderName = send.SenderName,
            Reference = send.Reference,
        };

        using var cultureScope = overrideLocale is not null ? CultureHelper.Use(overrideLocale) : null;
        var rendered = await renderer.RenderAsync(renderContext, cancellationToken).ConfigureAwait(false);

        if (
            sender is PushNotificationChannelSender
            && destination is not null
            && string.IsNullOrWhiteSpace(destination.PushToken)
            && string.IsNullOrWhiteSpace(rendered.PushClientIdentifier)
        )
        {
            return PreparedSend.Stop(NotificationChannelSendResult.Deny(_MissingDestinationReason));
        }

        return new PreparedSend(sender, renderContext, rendered);
    }

    private static bool _HasBuiltInDestination(string channel, NotificationDestination destination)
    {
        return channel switch
        {
            NotificationChannels.Email => !string.IsNullOrWhiteSpace(destination.Email),
            NotificationChannels.Sms => destination.Phone is not null,
            // Push is checked after rendering, because the renderer may supply the client identifier.
            _ => true,
        };
    }

    private async ValueTask _SettleAsync(
        Guid sendId,
        NotificationClaimResult claim,
        LeaseWindow lease,
        NotificationClaimedSend send,
        NotificationChannelSendResult result,
        TimeSpan? sinceDue,
        CancellationToken cancellationToken
    )
    {
        var canRetry =
            result.Outcome == NotificationChannelSendOutcome.Retrying
            && claim.AttemptCount < resolver.CurrentOptions.MaxAttempts;
        var isWaiting = await _FinishAsync(
                sendId,
                claim,
                lease,
                send,
                _ToStorable(result, resolver.CurrentOptions.StoreProviderErrorText),
                canRetry,
                sinceDue,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (canRetry && isWaiting)
        {
            throw new NotificationRetryableSendException(
                sendId,
                send.Key.Channel,
                result.FailureKind,
                _LimitRetryAfter(result.RetryAfter, resolver.CurrentOptions.AbandonmentTimeout, claim.ExpiresIn)
            );
        }
    }

    // The sweep fails a row that stays Retrying for the abandonment timeout or past its expiry, so a provider's wait takes
    // at most half of whichever comes first and leaves the other half for the queue to start the attempt.
    private static TimeSpan? _LimitRetryAfter(TimeSpan? retryAfter, TimeSpan abandonmentTimeout, TimeSpan? expiresIn)
    {
        var limit = (expiresIn < abandonmentTimeout ? expiresIn.Value : abandonmentTimeout) / 2;

        return retryAfter > limit ? limit : retryAfter;
    }

    private static NotificationChannelSendResult _ThrownBySender(string failureKind, Exception exception)
    {
        var type = exception.GetType().Name;

        return NotificationChannelSendResult.Unknown(
            failureKind,
            $"{type} after the provider call started; the log has the details.",
            providerErrorText: $"{type}: {exception.Message}"
        );
    }

    /// <summary>Applies the storage rules to a result before the ledger and the observers see it.</summary>
    private static NotificationChannelSendResult _ToStorable(
        NotificationChannelSendResult result,
        bool storeProviderErrorText
    )
    {
        var providerErrorText =
            storeProviderErrorText && !string.IsNullOrWhiteSpace(result.ProviderErrorText)
                ? result.ProviderErrorText
                : null;

        return result with
        {
            FailureCode = NotificationRequestResolver.NormalizeFailureCode(result.FailureCode),
            FailureError = providerErrorText ?? result.FailureError,
            ProviderErrorText = providerErrorText,
        };
    }

    /// <summary>
    /// Writes the outcome, trying again while the lease lasts: an outage that also fails this write would otherwise
    /// leave the lease active, and the sweep would call a send that never happened Unknown.
    /// </summary>
    /// <param name="sinceDue">How long the send took to reach the provider, for a sent outcome only.</param>
    /// <returns>
    /// Whether a released send may still wait for another delivery: <see langword="false"/> when the ledger refused the
    /// first write, or ended the send because its cancellation was asked for. A refusal after a failed write may mean
    /// that write landed, so it counts as waiting: asking for a redelivery is safe, because the claim decides again.
    /// </returns>
    private async ValueTask<bool> _FinishAsync(
        Guid sendId,
        NotificationClaimResult claim,
        LeaseWindow lease,
        NotificationClaimedSend send,
        NotificationChannelSendResult result,
        bool canRetry,
        TimeSpan? sinceDue,
        CancellationToken cancellationToken
    )
    {
        using var settlement = new CancellationTokenSource();
        await using var budget = _StartSettlement(settlement, cancellationToken).ConfigureAwait(false);
        var failure = failures.Detect(result, lease.StartedAt);
        var (writeResult, retried) = await _WriteWhileLeasedAsync(
                sendId,
                send.Key.Channel,
                lease,
                ct => store.CompleteSendAsync(sendId, claim.LeaseGeneration, result, canRetry, failure, ct),
                settlement,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (!writeResult.Applied)
        {
            logger.LogOutcomeWriteRefused(sendId, send.Key.Channel, writeResult.RefusalReason ?? _StaleLeaseReason);
            return retried;
        }

        var effectiveResult =
            result.Outcome == NotificationChannelSendOutcome.Retrying && !canRetry
                ? result with
                {
                    Outcome = NotificationChannelSendOutcome.Failed,
                }
                : result;

        if (sinceDue is { } delay)
        {
            metrics.Sent(send.Key.Channel, delay);
        }

        if (failure is { } mark)
        {
            await failures
                .EnqueueAsync(
                    new NotificationDeliveryFailure
                    {
                        SendId = sendId,
                        Key = send.Key,
                        Kind = mark.Kind,
                        OccurredAt = mark.OccurredAt,
                        FailureCode = result.FailureCode,
                        Reference = send.Reference,
                    },
                    settlement.Token
                )
                .ConfigureAwait(false);
        }

        await _NotifyAttemptCompletedAsync(sendId, send, claim.AttemptCount, effectiveResult, settlement.Token)
            .ConfigureAwait(false);

        if (writeResult.Cancelled)
        {
            logger.LogHeldSendCancelled(sendId, send.Key.Channel);
        }

        return !writeResult.Cancelled;
    }

    /// <summary>
    /// Gives <paramref name="settlement"/> a bounded budget once the caller's token is cancelled: a cancelled attempt
    /// still has an outcome, so writing it outlives that token.
    /// </summary>
    private static CancellationTokenRegistration _StartSettlement(
        CancellationTokenSource settlement,
        CancellationToken cancellationToken
    )
    {
        return cancellationToken.Register(() => settlement.CancelAfter(_SettlementShutdownBudget));
    }

    /// <summary>Runs a fenced write, trying again while the lease lasts.</summary>
    /// <returns>What the last write reported, and whether an earlier one failed and may have landed.</returns>
    private async ValueTask<(NotificationOutcomeWriteResult Result, bool Retried)> _WriteWhileLeasedAsync(
        Guid sendId,
        string channel,
        LeaseWindow lease,
        Func<CancellationToken, ValueTask<NotificationOutcomeWriteResult>> write,
        CancellationTokenSource settlement,
        CancellationToken cancellationToken
    )
    {
        var backoff = new ReconnectBackoff();
        var retried = false;

        while (true)
        {
            try
            {
                return (await write(settlement.Token).ConfigureAwait(false), retried);
            }
            catch (Exception ex) when (!settlement.IsCancellationRequested && lease.Outlasts(backoff.Delay))
            {
                logger.LogOutcomeWriteRetrying(ex, sendId, channel, backoff.Delay);
                retried = true;
            }

            // A host that stops during the wait gets its next try at once, while the budget lasts.
            await backoff
                .WaitAsync(cancellationToken.IsCancellationRequested ? settlement.Token : cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async ValueTask _NotifyAttemptCompletedAsync(
        Guid sendId,
        NotificationClaimedSend send,
        int attemptCount,
        NotificationChannelSendResult result,
        CancellationToken cancellationToken
    )
    {
        metrics.AttemptCompleted(send.Key.Channel, result);

        var context = new NotificationAttemptContext
        {
            SendId = sendId,
            Key = send.Key,
            NotificationType = send.NotificationType,
            AttemptCount = attemptCount,
            Result = result,
            Reference = send.Reference,
        };

        foreach (var observer in observers)
        {
            try
            {
                await observer.OnAttemptCompletedAsync(context, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogObserverFailed(
                    ex,
                    observer.GetType().Name,
                    nameof(INotificationSendObserver.OnAttemptCompletedAsync)
                );
            }
        }
    }

    private async ValueTask _ReleasePreSendCancellationAsync(
        Guid sendId,
        NotificationClaimResult claim,
        LeaseWindow lease,
        NotificationClaimedSend send,
        CancellationToken cancellationToken
    )
    {
        var cancelledBeforeSend = NotificationChannelSendResult.Retry(
            "CancelledBeforeSend",
            "Send attempt was cancelled before calling the provider."
        );
        await _FinishAsync(
                sendId,
                claim,
                lease,
                send,
                cancelledBeforeSend,
                canRetry: true,
                sinceDue: null,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>The claimed lease, measured from before the claim, so it never outlives the one on the ledger.</summary>
    [StructLayout(LayoutKind.Auto)]
    private readonly record struct LeaseWindow(long StartTimestamp, DateTimeOffset StartedAt, TimeSpan Duration)
    {
        public bool Outlasts(TimeSpan delay) => Stopwatch.GetElapsedTime(StartTimestamp) + delay < Duration;
    }

    /// <summary>
    /// What to send, the result that ends the attempt when <paramref name="Stopped"/> is set, or the time to try again
    /// at when <paramref name="PostponedUntil"/> is.
    /// </summary>
    private readonly record struct PreparedSend(
        INotificationChannelSender? Sender,
        NotificationRenderContext? Context,
        RenderedNotification? Rendered,
        NotificationChannelSendResult? Stopped = null,
        DateTimeOffset? PostponedUntil = null
    )
    {
        public static PreparedSend Stop(NotificationChannelSendResult result) =>
            new(Sender: null, Context: null, Rendered: null, Stopped: result);

        public static PreparedSend Postpone(DateTimeOffset until) =>
            new(Sender: null, Context: null, Rendered: null, PostponedUntil: until);
    }

    private static bool _IsBuiltIn(INotificationChannelSender sender) =>
        sender is EmailNotificationChannelSender or SmsNotificationChannelSender or PushNotificationChannelSender;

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
            if (_IsBuiltIn(sender))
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
