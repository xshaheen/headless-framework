// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Couchbase;
using Couchbase.Core.Exceptions;
using Couchbase.KeyValue;
using Couchbase.Management.Collections;
using Couchbase.Management.Query;
using Headless.Couchbase.Clusters;
using Headless.Couchbase.Managers;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Polly.Timeout;

namespace Tests;

public sealed class CouchbaseManagerScopeCacheTests : TestBase
{
    [Fact]
    public async Task should_return_exist_without_mutating_when_scope_is_already_present()
    {
        var fixture = _CreateFixture([_Scope("orders", "existing")]);

        var result = await fixture.Manager.CreateScopeAsync("primary", "app", "orders", AbortToken);

        result.Should().Be(CreateScopeStatus.Exist);
        await fixture.Collections.DidNotReceiveWithAnyArgs().CreateScopeAsync((string)default!, default);
    }

    [Fact]
    public async Task should_cache_scope_metadata_between_read_only_checks()
    {
        var fixture = _CreateFixture([_Scope("orders", "existing")]);

        await fixture.Manager.CreateScopeAsync("primary", "app", "orders", AbortToken);
        await fixture.Manager.CreateScopeAsync("primary", "app", "orders", AbortToken);

        await fixture.Collections.Received(1).GetAllScopesAsync(Arg.Any<GetAllScopesOptions?>());
    }

    [Fact]
    public async Task should_clear_scope_cache_after_successful_creation()
    {
        var fixture = _CreateFixture([]);
        fixture
            .Collections.GetAllScopesAsync(Arg.Any<GetAllScopesOptions?>())
            .Returns(
                Task.FromResult<IEnumerable<ScopeSpec>>([]),
                Task.FromResult<IEnumerable<ScopeSpec>>([_Scope("orders")])
            );

        var created = await fixture.Manager.CreateScopeAsync("primary", "app", "orders", AbortToken);
        var reread = await fixture.Manager.CreateScopeAsync("primary", "app", "orders", AbortToken);

        created.Should().Be(CreateScopeStatus.Success);
        reread.Should().Be(CreateScopeStatus.Exist);
        await fixture.Collections.Received(1).CreateScopeAsync("orders", Arg.Any<CreateScopeOptions?>());
        await fixture.Collections.Received(2).GetAllScopesAsync(Arg.Any<GetAllScopesOptions?>());
    }

    [Fact]
    public async Task should_return_failed_after_scope_creation_retries_are_exhausted()
    {
        var fixture = _CreateFixture([]);
        fixture
            .Collections.CreateScopeAsync("orders", Arg.Any<CreateScopeOptions?>())
            .Returns(_ => throw new InvalidOperationException("cluster unavailable"));

        var result = await fixture.Manager.CreateScopeAsync("primary", "app", "orders", AbortToken);

        result.Should().Be(CreateScopeStatus.Failed);
        await fixture.Collections.Received(2).CreateScopeAsync("orders", Arg.Any<CreateScopeOptions?>());
    }

    [Fact]
    public async Task should_retry_a_transient_failure_without_advancing_a_faked_app_clock()
    {
        // given — the container's app clock is a FakeTimeProvider this test never advances, and the manager is built
        // the way DI builds it, so an app-clock dependency would receive the fake
        var fixture = _CreateFixture([]);
        fixture
            .Collections.CreateScopeAsync("orders", Arg.Any<CreateScopeOptions?>())
            .Returns(_ => throw new InvalidOperationException("transient"), _ => Task.CompletedTask);
        await using var services = new ServiceCollection()
            .AddSingleton<TimeProvider>(new FakeTimeProvider())
            .AddSingleton(fixture.Clusters)
            .AddSingleton(
                Options.Create(
                    new CouchbaseManagerOptions
                    {
                        MaxRetries = 1,
                        RetryDelay = TimeSpan.FromMilliseconds(50),
                        Timeout = TimeSpan.FromSeconds(5),
                    }
                )
            )
            .AddSingleton<ILogger<CouchbaseManager>>(NullLogger<CouchbaseManager>.Instance)
            .BuildServiceProvider();
        var manager = ActivatorUtilities.CreateInstance<CouchbaseManager>(services);

        // when — the back-off and timeout wait real time, so the retry runs on its own
        var result = await manager
            .CreateScopeAsync("primary", "app", "orders", AbortToken)
            .WaitAsync(TimeSpan.FromSeconds(30), AbortToken);

        // then
        result.Should().Be(CreateScopeStatus.Success);
        await fixture.Collections.Received(2).CreateScopeAsync("orders", Arg.Any<CreateScopeOptions?>());
    }

    [Fact]
    public async Task should_create_primary_index_for_existing_collection_when_missing()
    {
        var fixture = _CreateFixture([_Scope("orders", "receipts")]);
        var scope = Substitute.For<IScope>();
        var collection = Substitute.For<ICouchbaseCollection>();
        var indexes = Substitute.For<ICollectionQueryIndexManager>();
        fixture.Bucket.ScopeAsync("orders").Returns(scope);
        scope.CollectionAsync("receipts").Returns(collection);
        collection.QueryIndexes.Returns(indexes);
        indexes
            .GetAllIndexesAsync(Arg.Any<GetAllQueryIndexOptions>())
            .Returns(Task.FromResult<IEnumerable<QueryIndex>>([]));

        await fixture.Manager.CreateCollectionsAsync(
            "primary",
            "app",
            "orders",
            new HashSet<string>(StringComparer.Ordinal) { "receipts" },
            AbortToken
        );

        await fixture
            .Collections.DidNotReceive()
            .CreateCollectionAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CreateCollectionSettings>(),
                Arg.Any<CreateCollectionOptions>()
            );
        await indexes.Received(1).CreatePrimaryIndexAsync(Arg.Any<CreatePrimaryQueryIndexOptions>());
    }

    [Fact]
    public async Task should_create_missing_collection_before_its_primary_index()
    {
        var fixture = _CreateFixture([_Scope("orders")]);
        var scope = Substitute.For<IScope>();
        var collection = Substitute.For<ICouchbaseCollection>();
        var indexes = Substitute.For<ICollectionQueryIndexManager>();
        scope.Name.Returns("orders");
        fixture.Bucket.ScopeAsync("orders").Returns(scope);
        scope.CollectionAsync("receipts").Returns(collection);
        collection.QueryIndexes.Returns(indexes);

        await fixture.Manager.CreateCollectionsAsync(
            "primary",
            "app",
            "orders",
            new HashSet<string>(StringComparer.Ordinal) { "receipts" },
            AbortToken
        );

        Received.InOrder(() =>
        {
            _ = fixture.Collections.CreateCollectionAsync(
                "orders",
                "receipts",
                Arg.Any<CreateCollectionSettings>(),
                Arg.Any<CreateCollectionOptions>()
            );
            _ = indexes.CreatePrimaryIndexAsync(Arg.Any<CreatePrimaryQueryIndexOptions>());
        });
    }

    [Fact]
    public async Task should_create_secondary_index_with_requested_fields()
    {
        var fixture = _CreateFixture([]);
        var scope = Substitute.For<IScope>();
        var collection = Substitute.For<ICouchbaseCollection>();
        var indexes = Substitute.For<ICollectionQueryIndexManager>();
        fixture.Bucket.ScopeAsync("orders").Returns(scope);
        scope.CollectionAsync("receipts").Returns(collection);
        collection.QueryIndexes.Returns(indexes);
        string[] fields = ["customerId", "createdAt"];

        await fixture.Manager.CreateSecondaryIndexAsync(
            "primary",
            "app",
            "orders",
            "receipts",
            "ix_customer_created",
            fields,
            AbortToken
        );

        await indexes
            .Received(1)
            .CreateIndexAsync(
                "ix_customer_created",
                Arg.Is<IEnumerable<string>>(actual => actual.SequenceEqual(fields)),
                Arg.Any<CreateQueryIndexOptions>()
            );
    }

    [Fact]
    public async Task should_build_deferred_indexes_on_requested_bucket()
    {
        var fixture = _CreateFixture([]);
        var indexes = Substitute.For<IQueryIndexManager>();
        fixture.Cluster.QueryIndexes.Returns(indexes);

        await fixture.Manager.BuildDeferredIndexesAsync("primary", "app", AbortToken);

        await indexes.Received(1).BuildDeferredIndexesAsync("app", Arg.Any<BuildDeferredQueryIndexOptions>());
    }

    [Fact]
    public async Task should_propagate_cancellation_before_manager_operation()
    {
        var cancellationToken = new CancellationToken(canceled: true);
        var fixture = _CreateFixture([]);

        var act = () => fixture.Manager.BuildDeferredIndexesAsync("primary", "app", cancellationToken);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_apply_timeout_across_all_retries_without_retrying_timeout_rejections()
    {
        var clusters = Substitute.For<ICouchbaseClustersProvider>();
        var cluster = Substitute.For<ICluster>();
        var indexes = Substitute.For<IQueryIndexManager>();
        var attempts = 0;

        cluster.QueryIndexes.Returns(indexes);
        clusters
            .GetClusterAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new CouchbaseClusterConnection { Cluster = cluster, Transactions = null! });
        indexes
            .BuildDeferredIndexesAsync("app", Arg.Any<BuildDeferredQueryIndexOptions>())
            .Returns(async callInfo =>
            {
                Interlocked.Increment(ref attempts);
                var token = callInfo.Arg<BuildDeferredQueryIndexOptions>().AsReadOnly().TokenValue;
                var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await using var _ = token.Register(() => gate.TrySetCanceled(token));
                await gate.Task;
            });

        var manager = new CouchbaseManager(
            clusters,
            Options.Create(
                new CouchbaseManagerOptions
                {
                    MaxRetries = 3,
                    RetryDelay = TimeSpan.Zero,
                    Timeout = TimeSpan.FromMilliseconds(50),
                }
            ),
            NullLogger<CouchbaseManager>.Instance
        );

        var act = () => manager.BuildDeferredIndexesAsync("primary", "app", AbortToken);

        await act.Should().ThrowAsync<TimeoutRejectedException>();
        attempts.Should().Be(1, "overall Timeout wraps Retry, so a timeout rejection must not be retried");
    }

    [Fact]
    public async Task should_clear_scope_cache_on_scope_exists_exception_and_collection_creation()
    {
        var fixture = _CreateFixture([]);
        fixture
            .Collections.GetAllScopesAsync(Arg.Any<GetAllScopesOptions?>())
            .Returns(
                Task.FromResult<IEnumerable<ScopeSpec>>([]),
                Task.FromResult<IEnumerable<ScopeSpec>>([_Scope("orders")]),
                Task.FromResult<IEnumerable<ScopeSpec>>([_Scope("orders", "receipts")])
            );
        fixture
            .Collections.CreateScopeAsync("orders", Arg.Any<CreateScopeOptions?>())
            .Returns(_ => Task.FromException(new ScopeExistsException("orders")));

        var scope = Substitute.For<IScope>();
        var collection = Substitute.For<ICouchbaseCollection>();
        var indexes = Substitute.For<ICollectionQueryIndexManager>();
        scope.Name.Returns("orders");
        fixture.Bucket.ScopeAsync("orders").Returns(scope);
        scope.CollectionAsync("receipts").Returns(collection);
        collection.QueryIndexes.Returns(indexes);
        indexes
            .GetAllIndexesAsync(Arg.Any<GetAllQueryIndexOptions>())
            .Returns(
                Task.FromResult<IEnumerable<QueryIndex>>([new QueryIndex { Name = "#primary", IsPrimary = true }])
            );

        var created = await fixture.Manager.CreateScopeAsync("primary", "app", "orders", AbortToken);
        created.Should().Be(CreateScopeStatus.Success);

        // Must not throw KeyNotFoundException due to stale _scopesCache after ScopeExistsException.
        await fixture.Manager.CreateCollectionsAsync(
            "primary",
            "app",
            "orders",
            new HashSet<string>(StringComparer.Ordinal) { "receipts" },
            AbortToken
        );

        // Second CreateCollectionsAsync must see the newly created collection in a refreshed cache and not recreate it.
        await fixture.Manager.CreateCollectionsAsync(
            "primary",
            "app",
            "orders",
            new HashSet<string>(StringComparer.Ordinal) { "receipts" },
            AbortToken
        );

        await fixture
            .Collections.Received(1)
            .CreateCollectionAsync(
                "orders",
                "receipts",
                Arg.Any<CreateCollectionSettings>(),
                Arg.Any<CreateCollectionOptions>()
            );
        await fixture.Collections.Received(3).GetAllScopesAsync(Arg.Any<GetAllScopesOptions?>());
    }

    [Fact]
    public async Task should_not_let_stale_scope_read_overwrite_newer_cache_invalidation()
    {
        var slowRead = new TaskCompletionSource<IEnumerable<ScopeSpec>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var readCount = 0;
        var fixture = _CreateFixture([]);
        fixture
            .Collections.GetAllScopesAsync(Arg.Any<GetAllScopesOptions?>())
            .Returns(_ =>
            {
                var call = Interlocked.Increment(ref readCount);
                return call switch
                {
                    1 => slowRead.Task,
                    2 => Task.FromResult<IEnumerable<ScopeSpec>>([_Scope("existing")]),
                    _ => Task.FromResult<IEnumerable<ScopeSpec>>([_Scope("existing"), _Scope("orders")]),
                };
            });

        // Reader 1 starts a read-only check for an already-existing scope (does not clear the cache on completion).
        var reader1 = fixture.Manager.CreateScopeAsync("primary", "app", "existing", AbortToken);
        // Writer 2 creates "orders" and invalidates the cache while reader 1's snapshot is still in flight.
        var writer2 = await fixture.Manager.CreateScopeAsync("primary", "app", "orders", AbortToken);
        writer2.Should().Be(CreateScopeStatus.Success);

        // Reader 1's stale snapshot (missing "orders") completes AFTER writer 2 invalidated the cache.
        slowRead.SetResult([_Scope("existing")]);
        (await reader1).Should().Be(CreateScopeStatus.Exist);

        // Next call must NOT see reader 1's stale snapshot that omitted "orders".
        var check = await fixture.Manager.CreateScopeAsync("primary", "app", "orders", AbortToken);
        check.Should().Be(CreateScopeStatus.Exist);
    }

    [Fact]
    public async Task should_propagate_cancellation_from_create_scope_instead_of_returning_failed()
    {
        var fixture = _CreateFixture([]);
        using var cts = new CancellationTokenSource();
        fixture
            .Collections.CreateScopeAsync("orders", Arg.Any<CreateScopeOptions?>())
            .Returns(async callInfo =>
            {
                var token = callInfo.Arg<CreateScopeOptions?>()?.AsReadOnly().CancellationToken
                    ?? CancellationToken.None;
                await cts.CancelAsync();
                token.ThrowIfCancellationRequested();
            });

        var act = () => fixture.Manager.CreateScopeAsync("primary", "app", "orders", cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_forward_cancellation_token_to_scope_lookup_and_primary_index_creation()
    {
        var fixture = _CreateFixture([_Scope("orders", "receipts")]);
        using var cts = new CancellationTokenSource();
        CancellationToken? scopesToken = null;
        CancellationToken? primaryIndexToken = null;

        fixture
            .Collections.GetAllScopesAsync(Arg.Any<GetAllScopesOptions?>())
            .Returns(callInfo =>
            {
                scopesToken = callInfo.Arg<GetAllScopesOptions?>()?.AsReadOnly().CancellationToken;
                return Task.FromResult<IEnumerable<ScopeSpec>>([_Scope("orders", "receipts")]);
            });

        var scope = Substitute.For<IScope>();
        var collection = Substitute.For<ICouchbaseCollection>();
        var indexes = Substitute.For<ICollectionQueryIndexManager>();
        fixture.Bucket.ScopeAsync("orders").Returns(scope);
        scope.CollectionAsync("receipts").Returns(collection);
        collection.QueryIndexes.Returns(indexes);
        indexes
            .GetAllIndexesAsync(Arg.Any<GetAllQueryIndexOptions>())
            .Returns(Task.FromResult<IEnumerable<QueryIndex>>([]));
        indexes
            .CreatePrimaryIndexAsync(Arg.Any<CreatePrimaryQueryIndexOptions>())
            .Returns(callInfo =>
            {
                primaryIndexToken = callInfo.Arg<CreatePrimaryQueryIndexOptions>().AsReadOnly().TokenValue;
                return Task.CompletedTask;
            });

        await fixture.Manager.CreateCollectionsAsync(
            "primary",
            "app",
            "orders",
            new HashSet<string>(StringComparer.Ordinal) { "receipts" },
            cts.Token
        );

        scopesToken.Should().Be(cts.Token);
        primaryIndexToken.Should().NotBeNull();
        primaryIndexToken!.Value.CanBeCanceled.Should().BeTrue();
    }

    [Fact]
    public async Task should_reject_null_scope_name_and_pass_configured_timeout_to_index_creation()
    {
        var configuredTimeout = TimeSpan.FromSeconds(30);
        var clusters = Substitute.For<ICouchbaseClustersProvider>();
        var cluster = Substitute.For<ICluster>();
        var bucket = Substitute.For<IBucket>();
        var collections = Substitute.For<ICouchbaseCollectionManager>();
        var scope = Substitute.For<IScope>();
        var collection = Substitute.For<ICouchbaseCollection>();
        var indexes = Substitute.For<ICollectionQueryIndexManager>();

        bucket.Name.Returns("app");
        bucket.Collections.Returns(collections);
        cluster.BucketAsync("app").Returns(bucket);
        bucket.ScopeAsync("orders").Returns(scope);
        scope.CollectionAsync("receipts").Returns(collection);
        collection.QueryIndexes.Returns(indexes);
        clusters
            .GetClusterAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new CouchbaseClusterConnection { Cluster = cluster, Transactions = null! });
        collections
            .GetAllScopesAsync(Arg.Any<GetAllScopesOptions?>())
            .Returns(Task.FromResult<IEnumerable<ScopeSpec>>([_Scope("orders", "receipts")]));
        indexes
            .GetAllIndexesAsync(Arg.Any<GetAllQueryIndexOptions>())
            .Returns(Task.FromResult<IEnumerable<QueryIndex>>([]));

        TimeSpan? secondaryTimeout = null;
        TimeSpan? primaryTimeout = null;
        indexes
            .CreateIndexAsync("ix_test", Arg.Any<IEnumerable<string>>(), Arg.Any<CreateQueryIndexOptions>())
            .Returns(callInfo =>
            {
                secondaryTimeout = callInfo.Arg<CreateQueryIndexOptions>().AsReadOnly().TimeoutValue;
                return Task.CompletedTask;
            });
        indexes
            .CreatePrimaryIndexAsync(Arg.Any<CreatePrimaryQueryIndexOptions>())
            .Returns(callInfo =>
            {
                primaryTimeout = callInfo.Arg<CreatePrimaryQueryIndexOptions>().AsReadOnly().TimeoutValue;
                return Task.CompletedTask;
            });

        var manager = new CouchbaseManager(
            clusters,
            Options.Create(
                new CouchbaseManagerOptions
                {
                    MaxRetries = 1,
                    RetryDelay = TimeSpan.Zero,
                    Timeout = configuredTimeout,
                }
            ),
            NullLogger<CouchbaseManager>.Instance
        );

        var nullScopeAct = () =>
            manager.CreateSecondaryIndexAsync("primary", "app", null!, "receipts", "ix_test", ["id"], AbortToken);
        await nullScopeAct.Should().ThrowAsync<ArgumentNullException>().WithParameterName("scopeName");

        await manager.CreateSecondaryIndexAsync("primary", "app", "orders", "receipts", "ix_test", ["id"], AbortToken);
        await manager.CreateCollectionsAsync(
            "primary",
            "app",
            "orders",
            new HashSet<string>(StringComparer.Ordinal) { "receipts" },
            AbortToken
        );

        secondaryTimeout.Should().Be(configuredTimeout);
        primaryTimeout.Should().Be(configuredTimeout);
    }

    private static ManagerFixture _CreateFixture(IEnumerable<ScopeSpec> scopes)
    {
        var clusters = Substitute.For<ICouchbaseClustersProvider>();
        var cluster = Substitute.For<ICluster>();
        var bucket = Substitute.For<IBucket>();
        var collections = Substitute.For<ICouchbaseCollectionManager>();
        bucket.Name.Returns("app");
        bucket.Collections.Returns(collections);
        cluster.BucketAsync("app").Returns(bucket);
        clusters
            .GetClusterAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new CouchbaseClusterConnection { Cluster = cluster, Transactions = null! });
        collections.GetAllScopesAsync(Arg.Any<GetAllScopesOptions?>()).Returns(Task.FromResult(scopes));

        var manager = new CouchbaseManager(
            clusters,
            Options.Create(
                new CouchbaseManagerOptions
                {
                    MaxRetries = 1,
                    RetryDelay = TimeSpan.Zero,
                    Timeout = TimeSpan.FromSeconds(5),
                }
            ),
            NullLogger<CouchbaseManager>.Instance
        );

        return new(manager, clusters, cluster, bucket, collections);
    }

    private static ScopeSpec _Scope(string scope, params string[] collections)
    {
        return new(scope) { Collections = [.. collections.Select(name => new CollectionSpec(scope, name))] };
    }

    private sealed record ManagerFixture(
        CouchbaseManager Manager,
        ICouchbaseClustersProvider Clusters,
        ICluster Cluster,
        IBucket Bucket,
        ICouchbaseCollectionManager Collections
    );
}
