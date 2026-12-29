// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Reflection;
using Couchbase;
using Headless.Couchbase.Clusters;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Nito.AsyncEx;

namespace Tests;

public sealed class CouchbaseClustersProviderTests : TestBase
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task should_reject_missing_cluster_key(string? clusterKey)
    {
        await using var sut = _CreateProvider(
            Substitute.For<ICouchbaseClusterOptionsProvider>(),
            Substitute.For<ICouchbaseTransactionConfigProvider>()
        );

        var act = () => sut.GetClusterAsync(clusterKey!, AbortToken).AsTask();

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task should_share_connection_attempt_when_one_caller_cancels_its_wait()
    {
        var releaseConnection = new TaskCompletionSource<CouchbaseClusterConnection>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var optionsProvider = Substitute.For<ICouchbaseClusterOptionsProvider>();
        var sut = _CreateProvider(optionsProvider, Substitute.For<ICouchbaseTransactionConfigProvider>());
        var lazy = new AsyncLazy<CouchbaseClusterConnection>(() => releaseConnection.Task);
        _GetCache(sut).TryAdd("primary", lazy).Should().BeTrue();
        var cancellation = new CancellationTokenSource();

        try
        {
            var abandonedWait = sut.GetClusterAsync("primary", cancellation.Token).AsTask();
            var sharedWait = sut.GetClusterAsync("primary", AbortToken).AsTask();
            await cancellation.CancelAsync();
            var cluster = CouchbaseTestFactory.CreateCluster();
            var connection = new CouchbaseClusterConnection
            {
                Cluster = cluster,
                Transactions = CouchbaseTestFactory.CreateTransactions(cluster),
            };
            releaseConnection.SetResult(connection);
            Func<Task> abandonedAct = async () => _ = await abandonedWait;

            await abandonedAct.Should().ThrowAsync<OperationCanceledException>();
            var resolved = await sharedWait.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

            resolved.Should().BeSameAs(connection);
            await optionsProvider.DidNotReceiveWithAnyArgs().GetAsync(default!, AbortToken);
        }
        finally
        {
            releaseConnection.TrySetCanceled(AbortToken);
            cancellation.Dispose();
            await sut.DisposeAsync();
        }
    }

    [Fact]
    public async Task should_evict_failed_connection_so_next_call_retries()
    {
        var optionsProvider = Substitute.For<ICouchbaseClusterOptionsProvider>();
        var failure = Task.FromException<ClusterOptions>(new InvalidOperationException("options unavailable"));
        optionsProvider.GetAsync("primary", CancellationToken.None).Returns(new ValueTask<ClusterOptions>(failure));
        await using var sut = _CreateProvider(optionsProvider, Substitute.For<ICouchbaseTransactionConfigProvider>());

        var first = () => sut.GetClusterAsync("primary", AbortToken).AsTask();
        var second = () => sut.GetClusterAsync("primary", AbortToken).AsTask();

        await first.Should().ThrowAsync<InvalidOperationException>().WithMessage("options unavailable");
        await second.Should().ThrowAsync<InvalidOperationException>().WithMessage("options unavailable");
        await optionsProvider.Received(2).GetAsync("primary", CancellationToken.None);
    }

    [Fact]
    public async Task should_dispose_completed_cluster_connection()
    {
        var cluster = CouchbaseTestFactory.CreateCluster();
        var transactions = CouchbaseTestFactory.CreateTransactions(cluster);
        var connection = new CouchbaseClusterConnection { Cluster = cluster, Transactions = transactions };
        var lazy = new AsyncLazy<CouchbaseClusterConnection>(() => Task.FromResult(connection));
        _ = await lazy.Task.Bounded();
        var sut = _CreateProvider(
            Substitute.For<ICouchbaseClusterOptionsProvider>(),
            Substitute.For<ICouchbaseTransactionConfigProvider>()
        );
        _GetCache(sut).TryAdd("primary", lazy).Should().BeTrue();

        await sut.DisposeAsync();

        await cluster.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task should_dispose_transactions_before_cluster_and_isolate_disposal_errors()
    {
        var cluster1 = CouchbaseTestFactory.CreateCluster();
        var transactions1 = CouchbaseTestFactory.CreateTransactions(cluster1);
        var transactionsDisposedBeforeCluster = false;
        var disposedField = typeof(Couchbase.Client.Transactions.Transactions).GetField(
            "_disposed",
            BindingFlags.Instance | BindingFlags.NonPublic
        )!;
        cluster1
            .DisposeAsync()
            .Returns(_ =>
            {
                transactionsDisposedBeforeCluster = (bool)disposedField.GetValue(transactions1)!;
                return ValueTask.FromException(new InvalidOperationException("cluster-1 dispose failed"));
            });

        var cluster2 = CouchbaseTestFactory.CreateCluster();
        var transactions2 = CouchbaseTestFactory.CreateTransactions(cluster2);

        var lazy1 = new AsyncLazy<CouchbaseClusterConnection>(() =>
            Task.FromResult(new CouchbaseClusterConnection { Cluster = cluster1, Transactions = transactions1 })
        );
        var lazy2 = new AsyncLazy<CouchbaseClusterConnection>(() =>
            Task.FromResult(new CouchbaseClusterConnection { Cluster = cluster2, Transactions = transactions2 })
        );
        _ = await lazy1.Task.Bounded();
        _ = await lazy2.Task.Bounded();

        var sut = _CreateProvider(
            Substitute.For<ICouchbaseClusterOptionsProvider>(),
            Substitute.For<ICouchbaseTransactionConfigProvider>()
        );
        _GetCache(sut).TryAdd("first", lazy1).Should().BeTrue();
        _GetCache(sut).TryAdd("second", lazy2).Should().BeTrue();

        var act = () => sut.DisposeAsync().AsTask();

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("cluster-1 dispose failed");
        transactionsDisposedBeforeCluster.Should().BeTrue("Transactions must be disposed while Cluster is still live");
        await cluster2.Received(1).DisposeAsync();
        ((bool)disposedField.GetValue(transactions2)!).Should().BeTrue();
        _GetCache(sut).Should().BeEmpty();
    }

    [Fact]
    public async Task should_dispose_in_flight_cluster_connection_completing_after_provider_disposal()
    {
        var release = new TaskCompletionSource<CouchbaseClusterConnection>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var clusterDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cluster = CouchbaseTestFactory.CreateCluster();
        cluster
            .DisposeAsync()
            .Returns(_ =>
            {
                clusterDisposed.TrySetResult();
                return ValueTask.CompletedTask;
            });
        var transactions = CouchbaseTestFactory.CreateTransactions(cluster);
        var lazy = new AsyncLazy<CouchbaseClusterConnection>(() => release.Task);
        _ = lazy.Task; // Start the lazy factory so it is in flight.

        var sut = _CreateProvider(
            Substitute.For<ICouchbaseClusterOptionsProvider>(),
            Substitute.For<ICouchbaseTransactionConfigProvider>()
        );
        _GetCache(sut).TryAdd("primary", lazy).Should().BeTrue();

        await sut.DisposeAsync();
        release.SetResult(new CouchbaseClusterConnection { Cluster = cluster, Transactions = transactions });

        await clusterDisposed.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await cluster.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task should_evict_failed_connect_even_when_all_waiters_cancelled_before_failure()
    {
        var firstAttempt = new TaskCompletionSource<ClusterOptions>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var optionsProvider = Substitute.For<ICouchbaseClusterOptionsProvider>();
        optionsProvider
            .GetAsync("primary", CancellationToken.None)
            .Returns(_ =>
            {
                var attempt = Interlocked.Increment(ref calls);
                return attempt == 1
                    ? new ValueTask<ClusterOptions>(firstAttempt.Task)
                    : new ValueTask<ClusterOptions>(
                        Task.FromException<ClusterOptions>(new InvalidOperationException("second-attempt-error"))
                    );
            });

        await using var sut = _CreateProvider(optionsProvider, Substitute.For<ICouchbaseTransactionConfigProvider>());
        using var waiterCts = new CancellationTokenSource();

        var firstWait = sut.GetClusterAsync("primary", waiterCts.Token).AsTask();
        var firstLazy = _GetCache(sut)["primary"];
        await waiterCts.CancelAsync();
        await FluentActions.Awaiting(() => firstWait).Should().ThrowAsync<OperationCanceledException>();

        // Now the abandoned in-flight connect faults with no waiter attached.
        firstAttempt.SetException(new InvalidOperationException("stale-first-error"));

        // Observing firstLazy.Task ensures the factory's catch block has evicted the slot and leaves no unobserved task.
        await FluentActions
            .Awaiting(() => firstLazy.Task)
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("stale-first-error");

        // Next caller must NOT receive the stale first error; it must trigger a fresh attempt.
        var secondWait = () => sut.GetClusterAsync("primary", AbortToken).AsTask();
        await secondWait.Should().ThrowAsync<InvalidOperationException>().WithMessage("second-attempt-error");
        calls.Should().Be(2);
    }

    private static CouchbaseClustersProvider _CreateProvider(
        ICouchbaseClusterOptionsProvider optionsProvider,
        ICouchbaseTransactionConfigProvider transactionProvider
    )
    {
        return new(optionsProvider, transactionProvider, NullLogger<CouchbaseClustersProvider>.Instance);
    }

    private static ConcurrentDictionary<string, AsyncLazy<CouchbaseClusterConnection>> _GetCache(
        CouchbaseClustersProvider provider
    )
    {
        var cacheField = typeof(CouchbaseClustersProvider).GetField(
            "_clusters",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly
        );
        var cache =
            cacheField?.GetValue(provider) as ConcurrentDictionary<string, AsyncLazy<CouchbaseClusterConnection>>;
        cache.Should().NotBeNull();

        return cache!;
    }
}
