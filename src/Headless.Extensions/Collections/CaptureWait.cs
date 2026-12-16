// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Collections;

internal static class CaptureWait
{
    public static async Task<T> WaitAsync<T>(
        Func<long> readVersion,
        Func<IReadOnlyList<T>> queryNewestFirst,
        Func<long, CancellationToken, ValueTask<long>> waitForChange,
        Func<T, bool> predicate,
        TimeSpan timeout,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(predicate);
        Argument.IsGreaterThanOrEqualTo(timeout, TimeSpan.Zero);
        Argument.IsLessThanOrEqualTo(timeout, TimeSpan.FromMilliseconds(uint.MaxValue - 1));
        cancellationToken.ThrowIfCancellationRequested();

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout > TimeSpan.Zero)
        {
            deadline.CancelAfter(timeout);
        }

        while (true)
        {
            // A capture during the snapshot or predicate must make the subsequent wait complete immediately.
            var version = readVersion();
            var snapshot = queryNewestFirst();
            for (var i = snapshot.Count - 1; i >= 0; i--)
            {
                checkDeadline();
                var item = snapshot[i];
                if (predicate(item))
                {
                    checkDeadline();
                    return item;
                }
            }

            checkDeadline();
            if (timeout == TimeSpan.Zero)
            {
                throw new TimeoutException();
            }

            try
            {
                await waitForChange(version, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException exception) when (deadline.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new TimeoutException("No matching capture arrived before the timeout.", exception);
            }
        }

        void checkDeadline()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested)
            {
                throw new TimeoutException();
            }
        }
    }
}
