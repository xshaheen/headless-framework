// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Couchbase;
using Couchbase.Client.Transactions;
using Couchbase.Client.Transactions.Config;
using Couchbase.Linq;
using Headless.Checks;
using Microsoft.Extensions.Logging;

namespace Headless.Couchbase.Context;

/// <summary>
/// Base Couchbase bucket context that exposes scope-and-collection-aware N1QL querying and a
/// high-level transaction API. Subclass this type and declare <c>IDocumentSet&lt;T&gt;</c> properties
/// annotated with <c>CouchbaseCollectionAttribute</c> to map entity types to collections.
/// </summary>
/// <remarks>
/// Instances are created and initialized by <c>CouchbaseBucketContextInitializer</c>, which
/// reflectively wires each <c>IDocumentSet&lt;T&gt;</c> property to its scope and collection. Do not
/// construct subclasses manually; use <c>IBucketContextProvider</c> instead.
/// </remarks>
public class CouchbaseBucketContext(IBucket bucket, Transactions transactions, ILogger<CouchbaseBucketContext> logger)
    : BucketContext(bucket)
{
    #region Query

    // Fragile: binds to Linq2Couchbase's NON-PUBLIC BucketContext.Query(string, string, BucketQueryOptions)
    // overload via reflection. A Linq2Couchbase upgrade that renames or reshapes that overload fails here at
    // runtime (type initialization), not at compile time — re-verify on every Linq2Couchbase version bump.
    private static readonly MethodInfo _QueryMethod = typeof(BucketContext).GetMethod(
        name: "Query",
        bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic,
        types: [typeof(string), typeof(string), typeof(BucketQueryOptions)]
    )
        ?? throw new InvalidOperationException(
            "NonPublic|Instance Query(string, string, BucketQueryOptions) method not found in BucketContext class."
        );

    /// <summary>
    /// Returns an <see cref="IQueryable{T}"/> scoped to the specified Couchbase scope and collection.
    /// Delegates to the non-public <c>BucketContext.Query</c> overload via reflection.
    /// </summary>
    /// <typeparam name="T">The document type to query.</typeparam>
    /// <param name="scope">The Couchbase scope name.</param>
    /// <param name="collection">The Couchbase collection name.</param>
    /// <param name="options">Optional query options controlling scan consistency and other behavior.</param>
    /// <returns>A LINQ queryable targeting the specified scope and collection.</returns>
    public IQueryable<T> Query<T>(string scope, string collection, BucketQueryOptions options = BucketQueryOptions.None)
    {
        return QueryInvoker<T>.Invoke(this, scope, collection, options);
    }

    /// <summary>Binds the non-public overload once per document type instead of reflecting on every query.</summary>
    private static class QueryInvoker<T>
    {
        public static readonly Func<BucketContext, string, string, BucketQueryOptions, IQueryable<T>> Invoke =
            _QueryMethod
                .MakeGenericMethod(typeof(T))
                .CreateDelegate<Func<BucketContext, string, string, BucketQueryOptions, IQueryable<T>>>();
    }

    #endregion

    #region Transactions

    /// <summary>
    /// Executes <paramref name="operation"/> within a Couchbase ACID transaction. The SDK commits when the
    /// operation returns and rolls back when it throws, retrying the whole operation on transient conflicts, so the
    /// operation must be safe to run more than once.
    /// </summary>
    /// <param name="operation">The transactional work to perform. Throw to roll back.</param>
    /// <param name="config">Optional per-transaction overrides (timeout, durability, etc.).</param>
    /// <param name="cancellationToken">
    /// A token to observe before the transaction begins. The Couchbase transactions SDK
    /// (<c>Transactions.RunAsync</c>) exposes no <see cref="CancellationToken"/> hook, so the token is
    /// honored only up front; once the SDK transaction loop starts it runs to completion, SDK timeout, or
    /// failure. Bound in-transaction duration with <paramref name="config"/> (timeout / durability) instead.
    /// </param>
    public async Task ExecuteTransactionAsync(
        Func<AttemptContext, Task> operation,
        PerTransactionConfig? config = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(operation);
        cancellationToken.ThrowIfCancellationRequested();
        config ??= PerTransactionConfigBuilder.Create().Build();

        try
        {
            var transactionResult = await transactions.RunAsync(operation, config).ConfigureAwait(false);

            logger.LogTransactionCompleted(
                transactionResult.TransactionId,
                transactionResult.UnstagingComplete,
                transactionResult.Logs
            );
        }
        catch (Exception e)
        {
            logger.LogTransactionFailed(e);

            throw;
        }
    }

    #endregion
}

internal static partial class CouchbaseBucketContextLoggerExtensions
{
    [LoggerMessage(
        EventId = 5200,
        EventName = "TransactionCompleted",
        Level = LogLevel.Information,
        Message = "[{TransactionId}] Transaction completed with UnstagingCompleted: {UnstagingCompleted} and logs {Logs}"
    )]
    internal static partial void LogTransactionCompleted(
        this ILogger logger,
        string? transactionId,
        bool unstagingCompleted,
        IEnumerable<string> logs
    );

    [LoggerMessage(
        EventId = 5201,
        EventName = "TransactionFailed",
        Level = LogLevel.Error,
        Message = "Transaction failed"
    )]
    internal static partial void LogTransactionFailed(this ILogger logger, Exception exception);
}
