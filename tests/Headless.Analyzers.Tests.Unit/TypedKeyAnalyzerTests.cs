// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests;

public sealed class TypedKeyAnalyzerTests : TestBase
{
    [Theory]
    [InlineData("cache.GetAsync<int>(\"orders\")", "GetAsync", "orders", "CacheEntry<int>")]
    [InlineData("cache.ExistsAsync(key: \"a\" + \"b\")", "ExistsAsync", "ab", "CacheEntry<TValue>")]
    [InlineData("cache.RemoveAsync(Key)", "RemoveAsync", "from.const", "CacheEntry<TValue>")]
    [InlineData("cache.RemoveAsync($\"{Key}.x\")", "RemoveAsync", "from.const.x", "CacheEntry<TValue>")]
    [InlineData("cache.RemoveAllAsync([\"orders\", computed])", "RemoveAllAsync", "orders", "CacheEntry<TValue>")]
    [InlineData(
        "cache.RemoveAllAsync(new[] { computed, \"orders\" })",
        "RemoveAllAsync",
        "orders",
        "CacheEntry<TValue>"
    )]
    [InlineData(
        "cache.RemoveAllAsync(new List<string> { computed, \"orders\" })",
        "RemoveAllAsync",
        "orders",
        "CacheEntry<TValue>"
    )]
    [InlineData(
        "cache.UpsertAllAsync(new Dictionary<string, int> { [\"orders\"] = 1 }, null)",
        "UpsertAllAsync",
        "orders",
        "CacheEntry<int>"
    )]
    [InlineData(
        "cache.TryInsertAllAsync(new Dictionary<string, int> { { \"orders\", 1 } }, null)",
        "TryInsertAllAsync",
        "orders",
        "CacheEntry<int>"
    )]
    [InlineData("cache.GetAsync<int>(map.Count > 0 ? \"orders\" : computed)", "GetAsync", "orders", "CacheEntry<int>")]
    [InlineData(
        "cache.GetAsync<int>(map.Count switch { 0 => computed, _ => \"orders\" })",
        "GetAsync",
        "orders",
        "CacheEntry<int>"
    )]
    [InlineData("cache.GetAsync<int>(computed ?? \"orders\")", "GetAsync", "orders", "CacheEntry<int>")]
    [InlineData("typed.GetAsync(\"orders\")", "GetAsync", "orders", "CacheEntry<Order>")]
    [InlineData("own.GetAsync<int>(\"orders\")", "GetAsync", "orders", "CacheEntry<int>")]
    public async Task should_report_a_constant_cache_key(string call, string member, string key, string declaration)
    {
        var diagnostic = await _SingleAsync(call);

        diagnostic.Id.Should().Be("HF3004");
        diagnostic
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .StartWith($"'{member}' takes the literal cache key \"{key}\"")
            .And.Contain($"'static readonly {declaration} Name = new(\"{key}\")'");
    }

    [Theory]
    [InlineData("locks.AcquireAsync(\"seed\")", "AcquireAsync")]
    [InlineData("locks.TryAcquireAllAsync([\"seed\", computed])", "TryAcquireAllAsync")]
    [InlineData("locks.TryUsingAsync(\"seed\", () => Task.CompletedTask)", "TryUsingAsync")]
    [InlineData("readWrite.AcquireReadLockAsync(\"seed\")", "AcquireReadLockAsync")]
    [InlineData("readWrite.AcquireAllReadAsync([\"seed\", computed])", "AcquireAllReadAsync")]
    [InlineData("semaphores.CreateSemaphore(\"seed\", 2)", "CreateSemaphore")]
    [InlineData(
        "Headless.DistributedLocks.SqlServer.SqlServerDistributedLock.TryAcquireWithTransaction(\"seed\", transaction)",
        "TryAcquireWithTransaction"
    )]
    [InlineData("unit.AcquireAsync(\"seed\")", "AcquireAsync")]
    [InlineData("unit.TryAcquireShared(\"seed\")", "TryAcquireShared")]
    [InlineData(
        "new DistributedReadWriteLockRequest(\"seed\", DistributedLockMode.Read)",
        "DistributedReadWriteLockRequest"
    )]
    [InlineData("new DistributedSemaphoreRequest(\"seed\", 2)", "DistributedSemaphoreRequest")]
    public async Task should_report_a_constant_lock_resource(string call, string member)
    {
        var diagnostic = await _SingleAsync(call);

        diagnostic.Id.Should().Be("HF3004");
        diagnostic
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .StartWith($"'{member}' takes the literal lock resource \"seed\"")
            .And.Contain("'static readonly LockKey Name = new(\"seed\")'");
    }

    [Fact]
    public async Task should_suggest_a_name_the_declaration_accepts()
    {
        var diagnostic = await _SingleAsync("locks.AcquireAsync(\"legacy:seed\")");

        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("new(\"legacy.seed\")");
    }

    [Theory]
    [InlineData("cache.GetAsync<int>(computed)")]
    [InlineData("cache.GetAsync<int>($\"orders:{computed}\")")]
    [InlineData("cache.GetAsync<int>(\"orders:\" + computed)")]
    [InlineData("cache.GetAsync<int>(string.Concat(\"orders\", \":1\"))")]
    [InlineData("cache.RemoveByPrefixAsync(\"orders:\")")]
    [InlineData("cache.GetAsync(Orders, \"literal value\")")]
    [InlineData("cache.GetAsync(Latest)")]
    [InlineData("cache.UpsertAsync(computed, \"literal value\", TimeSpan.Zero)")]
    [InlineData(
        "cache.UpsertAsync<IDictionary<string, int>>(computed, new Dictionary<string, int> { [\"field\"] = 1 }, null)"
    )]
    [InlineData("cache.UpsertAllAsync(new Dictionary<string, string> { [computed] = \"literal value\" }, null)")]
    [InlineData("locks.AcquireAsync(computed)")]
    [InlineData("locks.AcquireAsync(Wallet, \"literal value\")")]
    [InlineData("locks.TryUsingAsync(Wallet, \"literal value\", () => Task.CompletedTask)")]
    [InlineData("locks.RenewAsync(computed, \"literal lease\")")]
    [InlineData("unit.AcquireAsync(Wallet, \"literal value\")")]
    [InlineData("map.TryGetValue(key: \"orders\", out _)")]
    [InlineData("new LockAcquisitionTimeoutException(\"seed\")")]
    public async Task should_report_nothing_for_a_computed_or_typed_key(string call)
    {
        (await _AnalyzeAsync(call)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_report_nothing_for_a_private_helper_of_a_cache()
    {
        const string source = """
            public interface IOwnCache : ICache
            {
                static void Report(string? computed) => Log(computed ?? "none");

                private static void Log(string key) => Console.WriteLine(key);
            }
            """;

        (await AnalyzerHarness.AnalyzeAsync(source, AbortToken)).Should().BeEmpty();
    }

    private async Task<Diagnostic> _SingleAsync(string expression)
    {
        return (await _AnalyzeAsync(expression)).Should().ContainSingle().Subject;
    }

    private Task<System.Collections.Immutable.ImmutableArray<Diagnostic>> _AnalyzeAsync(string expression)
    {
        return AnalyzerHarness.AnalyzeAsync(
            $$"""
            public sealed class Order;

            public interface IOwnCache : ICache
            {
                new ValueTask<CacheValue<T>> GetAsync<T>(string cacheKey, CancellationToken token = default);
            }

            public static class Sample
            {
                private const string Key = "from.const";
                private static readonly CacheEntry<string, int> Orders = new("orders");
                private static readonly CacheEntry<int> Latest = new("latest");
                private static readonly LockKey<string> Wallet = new("wallet");

                public static object M(
                    ICache cache,
                    ICache<Order> typed,
                    IOwnCache own,
                    IDistributedLock locks,
                    IDistributedReadWriteLock readWrite,
                    IDistributedSemaphoreProvider semaphores,
                    UnitOfWorkTransactionLocks unit,
                    System.Data.Common.DbTransaction transaction,
                    Dictionary<string, int> map,
                    string computed
                )
                {
                    return {{expression}};
                }
            }
            """,
            AbortToken
        );
    }
}
