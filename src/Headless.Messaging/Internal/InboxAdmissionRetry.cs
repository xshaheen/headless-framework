// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Transport;
using Microsoft.Extensions.Logging;

namespace Headless.Messaging.Internal;

/// <summary>
/// Runs an inbox admission write, retrying a failure a few times in process before the delivery goes back to the
/// broker, so a store blip of a second or two costs no redelivery. The retries stay well inside every broker's lock
/// or visibility window; a stopping host ends them.
/// </summary>
/// <remarks>
/// A retry is safe even when a failed attempt committed before its connection dropped: admission is keyed by message
/// and consumer, so the retry finds the row and returns a duplicate disposition, as a broker redelivery would.
/// </remarks>
internal static class InboxAdmissionRetry
{
    public static async ValueTask<T> RunAsync<T>(
        Func<ValueTask<T>> admit,
        string? messageId,
        TimeProvider backoffClock,
        ILogger logger,
        CancellationToken hostShutdownToken
    )
    {
        for (var retry = 1; ; retry++)
        {
            try
            {
                return await admit().ConfigureAwait(false);
            }
            catch (Exception e)
                when (retry <= RedeliveryBackoff.AdmissionRetries && !hostShutdownToken.IsCancellationRequested)
            {
                var delay = RedeliveryBackoff.AdmissionRetryDelay(retry, Random.Shared);
                logger.LogInboxAdmissionRetrying(
                    e,
                    LogSanitizer.Sanitize(messageId),
                    retry,
                    RedeliveryBackoff.AdmissionRetries,
                    delay
                );

                await Task.Delay(delay, backoffClock, hostShutdownToken).ConfigureAwait(false);
            }
        }
    }
}
