// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Redis;
using StackExchange.Redis;

namespace Tests;

[Collection<RedisTestFixture>]
public sealed class ReplaceIfEqualAsyncTests(RedisTestFixture fixture)
{
    private IDatabase Db => fixture.ConnectionMultiplexer.GetDatabase();
    private HeadlessRedisScriptsLoader Loader => fixture.ScriptsLoader;

    // Unique per-test keys keep these tests isolated within the shared (parallel) Redis collection
    // without a global FLUSHALL that would clobber concurrent storage tests.
    private static RedisKey _NewKey()
    {
        return (RedisKey)("replace-if-equal:" + Guid.NewGuid().ToString("N"));
    }

    [Fact]
    public async Task should_replace_when_expected_value_matches()
    {
        // given
        var key = _NewKey();
        await Db.StringSetAsync(key, "old-value");

        // when
        var result = await Loader.ReplaceIfEqualAsync(Db, key, expectedValue: "old-value", newValue: "new-value");

        // then
        result.Should().BeTrue();
        var value = await Db.StringGetAsync(key);
        value.ToString().Should().Be("new-value");
    }

    [Fact]
    public async Task should_replace_when_key_not_exists()
    {
        // given
        var key = _NewKey();

        // when
        var result = await Loader.ReplaceIfEqualAsync(Db, key, expectedValue: null, newValue: "new-value");

        // then
        result.Should().BeTrue();
        var value = await Db.StringGetAsync(key);
        value.ToString().Should().Be("new-value");
    }

    [Fact]
    public async Task should_not_replace_when_expected_value_differs()
    {
        // given
        var key = _NewKey();
        await Db.StringSetAsync(key, "old-value");

        // when
        var result = await Loader.ReplaceIfEqualAsync(Db, key, expectedValue: "wrong-value", newValue: "new-value");

        // then
        result.Should().BeFalse();
        var value = await Db.StringGetAsync(key);
        value.ToString().Should().Be("old-value");
    }

    [Fact]
    public async Task should_set_ttl_when_provided()
    {
        // given
        var key = _NewKey();
        await Db.StringSetAsync(key, "old-value");
        var ttl = TimeSpan.FromMinutes(5);

        // when
        var result = await Loader.ReplaceIfEqualAsync(
            Db,
            key,
            expectedValue: "old-value",
            newValue: "new-value",
            newTtl: ttl
        );

        // then
        result.Should().BeTrue();
        var keyTtl = await Db.KeyTimeToLiveAsync(key);
        keyTtl.Should().NotBeNull();
        keyTtl!.Value.Should().BeCloseTo(ttl, precision: TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task should_preserve_existing_ttl_when_null()
    {
        // given
        var key = _NewKey();
        var ttl = TimeSpan.FromMinutes(5);
        await Db.StringSetAsync(key, "old-value", ttl);

        // when
        var result = await Loader.ReplaceIfEqualAsync(
            Db,
            key,
            expectedValue: "old-value",
            newValue: "new-value",
            newTtl: null
        );

        // then
        result.Should().BeTrue();
        var keyTtl = await Db.KeyTimeToLiveAsync(key);
        keyTtl.Should().NotBeNull();
        keyTtl!.Value.Should().BeCloseTo(ttl, precision: TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task should_not_shorten_live_finite_ttl_when_new_ttl_is_shorter()
    {
        // given
        var key = _NewKey();
        var originalTtl = TimeSpan.FromMinutes(10);
        await Db.StringSetAsync(key, "old-value", originalTtl);

        // when
        var result = await Loader.ReplaceIfEqualAsync(
            Db,
            key,
            expectedValue: "old-value",
            newValue: "old-value",
            newTtl: TimeSpan.FromSeconds(5)
        );

        // then
        result.Should().BeTrue();
        var keyTtl = await Db.KeyTimeToLiveAsync(key);
        keyTtl.Should().NotBeNull();
        keyTtl!.Value.Should().BeGreaterThan(TimeSpan.FromMinutes(9));
    }
}
