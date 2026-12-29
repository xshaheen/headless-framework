// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Context;
using Headless.Encryption;
using Headless.Testing.AspNetCore;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class HeadlessTestServerHostStateTests : TestBase
{
    [Fact]
    public async Task should_give_each_server_its_own_host_name()
    {
        // given
        await using var first = new HeadlessTestServer<Program>(services => services.AddHeadlessHostIdentity());
        await using var second = new HeadlessTestServer<Program>(services => services.AddHeadlessHostIdentity());

        // when
        await first.InitializeAsync();
        await second.InitializeAsync();

        // then
        _HostName(first).Should().NotBe(_HostName(second));
    }

    [Fact]
    public async Task should_keep_the_host_name_the_caller_set()
    {
        // given
        await using var server = new HeadlessTestServer<Program>(services =>
            services.AddHeadlessHostIdentity(options => options.HostName = "node-a")
        );

        // when
        await server.InitializeAsync();

        // then
        _HostName(server).Should().Be("node-a");
    }

    [Fact]
    public async Task should_clear_in_memory_caches_and_data_keys_when_the_database_resets()
    {
        // given
        await using var connection = await TestSqliteConnection.CreateAsync(AbortToken);
        var dataKeys = Substitute.For<IDataKeyCacheInvalidator>();
        await using var server = _CreateResettableServer(connection, services =>
        {
            services.AddHeadlessCaching(setup =>
            {
                setup.UseInMemory();
                setup.AddNamed("orders", instance => instance.UseInMemory());
            });
            services.AddSingleton(dataKeys);
        });
        await server.InitializeAsync();
        var defaultCache = server.Services.GetRequiredService<ICache>();
        var namedCache = server.Services.GetRequiredService<ICacheProvider>().GetCache("orders");
        await defaultCache.UpsertAsync("grant", "stale", TimeSpan.FromHours(1), AbortToken);
        await namedCache.UpsertAsync("order", "stale", TimeSpan.FromHours(1), AbortToken);

        // when
        await server.ResetDatabaseAsync(AbortToken);

        // then
        (await defaultCache.ExistsAsync("grant", AbortToken)).Should().BeFalse();
        (await namedCache.ExistsAsync("order", AbortToken)).Should().BeFalse();
        dataKeys.Received(1).Clear();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_clear_related_servers_when_the_database_resets(bool resetThroughVariant)
    {
        // given
        await using var connection = await TestSqliteConnection.CreateAsync(AbortToken);
        await using var server = _CreateResettableServer(connection, services =>
            services.AddHeadlessCaching(setup => setup.UseInMemory())
        );
        await server.InitializeAsync();
        var variant = await server.DeriveAsync();
        var serverCache = server.Services.GetRequiredService<ICache>();
        var variantCache = variant.Services.GetRequiredService<ICache>();
        await serverCache.UpsertAsync("grant", "stale", TimeSpan.FromHours(1), AbortToken);
        await variantCache.UpsertAsync("grant", "stale", TimeSpan.FromHours(1), AbortToken);

        // when
        await (resetThroughVariant ? variant : server).ResetDatabaseAsync(AbortToken);

        // then
        (await serverCache.ExistsAsync("grant", AbortToken)).Should().BeFalse();
        (await variantCache.ExistsAsync("grant", AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_not_flush_a_cache_that_is_not_in_memory_when_the_database_resets()
    {
        // given
        await using var connection = await TestSqliteConnection.CreateAsync(AbortToken);
        var sharedCache = Substitute.For<IRemoteCache>();
        await using var server = _CreateResettableServer(connection, services =>
        {
            services.AddSingleton(sharedCache);
            services.AddSingleton<ICache>(sharedCache);
        });
        await server.InitializeAsync();

        // when
        await server.ResetDatabaseAsync(AbortToken);

        // then
        await sharedCache.DidNotReceiveWithAnyArgs().FlushAsync(CancellationToken.None);
    }

    [Fact]
    public async Task should_flush_in_memory_cache_registered_only_as_default_cache_when_the_database_resets()
    {
        // given
        await using var connection = await TestSqliteConnection.CreateAsync(AbortToken);
        var overrideCache = Substitute.For<IInMemoryCache>();
        await using var server = _CreateResettableServer(connection, services =>
        {
            services.AddSingleton<ICache>(overrideCache);
        });
        await server.InitializeAsync();

        // when
        await server.ResetDatabaseAsync(AbortToken);

        // then
        await overrideCache.Received(1).FlushAsync(Arg.Any<CancellationToken>());
    }

    private static HeadlessTestServer<Program> _CreateResettableServer(
        SqliteConnection connection,
        Action<IServiceCollection> configureTestServices
    )
    {
        var server = new HeadlessTestServer<Program>(configureTestServices);
        server.ConfigureDatabaseReset(options => options.ConnectionProvider = _ => connection);

        return server;
    }

    private static string _HostName(HeadlessTestServer<Program> server)
    {
        return server.Services.GetRequiredService<IHostIdentityAccessor>().HostName;
    }
}
