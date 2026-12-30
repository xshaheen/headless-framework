// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Npgsql;

namespace Headless.DistributedLocks.PostgreSql;

internal static class NpgsqlConnectionWaitExtensions
{
    extension(NpgsqlConnection connection)
    {
        /// <summary>
        /// <see cref="NpgsqlConnection.WaitAsync(TimeSpan, CancellationToken)"/> that does not lose a cancellation
        /// requested while the wait is starting.
        /// </summary>
        /// <param name="timeout">The longest time to wait; <see cref="Timeout.InfiniteTimeSpan"/> for no bound.</param>
        /// <param name="cancellationToken">Token that ends the wait.</param>
        /// <returns>Whether a server message arrived before <paramref name="timeout"/> elapsed.</returns>
        /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> fires.</exception>
        public async Task<bool> WaitForServerMessageAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Npgsql discards a cancellation that lands after the wait starts but before its socket read is pending:
            // starting the read replaces the cancelled source, and the wait then runs its full time. The call returns once
            // that read is pending, so the caller's token is linked only after it.
            using var waitSource = new CancellationTokenSource();
            var wait = connection.WaitAsync(timeout, waitSource.Token);

            await using var registration = cancellationToken
                .UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), waitSource)
                .ConfigureAwait(false);

            return await wait.ConfigureAwait(false);
        }
    }
}
