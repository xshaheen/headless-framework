// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Notifications.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Headless.Notifications;

/// <summary>
/// Default HTTP-agnostic delivery-status callback processor: looks up the registered
/// <see cref="INotificationWebhookVerifier"/> for <c>(provider, channel)</c>, verifies the signature, validates all
/// parsed events before mutating the ledger, and applies each event monotonically and idempotently.
/// </summary>
internal sealed class NotificationCallbackProcessor(
    INotificationLedgerStore store,
    NotificationRequestResolver resolver,
    IServiceScopeFactory scopeFactory,
    IEnumerable<INotificationSendObserver> observers,
    NotificationFailureQueue failures,
    NotificationsMetrics metrics,
    ILogger<NotificationCallbackProcessor> logger
) : INotificationCallbackProcessor
{
    public async ValueTask<NotificationCallbackResult> ProcessAsync(
        NotificationCallbackRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        Argument.IsNotNullOrWhiteSpace(request.Provider, paramName: nameof(request));
        Argument.IsNotNullOrWhiteSpace(request.Channel, paramName: nameof(request));

        if (!NotificationRequestResolver.IsValidPortableKey(request.Channel, NotificationFieldLimits.ChannelMaxLength))
        {
            logger.LogCallbackRejected(request.Provider, request.Channel, NotificationCallbackOutcome.MalformedPayload);

            return new NotificationCallbackResult
            {
                Outcome = NotificationCallbackOutcome.MalformedPayload,
                FailureReason = "Channel identifier is not a valid portable key.",
            };
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var verifiers = _BuildVerifierMap(scope.ServiceProvider.GetServices<INotificationWebhookVerifier>());

        if (!verifiers.TryGetValue((request.Provider, request.Channel), out var verifier))
        {
            logger.LogCallbackUnknownProvider(request.Provider, request.Channel);

            return new NotificationCallbackResult
            {
                Outcome = NotificationCallbackOutcome.UnknownProvider,
                FailureReason =
                    $"No webhook verifier is registered for provider '{request.Provider}' on channel '{request.Channel}'.",
            };
        }

        if (!NotificationRequestResolver.IsValidPortableKey(verifier.Channel, NotificationFieldLimits.ChannelMaxLength))
        {
            throw new InvalidOperationException(
                $"Registered webhook verifier '{verifier.GetType().Name}' returned an invalid channel key."
            );
        }

        if (string.IsNullOrWhiteSpace(request.CallbackToken))
        {
            request = request with { CallbackToken = resolver.FindCallbackToken(request.QueryParameters) };
        }

        var verification = await verifier.VerifyAndParseAsync(request, cancellationToken).ConfigureAwait(false);

        if (!verification.IsValid)
        {
            var outcome = verification.Status switch
            {
                NotificationWebhookVerificationStatus.InvalidSignature => NotificationCallbackOutcome.InvalidSignature,
                NotificationWebhookVerificationStatus.Unavailable => NotificationCallbackOutcome.Unavailable,
                _ => NotificationCallbackOutcome.MalformedPayload,
            };

            logger.LogCallbackRejected(request.Provider, verifier.Channel, outcome);

            return new NotificationCallbackResult { Outcome = outcome, FailureReason = verification.FailureReason };
        }

        if (verification.Events.Count == 0)
        {
            return new NotificationCallbackResult
            {
                Outcome = NotificationCallbackOutcome.AlreadyAtOrBeyond,
                Items = [],
            };
        }

        // Pre-pass validation: validate every event and its portable key fields before applying any mutation so a
        // malformed event later in a batch never leaves earlier events partially committed.
        var validatedEvents = new List<NotificationCallbackEvent>(verification.Events.Count);

        foreach (var rawEvent in verification.Events)
        {
            if (rawEvent is null || !Enum.IsDefined(rawEvent.DeliveryStatus))
            {
                logger.LogCallbackRejected(
                    request.Provider,
                    verifier.Channel,
                    NotificationCallbackOutcome.MalformedPayload
                );

                return new NotificationCallbackResult
                {
                    Outcome = NotificationCallbackOutcome.MalformedPayload,
                    FailureReason = "Callback event is null or carries an undefined delivery status.",
                };
            }

            var hasToken = !string.IsNullOrWhiteSpace(rawEvent.CallbackToken);
            var hasProviderMessageId = !string.IsNullOrWhiteSpace(rawEvent.ProviderMessageId);

            if (!hasToken && !hasProviderMessageId)
            {
                logger.LogCallbackRejected(
                    request.Provider,
                    verifier.Channel,
                    NotificationCallbackOutcome.MalformedPayload
                );

                return new NotificationCallbackResult
                {
                    Outcome = NotificationCallbackOutcome.MalformedPayload,
                    FailureReason = "Callback event must provide either a CallbackToken or a ProviderMessageId.",
                };
            }

            if (
                hasToken
                && !NotificationRequestResolver.IsValidPortableKey(
                    rawEvent.CallbackToken,
                    NotificationFieldLimits.CallbackTokenMaxLength
                )
            )
            {
                logger.LogCallbackRejected(
                    request.Provider,
                    verifier.Channel,
                    NotificationCallbackOutcome.MalformedPayload
                );

                return new NotificationCallbackResult
                {
                    Outcome = NotificationCallbackOutcome.MalformedPayload,
                    FailureReason = "CallbackToken is not a valid portable key.",
                };
            }

            if (
                hasProviderMessageId
                && !NotificationRequestResolver.IsValidPortableKey(
                    rawEvent.ProviderMessageId,
                    NotificationFieldLimits.ProviderMessageIdMaxLength
                )
            )
            {
                logger.LogCallbackRejected(
                    request.Provider,
                    verifier.Channel,
                    NotificationCallbackOutcome.MalformedPayload
                );

                return new NotificationCallbackResult
                {
                    Outcome = NotificationCallbackOutcome.MalformedPayload,
                    FailureReason = "ProviderMessageId is not a valid portable key.",
                };
            }

            if (
                rawEvent.TenantId is { Length: > 0 }
                && !NotificationRequestResolver.IsValidPortableKey(
                    rawEvent.TenantId,
                    NotificationFieldLimits.TenantIdMaxLength
                )
            )
            {
                logger.LogCallbackRejected(
                    request.Provider,
                    verifier.Channel,
                    NotificationCallbackOutcome.MalformedPayload
                );

                return new NotificationCallbackResult
                {
                    Outcome = NotificationCallbackOutcome.MalformedPayload,
                    FailureReason = "TenantId is not a valid portable key.",
                };
            }

            // A code with the wrong shape is dropped and the status kept: losing a bounce is worse than losing its reason.
            validatedEvents.Add(
                rawEvent with
                {
                    FailureCode = NotificationRequestResolver.NormalizeFailureCode(rawEvent.FailureCode),
                }
            );
        }

        var itemResults = new List<NotificationCallbackItemResult>(validatedEvents.Count);
        var anyApplied = false;
        var anyMatched = false;

        foreach (var callbackEvent in validatedEvents)
        {
            var failure = failures.Detect(callbackEvent);
            var write = await store
                .ApplyCallbackEventAsync(verifier.Channel, callbackEvent, failure, cancellationToken)
                .ConfigureAwait(false);
            var itemResult = write.Item;

            if (write.FailureRaised && failure is { } mark)
            {
                await failures
                    .EnqueueAsync(
                        new NotificationDeliveryFailure
                        {
                            SendId = itemResult.SendId!.Value,
                            Key = itemResult.Key!,
                            Kind = mark.Kind,
                            OccurredAt = mark.OccurredAt,
                            FailureCode = callbackEvent.FailureCode,
                            Reference = itemResult.Reference,
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            itemResults.Add(itemResult);

            if (itemResult.Outcome == NotificationCallbackOutcome.Applied)
            {
                anyApplied = true;
                anyMatched = true;
                metrics.DeliveryStatusUpdated(verifier.Channel, callbackEvent.DeliveryStatus);
            }
            else if (itemResult.Outcome == NotificationCallbackOutcome.AlreadyAtOrBeyond)
            {
                anyMatched = true;
            }

            foreach (var observer in observers)
            {
                try
                {
                    await observer.OnDeliveryStatusUpdatedAsync(itemResult, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    logger.LogObserverFailed(
                        ex,
                        observer.GetType().Name,
                        nameof(INotificationSendObserver.OnDeliveryStatusUpdatedAsync)
                    );
                }
            }
        }

        var aggregateOutcome =
            anyApplied ? NotificationCallbackOutcome.Applied
            : anyMatched ? NotificationCallbackOutcome.AlreadyAtOrBeyond
            : NotificationCallbackOutcome.NotFound;

        return new NotificationCallbackResult { Outcome = aggregateOutcome, Items = itemResults };
    }

    private static Dictionary<(string Provider, string Channel), INotificationWebhookVerifier> _BuildVerifierMap(
        IEnumerable<INotificationWebhookVerifier> verifiers
    )
    {
        var map = new Dictionary<(string Provider, string Channel), INotificationWebhookVerifier>(
            ProviderChannelComparer.Instance
        );

        foreach (var verifier in verifiers)
        {
            map[(verifier.Provider, verifier.Channel)] = verifier;
        }

        return map;
    }

    private sealed class ProviderChannelComparer : IEqualityComparer<(string Provider, string Channel)>
    {
        public static ProviderChannelComparer Instance { get; } = new();

        public bool Equals((string Provider, string Channel) x, (string Provider, string Channel) y)
        {
            return string.Equals(x.Provider, y.Provider, StringComparison.OrdinalIgnoreCase)
                && string.Equals(x.Channel, y.Channel, StringComparison.OrdinalIgnoreCase);
        }

        public int GetHashCode((string Provider, string Channel) obj)
        {
            return HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Provider),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Channel)
            );
        }
    }
}
