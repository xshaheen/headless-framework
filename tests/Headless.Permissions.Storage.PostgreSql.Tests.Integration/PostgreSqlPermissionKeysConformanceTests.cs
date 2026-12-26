// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

[Collection<PostgreSqlPermissionsFixture>]
public sealed class PostgreSqlPermissionKeysConformanceTests(PostgreSqlPermissionsFixture fixture)
    : PermissionKeysConformanceTests
{
    private const string _Schema = "permission_keys";

    protected override async Task<IHost> CreateHostAsync(Action<IServiceCollection> configureServices)
    {
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        var host = fixture.CreateHost(_Schema, configureServices: services =>
        {
            // The definition manager takes a lock only for the dynamic store, which this host leaves off.
            services.AddSingleton(Substitute.For<IDistributedLock>());
            configureServices(services);
        });
        await host.StartAsync(AbortToken);

        return host;
    }
}
