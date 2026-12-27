// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Couchbase.KeyValue;
using Headless.Couchbase.Context;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tests;

public sealed class CouchbaseBucketContextTests : TestBase
{
    [Fact]
    public async Task should_honor_cancellation_before_starting_transaction()
    {
        var cluster = CouchbaseTestFactory.CreateCluster();
        var context = new TestBucketContext(
            CouchbaseTestFactory.CreateBucket(cluster),
            CouchbaseTestFactory.CreateTransactions(cluster),
            NullLogger<CouchbaseBucketContext>.Instance
        );
        var cancellationToken = new CancellationToken(canceled: true);
        var operationCalled = false;

        var act = () =>
            context.ExecuteTransactionAsync(
                _ =>
                {
                    operationCalled = true;
                    return Task.CompletedTask;
                },
                cancellationToken: cancellationToken
            );

        await act.Should().ThrowAsync<OperationCanceledException>();
        operationCalled.Should().BeFalse();
    }

    [Fact]
    public void should_create_scope_and_collection_queryable()
    {
        var cluster = CouchbaseTestFactory.CreateCluster();
        var bucket = CouchbaseTestFactory.CreateBucket(cluster);
        var scope = Substitute.For<IScope>();
        var collection = Substitute.For<ICouchbaseCollection>();
        bucket.Name.Returns("app");
        bucket.Scope("sales").Returns(scope);
        scope.Name.Returns("sales");
        scope.Bucket.Returns(bucket);
        scope.Collection("orders").Returns(collection);
        collection.Name.Returns("orders");
        collection.Scope.Returns(scope);
        var context = new TestBucketContext(
            bucket,
            CouchbaseTestFactory.CreateTransactions(cluster),
            NullLogger<CouchbaseBucketContext>.Instance
        );

        var query = context.Query<TestDocument>("sales", "orders");

        query.ElementType.Should().Be<TestDocument>();
        _GetQueryKeyspace(query).Should().Be(("sales", "orders"));
    }

    [Fact]
    public async Task should_reject_null_operation_before_logging_transaction_failure()
    {
        var cluster = CouchbaseTestFactory.CreateCluster();
        var logger = Substitute.For<ILogger<CouchbaseBucketContext>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var context = new TestBucketContext(
            CouchbaseTestFactory.CreateBucket(cluster),
            CouchbaseTestFactory.CreateTransactions(cluster),
            logger
        );

        var act = () => context.ExecuteTransactionAsync(null!, cancellationToken: AbortToken);

        await act.Should().ThrowAsync<ArgumentNullException>().WithParameterName("operation");
        logger.ReceivedCalls().Should().NotContain(call => call.GetMethodInfo().Name == nameof(ILogger.Log));
    }

    [Fact]
    public void should_declare_unique_logger_event_ids_across_assembly()
    {
        var eventIds = typeof(CouchbaseBucketContext)
            .Assembly.GetTypes()
            .SelectMany(static type =>
                type.GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            )
            .Select(static method => method.GetCustomAttribute<LoggerMessageAttribute>())
            .Where(static attr => attr is not null)
            .Select(static attr => attr!.EventId)
            .ToList();

        eventIds.Should().NotBeEmpty();
        eventIds.Should().OnlyHaveUniqueItems();
    }

    private static (string Scope, string Collection) _GetQueryKeyspace<T>(IQueryable<T> query)
    {
        object instance = query;
        var type = instance.GetType();
        var scope = type.GetProperty("ScopeName")?.GetValue(instance);
        var collection = type.GetProperty("CollectionName")?.GetValue(instance);

        return (scope.Should().BeOfType<string>().Subject, collection.Should().BeOfType<string>().Subject);
    }
}
