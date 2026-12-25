// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Tests;

/// <summary>The store work one call cost, as a provider's client counts it.</summary>
/// <param name="Result">What the measured call returned.</param>
/// <param name="Commands">Statements (batches) the client sent.</param>
/// <param name="RoundTrips">Server round trips, where the client counts them; otherwise <see langword="null"/>.</param>
/// <param name="Opens">Connections the Jobs context rented from the pool.</param>
public sealed record JobsStoreCost<TResult>(TResult Result, long Commands, long? RoundTrips, long Opens);

/// <summary>
/// Counts what a call costs on the connections the Jobs context creates. Jobs' lease transitions run raw commands off
/// the context's connection, past EF's command interception, so a meter counts at the ADO.NET client instead.
/// </summary>
public abstract class JobsRoundTripMeter : DbConnectionInterceptor, IDisposable
{
    private long _opens;

    /// <summary>Connections the Jobs context rented from the pool so far.</summary>
    protected long Opens => Interlocked.Read(ref _opens);

    /// <summary>Runs <paramref name="call"/> and reports what it cost.</summary>
    public abstract Task<JobsStoreCost<TResult>> MeasureAsync<TResult>(Func<Task<TResult>> call);

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        Interlocked.Increment(ref _opens);
    }

    public override Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default
    )
    {
        Interlocked.Increment(ref _opens);

        return Task.CompletedTask;
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing) { }
}
