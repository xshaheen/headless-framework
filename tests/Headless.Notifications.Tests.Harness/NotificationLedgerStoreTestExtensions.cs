// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Notifications;

namespace Tests;

/// <summary>The two ledger writes for a test that raises no failure.</summary>
internal static class NotificationLedgerStoreTestExtensions
{
    extension(INotificationLedgerStore store)
    {
        public ValueTask<NotificationOutcomeWriteResult> CompleteSendAsync(
            Guid sendId,
            long leaseGeneration,
            NotificationChannelSendResult result,
            bool canRetry,
            CancellationToken cancellationToken
        ) => store.CompleteSendAsync(sendId, leaseGeneration, result, canRetry, failure: null, cancellationToken);

        public async ValueTask<NotificationCallbackItemResult> ApplyCallbackEventAsync(
            string channel,
            NotificationCallbackEvent callbackEvent,
            CancellationToken cancellationToken
        ) => (await store.ApplyCallbackEventAsync(channel, callbackEvent, failure: null, cancellationToken)).Item;
    }
}
