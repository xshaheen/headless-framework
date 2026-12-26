// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.DistributedLocks.InMemory;
using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class HeadlessPrefixSetupTests : TestBase
{
    [Theory]
    [InlineData(null, null, "distributed-lock:orders")]
    [InlineData("wt1", null, "wt1:distributed-lock:orders")]
    [InlineData("wt1", "locks:", "wt1:locks:orders")]
    public async Task should_put_the_host_prefix_once_in_front_of_the_stored_lock_name(
        string? hostPrefix,
        string? keyPrefix,
        string expected
    )
    {
        // given
        await using var provider = _BuildProvider(hostPrefix, keyPrefix);

        // when
        await using var lease = await provider
            .GetRequiredService<IDistributedLock>()
            .AcquireAsync("orders", cancellationToken: AbortToken);

        // then
        var stored = await provider
            .GetRequiredService<InMemoryDistributedLockStorage>()
            .GetAllByPrefixAsync(prefix: "", AbortToken);
        stored.Keys.Should().Equal(expected);
    }

    [Fact]
    public async Task should_keep_the_host_prefix_out_of_the_key_prefix_option()
    {
        // given: the database providers read this option and must not see the host prefix
        await using var provider = _BuildProvider(hostPrefix: "wt1", keyPrefix: "locks:");

        // then
        provider.GetRequiredService<IOptions<DistributedLockOptions>>().Value.KeyPrefix.Should().Be("locks:");
    }

    private static ServiceProvider _BuildProvider(string? hostPrefix, string? keyPrefix)
    {
        var services = new ServiceCollection();
        services.AddLogging();

        if (hostPrefix is not null)
        {
            services.ConfigureHeadlessPrefix(hostPrefix);
        }

        services.AddHeadlessDistributedLocks(setup =>
        {
            if (keyPrefix is not null)
            {
                setup.ConfigureOptions(options => options.KeyPrefix = keyPrefix);
            }

            setup.UseInMemory();
        });

        return services.BuildServiceProvider();
    }
}
