// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.DistributedLocks.PostgreSql;
using Headless.Testing.Tests;

namespace Tests;

[Collection<PostgreSqlDistributedLockFixture>]
public sealed class PostgresIdleWaitTests(PostgreSqlDistributedLockFixture fixture) : TestBase
{
    [Fact]
    public async Task should_end_the_idle_wait_when_it_is_cancelled_while_it_starts()
    {
        // The driver can drop a cancellation only while the thread that starts the wait is preempted at one point, so the
        // race needs more busy workers than processors.
        var workers = Math.Min(Environment.ProcessorCount * 3, 48);

        await Task.WhenAll(Enumerable.Range(0, workers).Select(_ => Task.Run(_RaceAsync, AbortToken)));
    }

    private async Task _RaceAsync()
    {
        // given
        await using var connection = new PostgresDatabaseConnection(
            fixture.ConnectionString,
            TimeProvider.System,
            monitoringCommandTimeoutSeconds: 10
        );
        await connection.OpenAsync(AbortToken);

        // A reused pooled connection sends its session reset with the first operation, and the driver breaks the connection
        // when that reply is interrupted. The monitor starts after an acquire, so a query always comes first there.
        using (var command = connection.CreateCommand())
        {
            command.SetCommandText("SELECT 1");
            await command.ExecuteNonQueryAsync(AbortToken);
        }

        // when (each cancellation races the start of its wait. A dropped one lets the wait run its full 15 seconds, so
        // the shorter bound fails the test)
        for (var i = 0; i < 5_000; i++)
        {
            using var interrupt = new CancellationTokenSource();
            var cancel = Task.Run(interrupt.Cancel, AbortToken);
            var wait = connection.WaitWhileIdleAsync(TimeSpan.FromSeconds(15), interrupt.Token);

            try
            {
                await wait.Bounded(TimeSpan.FromSeconds(5));
            }
            catch (OperationCanceledException) when (!AbortToken.IsCancellationRequested)
            {
                // The wait saw the interrupt.
            }
            catch (TimeoutException)
            {
                // Closing a connection that is still waiting throws, which would hide this failure.
                await wait.ContinueWith(static _ => { }, TaskScheduler.Default);

                throw;
            }

            await cancel;
        }

        // then (none of the interrupts cost the session)
        connection.InnerConnection.State.Should().Be(ConnectionState.Open);
    }
}
