// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tests.TestSetup;

namespace Tests;

[Collection<SettingsTestFixture>]
public sealed class EntityFrameworkSettingKeysConformanceTests(SettingsTestFixture fixture)
    : SettingKeysConformanceTests
{
    protected override async Task<IHost> CreateHostAsync(Action<IServiceCollection> configureServices)
    {
        await fixture.ResetAsync();

        return new HostFactory(fixture).Create(configureServices);
    }

    // The suite is this class's base, so the host setup of the other classes comes from a helper.
    private sealed class HostFactory(SettingsTestFixture fixture) : SettingsTestBase(fixture)
    {
        public IHost Create(Action<IServiceCollection> configureServices)
        {
            return CreateHost(builder => configureServices(builder.Services));
        }
    }
}
