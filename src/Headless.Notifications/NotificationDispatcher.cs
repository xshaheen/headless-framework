// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Context;
using Headless.MultiTenancy;
using Headless.Notifications.Internal;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Headless.Notifications;

/// <summary>Autonomous <see cref="INotificationDispatcher"/> implementation.</summary>
internal sealed class NotificationDispatcher(NotificationDispatchCore core) : INotificationDispatcher
{
    public ValueTask<NotificationDispatchResult> DispatchAsync(
        NotificationRequest request,
        CancellationToken cancellationToken = default
    )
    {
        return core.DispatchAsync(request, unitOfWork: null, cancellationToken);
    }

    public ValueTask<NotificationCancelResult> CancelAsync(
        NotificationReference reference,
        CancellationToken cancellationToken = default
    )
    {
        return core.CancelAsync(reference, unitOfWork: null, cancellationToken);
    }
}

/// <summary>Enlisted <see cref="IUnitOfWorkNotifications"/> implementation backing <c>unit.Notifications</c>.</summary>
internal sealed class UnitOfWorkNotificationsFeature(INotificationLedgerStore store, NotificationDispatchCore core)
    : IUnitOfWorkNotifications
{
    internal const string ReplayPreventedReason =
        "A notification dispatch or cancellation joined a unit of work that the EF save pipeline observes, and that save replays without re-running the code that wrote it. Call it from code that owns its unit (a RunAsync block) to keep the save replayable.";

    internal const string Operation = "notification ledger write";

    public ValueTask<NotificationDispatchResult> DispatchAsync(
        IUnitOfWork unitOfWork,
        NotificationRequest request,
        CancellationToken cancellationToken = default
    )
    {
        _RequireEnlistable(unitOfWork);

        return core.DispatchAsync(request, unitOfWork, cancellationToken);
    }

    public ValueTask<NotificationCancelResult> CancelAsync(
        IUnitOfWork unitOfWork,
        NotificationReference reference,
        CancellationToken cancellationToken = default
    )
    {
        _RequireEnlistable(unitOfWork);

        return core.CancelAsync(reference, unitOfWork, cancellationToken);
    }

    private void _RequireEnlistable(IUnitOfWork unitOfWork)
    {
        Argument.IsNotNull(unitOfWork);

        if (unitOfWork.State != UnitOfWorkState.Active)
        {
            throw new InvalidOperationException(
                $"The unit of work is {unitOfWork.State}; a {Operation} needs a live transaction to join."
            );
        }

        store.ValidateEnlistment(unitOfWork);
    }
}

/// <summary>
/// Shared dispatch and cancellation logic backing both autonomous <see cref="INotificationDispatcher"/> and enlisted
/// <see cref="IUnitOfWorkNotifications"/> (<c>unit.Notifications</c>).
/// </summary>
internal sealed class NotificationDispatchCore(
    INotificationLedgerStore store,
    INotificationDelivery delivery,
    IServiceScopeFactory scopeFactory,
    NotificationRequestResolver resolver,
    ICurrentTenant currentTenant,
    IGuidGenerator guidGenerator,
    TimeProvider timeProvider,
    IEnumerable<INotificationSendObserver> observers,
    ILogger<NotificationDispatchCore> logger
)
{
    private static readonly TimeSpan _CompensationTimeout = TimeSpan.FromSeconds(5);

    public ValueTask<NotificationCancelResult> CancelAsync(
        NotificationReference reference,
        IUnitOfWork? unitOfWork,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(reference);
        NotificationRequestResolver.ValidateOptionalReference(reference, nameof(reference));
        var tenantId = resolver.ResolveTenantId(explicitTenantId: null);

        if (unitOfWork is { Resource.IsOwned: false })
        {
            unitOfWork.PreventRetry(UnitOfWorkNotificationsFeature.ReplayPreventedReason);
        }

        return store.CancelAsync(tenantId, reference, unitOfWork, cancellationToken);
    }

    public async ValueTask<NotificationDispatchResult> DispatchAsync(
        NotificationRequest request,
        IUnitOfWork? unitOfWork,
        CancellationToken cancellationToken
    )
    {
        NotificationRequestResolver.ValidateRequest(request);

        if (unitOfWork is null)
        {
            delivery.ValidateAutonomous();
        }

        var tenantId = resolver.ResolveTenantId(request.TenantId, nameof(request.TenantId));
        var publicTenantId = string.IsNullOrEmpty(tenantId) ? null : tenantId;

        // The application's policy and locale resolver read the notification's tenant here, as they do at send time, also
        // when the request names another tenant than the caller's.
        using var tenantScope = currentTenant.Change(publicTenantId);
        await using var scope = scopeFactory.CreateAsyncScope();
        var channelPolicy = scope.ServiceProvider.GetRequiredService<INotificationChannelPolicy>();
        var recipientLocaleResolver = scope.ServiceProvider.GetService<IRecipientLocaleResolver>();
        var correlationId = string.IsNullOrWhiteSpace(request.CorrelationId) ? null : request.CorrelationId;
        var candidateChannels = request.Channels ?? [];
        var requestLocale = request.Locale is not null
            ? NotificationRequestResolver.ValidateLocale(request.Locale, nameof(request.Locale))
            : null;
        var entries = new List<NotificationDispatchEntry>();
        var retryPrevented = false;
        var now = timeProvider.GetUtcNow();
        var plannedAt = request.SendAt > now ? request.SendAt : null;

        foreach (var recipient in request.Recipients)
        {
            // Precedence: NotificationRequest.Locale -> NotificationRecipient.Locale -> IRecipientLocaleResolver.
            // Leaving null when all three are unset lets ambient culture (or host DefaultLocale) apply at render time.
            var resolvedLocale = await _ResolveRecipientLocaleAsync(
                    recipientLocaleResolver,
                    requestLocale,
                    publicTenantId,
                    recipient,
                    cancellationToken
                )
                .ConfigureAwait(false);

            var policyContext = new NotificationChannelPolicyContext
            {
                UnitOfWork = unitOfWork,
                TenantId = publicTenantId,
                EventId = request.EventId,
                NotificationType = request.NotificationType,
                TemplateCode = request.TemplateCode,
                Recipient = recipient,
                CandidateChannels = candidateChannels,
                IsCritical = request.IsCritical,
                SendAt = plannedAt,
                Reference = request.Reference,
                Metadata = request.Metadata,
            };

            var decisions = await channelPolicy.EvaluateAsync(policyContext, cancellationToken).ConfigureAwait(false);

            var seenChannels = new HashSet<string>(StringComparer.Ordinal);

            foreach (var decision in decisions)
            {
                NotificationRequestResolver.ValidateKey(
                    decision.Channel,
                    NotificationFieldLimits.ChannelMaxLength,
                    nameof(decision.Channel)
                );

                // A blank name, such as an unset setting, means the default sender, as it does to the built-in senders.
                var senderName = string.IsNullOrWhiteSpace(decision.SenderName) ? null : decision.SenderName;
                NotificationRequestResolver.ValidateOptionalKey(
                    senderName,
                    NotificationFieldLimits.SenderNameMaxLength,
                    nameof(decision.SenderName)
                );

                if (!seenChannels.Add(decision.Channel))
                {
                    continue;
                }

                var sendId = guidGenerator.Create();
                var postponedUntil = decision.PostponedUntil > now ? decision.PostponedUntil : null;
                var dueAt = plannedAt is null || postponedUntil > plannedAt ? postponedUntil : plannedAt;
                var isPostponedPastExpiry = decision.IsAllowed && postponedUntil >= request.ExpiresAt;
                var isAllowed = decision.IsAllowed && !isPostponedPastExpiry;
                var callbackToken = isAllowed ? resolver.CreateCallbackToken() : null;
                var denialReason =
                    isAllowed ? null
                    : isPostponedPastExpiry ? NotificationSendSchedule.PostponedPastExpiryReason
                    : NotificationRequestResolver.Truncate(
                        decision.DenialReason ?? "denied",
                        NotificationFieldLimits.DenialReasonMaxLength
                    );

                var insert = new NotificationLedgerInsertRequest
                {
                    Id = sendId,
                    Key = new NotificationLedgerKey
                    {
                        TenantId = tenantId,
                        EventId = request.EventId,
                        Channel = decision.Channel,
                        RecipientKind = recipient.Kind,
                        RecipientId = recipient.Id,
                    },
                    NotificationType = request.NotificationType,
                    TemplateCode = request.TemplateCode,
                    Locale = resolvedLocale,
                    SenderName = senderName,
                    IsCritical = request.IsCritical,
                    SendStatus = isAllowed ? NotificationSendStatus.Pending : NotificationSendStatus.Denied,
                    DenialReason = denialReason,
                    CallbackToken = callbackToken,
                    DueAt = isAllowed ? dueAt : null,
                    ExpiresAt = request.ExpiresAt,
                    Reference = request.Reference,
                };

                // Mark observed units non-retryable only once validation passed and a ledger write is about to run,
                // so a refused call leaves the unit retryable.
                if (!retryPrevented && unitOfWork is { Resource.IsOwned: false })
                {
                    unitOfWork.PreventRetry(UnitOfWorkNotificationsFeature.ReplayPreventedReason);
                    retryPrevented = true;
                }

                var insertResult = await store
                    .TryInsertAsync(insert, unitOfWork, cancellationToken)
                    .ConfigureAwait(false);

                if (!insertResult.Inserted)
                {
                    entries.Add(
                        new NotificationDispatchEntry
                        {
                            SendId = insertResult.SendId,
                            Channel = decision.Channel,
                            RecipientKind = recipient.Kind,
                            RecipientId = recipient.Id,
                            Outcome = NotificationDispatchOutcome.Duplicate,
                            Locale = resolvedLocale,
                        }
                    );
                    continue;
                }

                if (!isAllowed)
                {
                    entries.Add(
                        new NotificationDispatchEntry
                        {
                            SendId = sendId,
                            Channel = decision.Channel,
                            RecipientKind = recipient.Kind,
                            RecipientId = recipient.Id,
                            Outcome = NotificationDispatchOutcome.Denied,
                            DenialReason = denialReason,
                            Locale = resolvedLocale,
                        }
                    );
                    continue;
                }

                var message = new NotificationDispatchMessage { SendId = sendId, TenantId = publicTenantId };

                try
                {
                    await delivery
                        .EnqueueAsync(message, correlationId, dueAt, unitOfWork, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch when (unitOfWork is null)
                {
                    // Autonomous dispatch commits the ledger row before enqueueing. Remove the still-unclaimed
                    // Pending row so retrying with the same EventId succeeds instead of returning Duplicate.
                    await _CompensateUnclaimedInsertAsync(sendId, decision.Channel).ConfigureAwait(false);
                    throw;
                }

                entries.Add(
                    new NotificationDispatchEntry
                    {
                        SendId = sendId,
                        Channel = decision.Channel,
                        RecipientKind = recipient.Kind,
                        RecipientId = recipient.Id,
                        Outcome = NotificationDispatchOutcome.Enqueued,
                        CallbackToken = callbackToken,
                        Locale = resolvedLocale,
                    }
                );
            }
        }

        var result = new NotificationDispatchResult { EventId = request.EventId, Entries = entries };

        if (unitOfWork is not null)
        {
            unitOfWork.OnCompleted(() => _NotifyDispatchedAsync(request, result, CancellationToken.None));
        }
        else
        {
            await _NotifyDispatchedAsync(request, result, cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    private async ValueTask _CompensateUnclaimedInsertAsync(Guid sendId, string channel)
    {
        try
        {
            using var cts = new CancellationTokenSource(_CompensationTimeout);
            _ = await store.TryDeleteUnclaimedPendingAsync(sendId, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogAutonomousEnqueueCompensationFailed(ex, sendId, channel);
        }
    }

    private async ValueTask _NotifyDispatchedAsync(
        NotificationRequest request,
        NotificationDispatchResult result,
        CancellationToken cancellationToken
    )
    {
        foreach (var observer in observers)
        {
            try
            {
                await observer.OnDispatchedAsync(request, result, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogObserverFailed(
                    ex,
                    observer.GetType().Name,
                    nameof(INotificationSendObserver.OnDispatchedAsync)
                );
            }
        }
    }

    private static async ValueTask<string?> _ResolveRecipientLocaleAsync(
        IRecipientLocaleResolver? recipientLocaleResolver,
        string? requestLocale,
        string? tenantId,
        NotificationRecipient recipient,
        CancellationToken cancellationToken
    )
    {
        if (requestLocale is not null)
        {
            return requestLocale;
        }

        if (recipient.Locale is not null)
        {
            return NotificationRequestResolver.ValidateLocale(recipient.Locale, nameof(recipient.Locale));
        }

        if (recipientLocaleResolver is null)
        {
            return null;
        }

        var resolved = await recipientLocaleResolver
            .ResolveAsync(
                new RecipientLocaleContext
                {
                    TenantId = tenantId,
                    RecipientKind = recipient.Kind,
                    RecipientId = recipient.Id,
                    Metadata = recipient.Metadata,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (resolved is null || string.IsNullOrWhiteSpace(resolved.Name))
        {
            return null;
        }

        return NotificationRequestResolver.ValidateLocale(resolved.Name, nameof(recipientLocaleResolver));
    }
}
