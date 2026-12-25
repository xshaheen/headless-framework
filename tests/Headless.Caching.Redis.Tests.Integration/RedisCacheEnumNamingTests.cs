// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Caching;
using Headless.Serializer;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

[Collection(nameof(RedisCacheFixture))]
public sealed class RedisCacheEnumNamingTests(RedisCacheFixture fixture) : TestBase
{
    [Theory]
    [InlineData(true, "in_transit")]
    [InlineData(false, "inTransit")]
    public async Task should_write_an_entry_in_the_host_spelling_and_read_one_written_before_it(
        bool named,
        string expected
    )
    {
        // given
        await using var before = _Provider(named: false);
        await using var provider = _Provider(named);
        var cache = provider.GetRequiredService<ICache>();
        var key = Faker.Random.AlphaNumeric(12);
        var oldKey = Faker.Random.AlphaNumeric(12);
        var value = new CachedShipment(ShipmentState.InTransit);

        // when
        await cache.UpsertAsync(key, value, TimeSpan.FromMinutes(5), AbortToken);
        await before.GetRequiredService<ICache>().UpsertAsync(oldKey, value, TimeSpan.FromMinutes(5), AbortToken);

        // then
        var stored = (string?)await fixture.ConnectionMultiplexer.GetDatabase().StringGetAsync(key);
        stored.Should().Contain($"\"{expected}\"");
        (await cache.GetAsync<CachedShipment>(key, AbortToken)).Value.Should().Be(value);
        (await cache.GetAsync<CachedShipment>(oldKey, AbortToken)).Value.Should().Be(value);
    }

    private ServiceProvider _Provider(bool named)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddHeadlessCaching(setup =>
            setup.UseRedis(options => options.ConnectionMultiplexer = fixture.ConnectionMultiplexer)
        );

        if (named)
        {
            services.AddHeadlessEnumNaming(JsonNamingPolicy.SnakeCaseLower, EnumStorageNaming.MemberName);
        }

        return services.BuildServiceProvider();
    }

    public enum ShipmentState
    {
        Packed = 0,
        InTransit = 1,
    }

    public sealed record CachedShipment(ShipmentState State);
}
