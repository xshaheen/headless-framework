// Copyright (c) Mahmoud Shaheen. All rights reserved.

using BenchmarkDotNet.Attributes;
using Headless.Caching;
using Headless.Context;
using Headless.Settings;
using Headless.Settings.Resources;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Headless.Management.Benchmarks;

/// <summary>One setting read down the provider chain, with every stored value in the cache.</summary>
public class SettingReadBenchmarks
{
    private static readonly Setting<string> _SetForUser = new("App.Theme", SettingScope.User);
    private static readonly Setting<string> _SetNowhere = new("App.Language", SettingScope.User);
    private static readonly Setting<string> _SetForTenant = new("App.Currency", SettingScope.Tenant);

    private InMemoryCache _cache = null!;
    private SettingManager _manager = null!;

    [GlobalSetup]
    public async Task SetupAsync()
    {
        _cache = BenchmarkCache.Create();

        foreach (var name in new[] { _SetForUser.Name, _SetNowhere.Name, _SetForTenant.Name })
        {
            var userValue = string.Equals(name, _SetForUser.Name, StringComparison.Ordinal) ? "dark" : null;
            var tenantValue = string.Equals(name, _SetForTenant.Name, StringComparison.Ordinal) ? "EUR" : null;
            await _SetAsync(name, SettingValueProviderNames.User, BenchmarkUser.Id.ToString(), userValue);
            await _SetAsync(name, SettingValueProviderNames.Tenant, BenchmarkTenant.TenantId, tenantValue);
            await _SetAsync(name, SettingValueProviderNames.Global, providerKey: null, value: null);
        }

        var definitions = new Definitions([
            new SettingDefinition(_SetForUser.Name, defaultValue: "light"),
            new SettingDefinition(_SetNowhere.Name, defaultValue: "en"),
            new SettingDefinition(_SetForTenant.Name, defaultValue: "USD", scope: SettingScope.Tenant),
        ]);
        var store = new SettingValueStore(
            Untouched.Create<ISettingValueRecordRepository>(),
            definitions,
            Untouched.Create<IGuidGenerator>(),
            new Cache<SettingValueCacheItem>(_cache),
            Options.Create(new SettingManagementOptions()),
            NullLogger<SettingValueStore>.Instance
        );
        _manager = new SettingManager(
            definitions,
            store,
            new Providers([
                new UserSettingValueProvider(store, new BenchmarkUser()),
                new TenantSettingValueProvider(store, new BenchmarkTenant()),
                new GlobalSettingValueProvider(store),
                new DefaultValueSettingValueProvider(),
            ]),
            Untouched.Create<ISettingEncryptionService>(),
            new DefaultSettingErrorsDescriptor(),
            Untouched.Create<IHostIdentityAccessor>(),
            new BenchmarkTenant()
        );

        if (
            (await ReadFirst()).Value is not "dark"
            || (await ReadDefault()).Value is not "en"
            || (await ReadOwn()).Value is not "dark"
            || (await ReadScoped()).Value is not "EUR"
            || await ReadTyped() is not "dark"
        )
        {
            throw new InvalidOperationException("The cached values did not decide the read.");
        }
    }

    [GlobalCleanup]
    public void Cleanup() => _cache.Dispose();

    [Benchmark(Description = "Set at the first provider")]
    public Task<SettingValue> ReadFirst() => _manager.GetValueAsync(_SetForUser);

    [Benchmark(Description = "Set at no provider, reads the default")]
    public Task<SettingValue> ReadDefault() => _manager.GetValueAsync(_SetNowhere);

    [Benchmark(Description = "One named provider, no fallback")]
    public Task<SettingValue> ReadOwn() =>
        _manager.GetValueAsync(_SetForUser, SettingValueProviderNames.User, providerKey: null, fallback: false);

    [Benchmark(Description = "Scope excludes the user, set for the tenant")]
    public Task<SettingValue> ReadScoped() => _manager.GetValueAsync(_SetForTenant);

    [Benchmark(Description = "Typed read, set at the first provider")]
    public Task<string> ReadTyped() => _manager.GetAsync(_SetForUser);

    private async Task _SetAsync(string name, string providerName, string? providerKey, string? value) =>
        await _cache.UpsertAsync(
            SettingValueCacheItem.CalculateCacheKey(name, providerName, providerKey),
            new SettingValueCacheItem(value),
            TimeSpan.FromHours(1)
        );

    private sealed class Definitions(IReadOnlyList<SettingDefinition> settings) : ISettingDefinitionManager
    {
        private readonly Dictionary<string, Task<SettingDefinition?>> _byName = settings.ToDictionary(
            static x => x.Name,
            static x => Task.FromResult<SettingDefinition?>(x),
            StringComparer.Ordinal
        );

        public Task<SettingDefinition?> FindAsync(string name, CancellationToken cancellationToken = default) =>
            _byName[name];

        public Task<IReadOnlyList<SettingDefinition>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(settings);
    }

    private sealed class Providers(IReadOnlyList<ISettingValueReadProvider> providers) : ISettingValueProviderManager
    {
        IReadOnlyList<ISettingValueReadProvider> ISettingValueProviderManager.Providers => providers;
    }
}
