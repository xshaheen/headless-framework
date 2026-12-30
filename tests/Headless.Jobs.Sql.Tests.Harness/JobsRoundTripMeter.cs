// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;

namespace Tests;

/// <summary>The store work one call cost, as a provider's client counts it.</summary>
/// <param name="Result">What the measured call returned.</param>
/// <param name="Commands">Statements (batches) the client sent.</param>
/// <param name="RoundTrips">Server round trips, where the client counts them; otherwise <see langword="null"/>.</param>
/// <param name="Opens">Connections the store rented from the pool.</param>
public sealed record JobsStoreCost<TResult>(TResult Result, long Commands, long? RoundTrips, long Opens);

/// <summary>
/// Counts what a call costs on the store's own connections. Only the measured call's async flow is counted, so
/// background work of the host adds nothing.
/// </summary>
public class JobsRoundTripMeter : JobsCommandInterceptor, IDisposable
{
    private readonly AsyncLocal<Tally?> _measuring = new();

    public override void CommandExecuting(DbCommand command)
    {
        // The store opens a new connection object each time it rents one, so distinct objects count the rentals.
        if (_measuring.Value is { } tally)
        {
            tally.Connections.Add(command.Connection!);
        }
    }

    public override void CommandExecuted(DbCommand command)
    {
        if (_measuring.Value is { } tally)
        {
            Interlocked.Increment(ref tally.Commands);
        }
    }

    /// <summary>Runs <paramref name="call"/> and reports what it cost.</summary>
    public virtual async Task<JobsStoreCost<TResult>> MeasureAsync<TResult>(Func<Task<TResult>> call)
    {
        var tally = new Tally();
        _measuring.Value = tally;

        try
        {
            var result = await call();

            return new JobsStoreCost<TResult>(result, tally.Commands, RoundTrips: null, tally.Connections.Count);
        }
        finally
        {
            _measuring.Value = null;
        }
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing) { }

    private sealed class Tally
    {
        public readonly HashSet<DbConnection> Connections = [with(ReferenceEqualityComparer.Instance)];
        public long Commands;
    }
}
