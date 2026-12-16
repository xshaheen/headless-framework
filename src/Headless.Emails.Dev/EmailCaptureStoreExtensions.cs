// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Collections;

namespace Headless.Emails;

/// <summary>Waits for a single email captured by a development sender.</summary>
[PublicAPI]
public static class EmailCaptureStoreExtensions
{
    extension(IEmailCaptureStore store)
    {
        /// <summary>Returns the oldest retained match, including captures already in the store, without removing it.</summary>
        /// <param name="predicate">A match test run outside the store lock. It can see the same capture again.</param>
        /// <param name="timeout">The total real-time budget. Zero checks the current snapshot once.</param>
        /// <param name="cancellationToken">A token to stop waiting.</param>
        /// <returns>The first matching email in capture order.</returns>
        /// <exception cref="ArgumentNullException">The store or predicate is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException">The timeout is negative or exceeds the system timer range.</exception>
        /// <exception cref="TimeoutException">No match was found before the timeout.</exception>
        /// <exception cref="OperationCanceledException">The caller canceled the wait.</exception>
        public Task<CapturedEmail> WaitForEmailAsync(
            Func<CapturedEmail, bool> predicate,
            TimeSpan timeout,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(store);
            return CaptureWait.WaitAsync(
                () => store.Version,
                () => store.Query(new()),
                store.WaitForChangeAsync,
                predicate,
                timeout,
                cancellationToken
            );
        }
    }
}
