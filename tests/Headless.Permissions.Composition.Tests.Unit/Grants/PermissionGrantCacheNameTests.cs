// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.DistributedLocks;
using Headless.Hosting;
using Headless.Permissions;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Grants;

/// <summary>
/// <see cref="PermissionManagementOptions.PermissionGrantCacheName"/> selects the cache the grant store reads and writes
/// and the EF repository updates; without it, both stay on the default cache.
/// </summary>
public sealed class PermissionGrantCacheNameTests : TestBase
{
    private const string _CacheName = "permissions";

    // A file under the test output: EnsureCreated and the repository's own contexts must reach the same database.
    private readonly string _databasePath = Path.Combine(
        AppContext.BaseDirectory,
        $"permissions-{Guid.NewGuid():N}.db"
    );

    [Theory]
    [InlineData(_CacheName)]
    [InlineData(null)]
    [InlineData("")]
    public async Task should_read_write_and_invalidate_grants_in_the_selected_cache(string? cacheName)
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(TimeProvider.System);
        services.AddHeadlessGuidGenerator();
        services.AddSingleton(Substitute.For<IDistributedLock>());
        services.AddHeadlessCaching(setup =>
        {
            setup.UseInMemory();
            setup.AddNamed(_CacheName, instance => instance.UseInMemory());
        });
        services.AddDbContextFactory<GrantsDbContext>(options =>
            options.UseSqlite($"Data Source={_databasePath};Pooling=False")
        );
        services.AddHeadlessPermissions(setup =>
        {
            setup.ConfigureOptions(options => options.PermissionGrantCacheName = cacheName);
            setup.UseEntityFramework<GrantsDbContext>();
        });
        await using var provider = services.BuildServiceProvider();

        await using (
            var db = await provider
                .GetRequiredService<IDbContextFactory<GrantsDbContext>>()
                .CreateDbContextAsync(AbortToken)
        )
        {
            await db.Database.EnsureCreatedAsync(AbortToken);
        }

        var defaultCache = provider.GetRequiredService<ICache>();
        var namedCache = provider.GetRequiredService<ICacheProvider>().GetCache(_CacheName);
        var (selected, other) = string.Equals(cacheName, _CacheName, StringComparison.Ordinal)
            ? (namedCache, defaultCache)
            : (defaultCache, namedCache);
        var store = provider.GetRequiredService<IPermissionGrantStore>();
        var repository = provider.GetRequiredService<IPermissionGrantRepository>();

        // when - the store writes
        await store.GrantAsync("Orders.Read", "Role", "admin", AbortToken);

        // then
        (await selected.GetCountAsync(cancellationToken: AbortToken)).Should().Be(1);
        (await other.GetCountAsync(cancellationToken: AbortToken)).Should().Be(0);

        // when - a direct repository delete
        var record = await repository.FindAsync("Orders.Read", "Role", "admin", AbortToken);
        await repository.DeleteAsync(record!, AbortToken);

        // then - the store reads the status the repository put in the selected cache
        (await store.IsGrantedAsync("Orders.Read", "Role", "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
        (await other.GetCountAsync(cancellationToken: AbortToken)).Should().Be(0);

        // when - the store invalidates
        await store.GrantAsync("Orders.Read", "Role", "admin", AbortToken);
        await store.RevokeAsync("Orders.Read", "Role", "admin", AbortToken);

        // then
        (await store.IsGrantedAsync("Orders.Read", "Role", "admin", AbortToken))
            .Should()
            .NotBe(PermissionGrantStatus.Granted);
        (await other.GetCountAsync(cancellationToken: AbortToken)).Should().Be(0);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        File.Delete(_databasePath);
        await base.DisposeAsyncCore();
    }

    public sealed class GrantsDbContext(DbContextOptions<GrantsDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureHeadlessPermissions(new PermissionsStorageOptions(), StorageNamingStyle.PascalCase);
        }
    }
}
