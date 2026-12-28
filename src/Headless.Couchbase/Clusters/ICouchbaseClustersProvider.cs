// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using Couchbase;
using Couchbase.Client.Transactions;
using Headless.Checks;
using Microsoft.Extensions.Logging;
using Nito.AsyncEx;

namespace Headless.Couchbase.Clusters;

/// <summary>
/// Provides lazily-created, cached Couchbase cluster and transaction instances identified by a
/// logical cluster key. Disposing this provider disposes all created clusters.
/// </summary>
public interface ICouchbaseClustersProvider : IAsyncDisposable
{
    /// <summary>
    /// Returns (or lazily creates) the cluster and transaction manager for <paramref name="clusterKey"/>.
    /// </summary>
    /// <param name="clusterKey">The logical cluster identifier.</param>
    /// <param name="cancellationToken">
    /// A token that bounds only <em>this</em> caller's wait for the cluster. The underlying connection is a
    /// provider-shared, must-complete operation that always runs on <see cref="CancellationToken.None"/>, so
    /// cancelling this token abandons the caller's own wait without aborting — or permanently poisoning — the
    /// shared connection that other callers are awaiting. A connection attempt that fails is evicted so the
    /// next caller retries; callers that receive an already-connected cluster complete synchronously.
    /// </param>
    /// <returns>The connected cluster and its transaction manager.</returns>
    ValueTask<CouchbaseClusterConnection> GetClusterAsync(
        string clusterKey,
        CancellationToken cancellationToken = default
    );
}

/// <summary>
/// Default <see cref="ICouchbaseClustersProvider"/> implementation that creates clusters on first
/// access and caches them for the lifetime of the provider.
/// </summary>
/// <remarks>
/// Cluster connections are initialized lazily and cached per provider instance.
/// <c>AddHeadlessCouchbase</c> registers the provider as a singleton, so within one container a single
/// physical cluster is shared across all DI scopes; separate containers (or separately constructed
/// providers with different option providers) hold independent connections instead of silently sharing
/// a process-global cache. The shared connect runs to completion on <see cref="CancellationToken.None"/>
/// so that no single caller's cancellation can abort or poison the connection others depend on; a connect
/// that faults or is cancelled is evicted from the cache so the next caller re-creates it. Disposal
/// iterates all connected clusters and disposes them in sequence.
/// </remarks>
public sealed class CouchbaseClustersProvider(
    ICouchbaseClusterOptionsProvider clusterOptionsProvider,
    ICouchbaseTransactionConfigProvider transactionConfigProvider,
    ILogger<CouchbaseClustersProvider> logger
) : ICouchbaseClustersProvider
{
    private readonly ConcurrentDictionary<string, AsyncLazy<CouchbaseClusterConnection>> _clusters = new(
        StringComparer.Ordinal
    );

    private int _disposed;

    /// <inheritdoc/>
    /// <exception cref="ArgumentException"><paramref name="clusterKey"/> is null or empty.</exception>
    /// <exception cref="ObjectDisposedException">This provider has already been disposed.</exception>
    public async ValueTask<CouchbaseClusterConnection> GetClusterAsync(
        string clusterKey,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotEmpty(clusterKey);
        Ensure.NotDisposed(Volatile.Read(ref _disposed) != 0, this);

        var lazy = _clusters.GetOrAdd(
            clusterKey,
            static (clusterKey, @this) => @this._CreateLazyCluster(clusterKey),
            this
        );

        try
        {
            // The shared connect (see _CreateLazyCluster) is must-complete and runs on CancellationToken.None;
            // the caller's token bounds only *this* wait via WaitAsync, so a caller can abandon their own wait
            // without cancelling — or, under AsyncLazyFlags.None, permanently poisoning — the shared task that
            // other callers are still awaiting.
            return await lazy.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Evict a faulted or cancelled shared task as a fallback (in addition to the factory's own
            // pre-completion eviction), avoiding a race with a healthy replacement another caller installed.
            if (lazy.Task.IsFaulted || lazy.Task.IsCanceled)
            {
                _clusters.TryRemove(new KeyValuePair<string, AsyncLazy<CouchbaseClusterConnection>>(clusterKey, lazy));
            }

            throw;
        }
    }

    private AsyncLazy<CouchbaseClusterConnection> _CreateLazyCluster(string clusterKey)
    {
        // The connection is a provider-shared resource cached and reused by every caller, so the factory runs
        // on CancellationToken.None: one caller cancelling their GetClusterAsync wait must never abort — or,
        // because AsyncLazy caches failures, permanently poison — the connection the others depend on.
        AsyncLazy<CouchbaseClusterConnection>? self = null;

        self = new(async () =>
        {
            ICluster? cluster = null;
            Transactions? transactions = null;

            try
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    throw new ObjectDisposedException(nameof(CouchbaseClustersProvider));
                }

                var clusterOptions = await clusterOptionsProvider
                    .GetAsync(clusterKey, CancellationToken.None)
                    .ConfigureAwait(false);
                cluster = await Cluster.ConnectAsync(clusterOptions, CancellationToken.None).ConfigureAwait(false);

                var transactionConfig = await transactionConfigProvider
                    .GetAsync(clusterKey, CancellationToken.None)
                    .ConfigureAwait(false);
                transactions = Transactions.Create(cluster, transactionConfig);

                try
                {
                    await cluster.WaitUntilReadyAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    logger.LogFailedToConnectToCluster(e, clusterKey);
                }

                if (Volatile.Read(ref _disposed) != 0)
                {
                    var txToDispose = transactions;
                    var clusterToDispose = cluster;
                    transactions = null;
                    cluster = null;

                    await _DisposeConnectionSafeAsync(txToDispose, clusterToDispose).ConfigureAwait(false);

                    throw new ObjectDisposedException(nameof(CouchbaseClustersProvider));
                }

                return new CouchbaseClusterConnection { Cluster = cluster, Transactions = transactions };
            }
            catch
            {
                // Clear the slot BEFORE the shared AsyncLazy transitions to Faulted so concurrent callers and
                // subsequent callers (including after all waiters cancelled) never observe a stale failure.
                if (self is not null)
                {
                    _clusters.TryRemove(
                        new KeyValuePair<string, AsyncLazy<CouchbaseClusterConnection>>(clusterKey, self)
                    );
                }

                if (transactions is not null || cluster is not null)
                {
                    await _DisposeConnectionSafeAsync(transactions, cluster).ConfigureAwait(false);
                }

                throw;
            }
        });

        return self;
    }

    /// <summary>Disposes all connected clusters and their transaction managers.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var entries = _clusters.ToArray();
        _clusters.Clear();

        List<Exception>? exceptions = null;

        foreach (var (_, lazy) in entries)
        {
            if (!lazy.IsStarted)
            {
                continue;
            }

            var task = lazy.Task;

            switch (task.Status)
            {
                case TaskStatus.RanToCompletion:
                {
                    var connection = await task.ConfigureAwait(false);
                    await _DisposeConnectionCollectingErrorsAsync(
                            connection.Transactions,
                            connection.Cluster,
                            exceptions ??= []
                        )
                        .ConfigureAwait(false);
                    break;
                }

                case TaskStatus.Faulted:
                case TaskStatus.Canceled:
                    break;

                default:
                    // Ensure any in-flight connect completing after DisposeAsync started still releases its resources.
                    _ = task.ContinueWith(
                        static async completedTask =>
                        {
                            var connection = await completedTask.ConfigureAwait(false);
                            await _DisposeConnectionSafeAsync(connection.Transactions, connection.Cluster)
                                .ConfigureAwait(false);
                        },
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnRanToCompletion
                            | TaskContinuationOptions.RunContinuationsAsynchronously,
                        TaskScheduler.Default
                    );
                    break;
            }
        }

        if (exceptions is { Count: 1 })
        {
            ExceptionDispatchInfo.Capture(exceptions[0]).Throw();
        }

        if (exceptions is { Count: > 1 })
        {
            throw new AggregateException("One or more errors occurred while disposing Couchbase clusters.", exceptions);
        }
    }

    private static async ValueTask _DisposeConnectionSafeAsync(Transactions? transactions, ICluster? cluster)
    {
        if (transactions is not null)
        {
            try
            {
                // Transactions cleanup talks to the cluster, so it must finish before Cluster is disposed.
                await transactions.DisposeAsync().ConfigureAwait(false);
            }
#pragma warning disable CA1031, ERP022 // Cleanup path: never skip cluster disposal or hide the primary failure.
            catch (Exception)
            {
                // Best-effort cleanup on failure/shutdown path.
            }
#pragma warning restore CA1031, ERP022
        }

        if (cluster is not null)
        {
            try
            {
                await cluster.DisposeAsync().ConfigureAwait(false);
            }
#pragma warning disable CA1031, ERP022 // Cleanup path: never hide the primary failure.
            catch (Exception)
            {
                // Best-effort cleanup on failure/shutdown path.
            }
#pragma warning restore CA1031, ERP022
        }
    }

    private static async ValueTask _DisposeConnectionCollectingErrorsAsync(
        Transactions? transactions,
        ICluster? cluster,
        List<Exception> exceptions
    )
    {
        if (transactions is not null)
        {
            try
            {
                // Transactions cleanup talks to the cluster, so it must finish before Cluster is disposed.
                await transactions.DisposeAsync().ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Dispose isolation: collect errors so the cluster and remaining clusters still dispose.
            catch (Exception e)
#pragma warning restore CA1031
            {
                exceptions.Add(e);
            }
        }

        if (cluster is not null)
        {
            try
            {
                await cluster.DisposeAsync().ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Dispose isolation: collect errors so remaining clusters still dispose.
            catch (Exception e)
#pragma warning restore CA1031
            {
                exceptions.Add(e);
            }
        }
    }
}

internal static partial class CouchbaseClustersProviderLoggerExtensions
{
    [LoggerMessage(
        EventId = 1,
        EventName = "FailedToConnectToCluster",
        Level = LogLevel.Error,
        Message = "Failed to connect to the cluster {ClusterKey}"
    )]
    internal static partial void LogFailedToConnectToCluster(
        this ILogger logger,
        Exception exception,
        string clusterKey
    );
}
