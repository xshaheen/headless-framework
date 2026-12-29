// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Caching;
using Headless.Testing;
using Microsoft.Extensions.Logging;

namespace Tests;

public sealed class HybridCacheLoggerEventIdTests : HybridCacheTestBase
{
    [Fact]
    public void should_have_unique_logger_message_event_ids_across_hybrid_assembly()
    {
        var entries = typeof(HybridCache)
            .Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public))
            .Select(m => (Method: m, Attr: m.GetCustomAttribute<LoggerMessageAttribute>()))
            .Where(x => x.Attr is not null)
            .Select(x => (x.Attr!.EventId, Name: $"{x.Method.DeclaringType!.Name}.{x.Method.Name}"))
            .ToArray();

        entries.Should().NotBeEmpty();

        var duplicates = entries
            .GroupBy(x => x.EventId)
            .Where(g => g.Skip(1).Any())
            .Select(g => $"EventId {g.Key}: {string.Join(", ", g.Select(x => x.Name))}")
            .ToArray();

        duplicates.Should().BeEmpty("no two [LoggerMessage] methods in Headless.Caching.Hybrid may share an EventId");
    }

    [Fact]
    public async Task should_emit_distinct_event_ids_for_local_cache_hit_and_auto_recovery_item_queued()
    {
        // given — both HybridCacheLoggerExtensions and HybridCacheRecoveryQueueLoggerExtensions log on ILogger<HybridCache>
        using var logs = new RecordingLoggerProvider();
        var (cache, _, l2, _) = CreateTogglableCache(
            new HybridCacheOptions { EnableAutoRecovery = true },
            logger: logs.CreateLogger<HybridCache>()
        );
        const string key = "event-id-collision-check";

        // when — trigger AutoRecoveryItemQueued (L2 write fails) and LocalCacheHit (subsequent read hits L1)
        l2.FailWrites = true;
        await cache.UpsertAsync(key, "value", TimeSpan.FromMinutes(5), AbortToken);
        _ = await cache.GetAsync<string>(key, AbortToken);

        // then
        var queued = logs.Entries.Should().ContainSingle(e => e.EventId.Name == "AutoRecoveryItemQueued").Subject;
        var hit = logs.Entries.Should().ContainSingle(e => e.EventId.Name == "LocalCacheHit").Subject;

        queued.EventId.Id.Should().NotBe(hit.EventId.Id);
    }
}
