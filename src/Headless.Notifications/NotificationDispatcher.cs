// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Context;
using Headless.Messaging;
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
}

/// <summary>Enlisted <see cref="IUnitOfWorkNotifications"/> implementation backing <c>unit.Notifications</c>.</summary>
internal sealed class UnitOfWorkNotificationsFeature(INotificationLedgerStore store, NotificationDispatchCore core)
    : IUnitOfWorkNotifications
{
    private const string _ReplayPreventedReason =
        "A notification dispatch joined a unit of work that the EF save pipeline observes, and that save replays without re-running the code that wrote it. Dispatch from code that owns its unit (BeginAsync or RunAsync) to keep the save replayable.";

    internal const string Operation = "notification dispatch";

    public ValueTask<NotificationDispatchResult> DispatchAsync(
        IUnitOfWork unitOfWork,
        NotificationRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);

        if (unitOfWork.State != UnitOfWorkState.Active)
        {
            throw new InvalidOperationException(
                $"The unit of work is {unitOfWork.State}; a {Operation} needs a live transaction to join."
            );
        }

        store.ValidateEnlistment(unitOfWork);

        if (unitOfWork.Resource is { IsOwned: false })
        {
            unitOfWork.PreventRetry(_ReplayPreventedReason);
        }

        return core.DispatchAsync(request, unitOfWork, cancellationToken);
    }
}

/// <summary>
/// Shared dispatch logic backing both autonomous <see cref="INotificationDispatcher"/> and enlisted
/// <see cref="IUnitOfWorkNotifications"/> (<c>unit.Notifications</c>).
/// </summary>
internal sealed class NotificationDispatchCore(
    INotificationLedgerStore store,
    IServiceScopeFactory scopeFactory,
    NotificationRequestResolver resolver,
    IGuidGenerator guidGenerator,
    IEnumerable<INotificationSendObserver> observers,
    ILogger<NotificationDispatchCore> logger,
    IQueue? autonomousQueue = null
)
{
    public async ValueTask<NotificationDispatchResult> DispatchAsync(
        NotificationRequest request,
        IUnitOfWork? unitOfWork,
        CancellationToken cancellationToken
    )
    {
        NotificationRequestResolver.ValidateRequest(request);

        if (unitOfWork is null && autonomousQueue is null)
        {
            throw new InvalidOperationException(
                "No Headless Messaging IQueue is registered. Call AddHeadlessMessaging during startup so "
                    + "notification dispatches can enqueue delivery messages."
            );
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var channelPolicy = scope.ServiceProvider.GetRequiredService<INotificationChannelPolicy>();
        var recipientLocaleResolver = scope.ServiceProvider.GetService<IRecipientLocaleResolver>();

        var tenantId = resolver.ResolveTenantId(request.TenantId, nameof(request.TenantId));
        var publicTenantId = string.IsNullOrEmpty(tenantId) ? null : tenantId;
        var parametersJson = NotificationRequestResolver.SerializeParameters(request.Parameters);
        var candidateChannels = request.Channels ?? [];
        var requestLocale = request.Locale is not null
            ? NotificationRequestResolver.ValidateLocale(request.Locale, nameof(request.Locale))
            : null;
        var entries = new List<NotificationDispatchEntry>();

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
                TenantId = publicTenantId,
                EventId = request.EventId,
                NotificationType = request.NotificationType,
                TemplateCode = request.TemplateCode,
                Recipient = recipient,
                CandidateChannels = candidateChannels,
                IsCritical = request.IsCritical,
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

                if (!seenChannels.Add(decision.Channel))
                {
                    continue;
                }

                var sendId = guidGenerator.Create();
                var callbackToken = decision.IsAllowed ? resolver.CreateCallbackToken() : null;
                var denialReason = decision.IsAllowed
                    ? null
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
                    SendStatus = decision.IsAllowed ? NotificationSendStatus.Pending : NotificationSendStatus.Denied,
                    DenialReason = denialReason,
                    CallbackToken = callbackToken,
                    ExpiresAt = request.ExpiresAt,
                };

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

                if (!decision.IsAllowed)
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

                var message = new NotificationDispatchMessage
                {
                    SendId = sendId,
                    TenantId = publicTenantId,
                    EventId = request.EventId,
                    NotificationType = request.NotificationType,
                    TemplateCode = request.TemplateCode,
                    Channel = decision.Channel,
                    Recipient = recipient,
                    Locale = resolvedLocale,
                    ParametersJson = parametersJson,
                    CallbackToken = callbackToken,
                    SenderName = decision.SenderName,
                    Metadata = request.Metadata,
                };

                await _EnqueueAsync(message, request, unitOfWork, cancellationToken).ConfigureAwait(false);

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
            catch (Exception ex) when (ex is not OperationCanceledException)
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

    private async ValueTask _EnqueueAsync(
        NotificationDispatchMessage message,
        NotificationRequest request,
        IUnitOfWork? unitOfWork,
        CancellationToken cancellationToken
    )
    {
        if (unitOfWork is not null)
        {
            var outboxOptions = new OutboxOptions
            {
                MessageId = message.SendId.ToString("N"),
                CorrelationId = string.IsNullOrWhiteSpace(request.CorrelationId) ? null : request.CorrelationId,
                TenantId = string.IsNullOrWhiteSpace(message.TenantId) ? null : message.TenantId,
            };

            await unitOfWork.Outbox.EnqueueAsync(message, outboxOptions, cancellationToken).ConfigureAwait(false);

            return;
        }

        if (autonomousQueue is null)
        {
            throw new InvalidOperationException(
                "No Headless Messaging IQueue is registered. Call AddHeadlessMessaging during startup so "
                    + "notification dispatches can enqueue delivery messages."
            );
        }

        await autonomousQueue
            .EnqueueAsync(
                message,
                options =>
                {
                    options.WithMessageId(message.SendId.ToString("N"));

                    if (!string.IsNullOrWhiteSpace(request.CorrelationId))
                    {
                        options.WithCorrelationId(request.CorrelationId);
                    }

                    if (!string.IsNullOrWhiteSpace(message.TenantId))
                    {
                        options.WithTenantId(message.TenantId);
                    }
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }
}
