// Copyright (c) Mahmoud Shaheen. All rights reserved.

// Context for the examples in docs/llms/caching.md and docs/llms/caching/: the namespaces of the Headless packages the guide documents,
// the services and values an example calls, and placeholder application types the examples name but do not declare. An
// example that declares a type of the same name uses its own.

global using Headless.Caching;
global using Headless.DistributedLocks;
global using Headless.Messaging;
global using Microsoft.AspNetCore.OutputCaching;
using System.Buffers;
using Headless.Serializer;
using StackExchange.Redis;

namespace DocsPrelude
{
    public abstract partial class Ambient
    {
        protected IConnectionMultiplexer redis = null!;
        protected IConnectionMultiplexer sessionsRedis = null!;
        protected ICache cache = null!;
        protected IOutputCacheStore outputCacheStore = null!;
        protected CacheEntryOptions options;
        protected ILogger logger = null!;
        protected CacheNotifier notifier = null!;
        protected CacheAudit audit = null!;
        protected Product product = null!;
        protected int governorateId;

        protected static ValueTask<District[]?> LoadDistrictsAsync(CancellationToken cancellationToken) => new([]);

        protected static Product[] GetProducts() => [];
    }

    public sealed record Product(int Id, string Name);

    public static class ProductCache
    {
        public static readonly CacheEntry<int, Product> ById = new("product");
    }

    public sealed record District(int Id, string Name);

    public sealed record Country(string Code, string Name);

    public sealed record SalesTotal(decimal Amount);

    public sealed record Report(string Title);

    public interface IReportRepository
    {
        ValueTask<Report?> BuildExpensiveReportAsync(CancellationToken cancellationToken);
    }

    /// <summary>Stands in for the application's own serializer.</summary>
    public sealed class MyBinarySerializer : IBinarySerializer
    {
        public void Serialize<T>(T value, IBufferWriter<byte> output) => throw new NotSupportedException();

        public void Serialize(object? value, IBufferWriter<byte> output) => throw new NotSupportedException();

        public T? Deserialize<T>(ReadOnlyMemory<byte> data) => throw new NotSupportedException();

        public T? Deserialize<T>(in ReadOnlySequence<byte> data) => throw new NotSupportedException();

        public object? Deserialize(ReadOnlyMemory<byte> data, Type type) => throw new NotSupportedException();

        public object? Deserialize(in ReadOnlySequence<byte> data, Type type) => throw new NotSupportedException();
    }

    public sealed class CacheNotifier
    {
        public ValueTask FailSafeAsync(object trigger, CancellationToken cancellationToken) => default;
    }

    public sealed class CacheAudit
    {
        public ValueTask RecordRemovalAsync(string key) => default;
    }
}
