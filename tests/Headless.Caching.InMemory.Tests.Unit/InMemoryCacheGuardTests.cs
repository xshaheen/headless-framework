// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>Guard contracts of the <see cref="InMemoryCache"/> public surface: cancellation, disposal, and argument validation.</summary>
public sealed class InMemoryCacheGuardTests : TestBase
{
    private readonly FakeTimeProvider _timeProvider = new();

    private InMemoryCache _CreateCache()
    {
        return new(_timeProvider, new InMemoryCacheOptions());
    }

    #region Cancellation

    [Fact]
    public async Task should_throw_operation_canceled_when_token_already_cancelled()
    {
        // given
        using var cache = _CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // when
        var get = () => cache.GetAsync<string>(key, cts.Token).AsTask();
        var upsert = () => cache.UpsertAsync(key, "value", TimeSpan.FromMinutes(5), cts.Token).AsTask();
        var remove = () => cache.RemoveAsync(key, cts.Token).AsTask();

        // then - every public entry point observes the token before doing any work
        await get.Should().ThrowAsync<OperationCanceledException>();
        await upsert.Should().ThrowAsync<OperationCanceledException>();
        await remove.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_throw_without_invoking_factory_when_get_or_add_token_already_cancelled()
    {
        // given
        using var cache = _CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var factoryCalls = 0;
        var options = new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5) };
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // when
        var act = () =>
            cache
                .GetOrAddAsync<string>(
                    key,
                    _ =>
                    {
                        factoryCalls++;
                        return ValueTask.FromResult<string?>("value");
                    },
                    options,
                    cts.Token
                )
                .AsTask();

        // then - a dead token must not trigger factory (stampede) work
        await act.Should().ThrowAsync<OperationCanceledException>();
        factoryCalls.Should().Be(0);
    }

    #endregion

    #region Disposal

    [Fact]
    public async Task should_throw_object_disposed_when_used_after_dispose()
    {
        // given
        var cache = _CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        await cache.UpsertAsync(key, "value", TimeSpan.FromMinutes(5), AbortToken);

        // when
        cache.Dispose();

        // then - the disposal contract for a shared singleton: fail fast, not silently misbehave
        var get = () => cache.GetAsync<string>(key, AbortToken).AsTask();
        var upsert = () => cache.UpsertAsync(key, "value", TimeSpan.FromMinutes(5), AbortToken).AsTask();
        var remove = () => cache.RemoveAsync(key, AbortToken).AsTask();

        await get.Should().ThrowAsync<ObjectDisposedException>();
        await upsert.Should().ThrowAsync<ObjectDisposedException>();
        await remove.Should().ThrowAsync<ObjectDisposedException>();
    }

    #endregion

    #region Argument Validation

    [Fact]
    public async Task should_reject_negative_expiration_when_upsert()
    {
        // given - zero has dedicated evict semantics; negative must be rejected outright
        using var cache = _CreateCache();
        var key = Faker.Random.AlphaNumeric(10);

        // when
        var act = () => cache.UpsertAsync(key, "value", TimeSpan.FromSeconds(-1), AbortToken).AsTask();

        // then
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task should_reject_negative_expiration_when_try_insert()
    {
        // given
        using var cache = _CreateCache();
        var key = Faker.Random.AlphaNumeric(10);

        // when
        var act = () => cache.TryInsertAsync(key, "value", TimeSpan.FromSeconds(-1), AbortToken).AsTask();

        // then
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task should_reject_null_or_empty_key(string? key)
    {
        // given - the Ordinal-keyed store relies on non-empty keys
        using var cache = _CreateCache();

        // when
        var get = () => cache.GetAsync<string>(key!, AbortToken).AsTask();
        var upsert = () => cache.UpsertAsync(key!, "value", TimeSpan.FromMinutes(5), AbortToken).AsTask();

        // then
        await get.Should().ThrowAsync<ArgumentException>();
        await upsert.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task should_reject_empty_key_in_upsert_all_and_get_all_and_deduplicate_get_all_keys()
    {
        // given
        using var cache = _CreateCache();
        await cache.UpsertAsync("k1", 42, TimeSpan.FromMinutes(5), AbortToken);

        // when / then — empty key is refused in both UpsertAllAsync and GetAllAsync
        var upsertAllEmpty = () =>
            cache
                .UpsertAllAsync(
                    new Dictionary<string, int>(StringComparer.Ordinal) { [""] = 1 },
                    TimeSpan.FromMinutes(5),
                    AbortToken
                )
                .AsTask();
        var getAllEmpty = () => cache.GetAllAsync<int>([""], AbortToken).AsTask();

        await upsertAllEmpty.Should().ThrowAsync<ArgumentException>();
        await getAllEmpty.Should().ThrowAsync<ArgumentException>();

        // and — duplicate keys in GetAllAsync are deduplicated
        var hitCount = 0;
        using var sub = cache.Events.Hit.AddHandler(_ => Interlocked.Increment(ref hitCount));
        var map = await cache.GetAllAsync<int>(["k1", "k1"], AbortToken);
        await ((CacheEventsHub)cache.Events).DrainAsync(AbortToken);
        map.Should().ContainSingle().Which.Value.Value.Should().Be(42);
        Volatile.Read(ref hitCount).Should().Be(1);
    }

    [Fact]
    public async Task should_reject_nul_character_in_key_prefix_and_cache_keys()
    {
        // given
        var validator = new InMemoryCacheOptionsValidator();
        var validationResult = validator.Validate(new InMemoryCacheOptions { KeyPrefix = "app\0:" });

        // then — validator rejects NUL in KeyPrefix
        validationResult.IsValid.Should().BeFalse();
        validationResult.Errors.Should().Contain(e => e.PropertyName == nameof(InMemoryCacheOptions.KeyPrefix));

        // and — direct construction also rejects NUL in KeyPrefix
        var ctorAct = () => new InMemoryCache(_timeProvider, new InMemoryCacheOptions { KeyPrefix = "app\0:" });
        ctorAct.Should().Throw<ArgumentException>();

        // and — runtime operations reject NUL in cache keys
        using var cache = _CreateCache();
        var upsertAct = () => cache.UpsertAsync("user\0id", "v", TimeSpan.FromMinutes(5), AbortToken).AsTask();
        var getAct = () => cache.GetAsync<string>("user\0id", AbortToken).AsTask();
        await upsertAct.Should().ThrowAsync<ArgumentException>();
        await getAct.Should().ThrowAsync<ArgumentException>();

        // and — bulk operations validate all keys up front without partial mutation
        var insertAllAct = () =>
            cache
                .TryInsertAllAsync(
                    new Dictionary<string, int>(StringComparer.Ordinal) { ["good"] = 1, ["bad\0"] = 2 },
                    TimeSpan.FromMinutes(5),
                    AbortToken
                )
                .AsTask();
        await insertAllAct.Should().ThrowAsync<ArgumentException>();
        (await cache.ExistsAsync("good", AbortToken)).Should().BeFalse();

        await cache.UpsertAsync("good", 1, TimeSpan.FromMinutes(5), AbortToken);
        var removeAllAct = () => cache.RemoveAllAsync(["good", "bad\0"], AbortToken).AsTask();
        await removeAllAct.Should().ThrowAsync<ArgumentException>();
        (await cache.ExistsAsync("good", AbortToken)).Should().BeTrue();
    }

    #endregion
}
