// Copyright (c) Mahmoud Shaheen. All rights reserved.

using BenchmarkDotNet.Attributes;
using Headless.Caching;
using Headless.Context;
using Headless.Features;
using Headless.Features.Resources;
using Microsoft.Extensions.Logging.Abstractions;

namespace Headless.Management.Benchmarks;

/// <summary>One feature read down the provider chain, with every stored value in the cache.</summary>
public class FeatureReadBenchmarks
{
    private static readonly Feature<int> _SetForTenant = new("Billing.Seats");
    private static readonly Feature<bool> _SetNowhere = new("Billing.Export");

    private InMemoryCache _cache = null!;
    private FeatureManager _manager = null!;

    [GlobalSetup]
    public async Task SetupAsync()
    {
        _cache = BenchmarkCache.Create();
        await _SetAsync(_SetForTenant.Name, "500");
        await _SetAsync(_SetNowhere.Name, value: null);

        var group = new FeatureGroupDefinition("Billing");
        group.AddChild(_SetForTenant, defaultValue: 10);
        group.AddChild(_SetNowhere, defaultValue: false);
        var definitions = new Definitions(group.Features);
        var store = new FeatureValueStore(
            definitions,
            Untouched.Create<IFeatureValueRecordRepository>(),
            Untouched.Create<IGuidGenerator>(),
            _cache,
            NullLogger<FeatureValueStore>.Instance
        );
        _manager = new FeatureManager(
            definitions,
            store,
            new Providers([
                new TenantFeatureValueProvider(store, new BenchmarkTenant()),
                new DefaultValueFeatureValueProvider(),
            ]),
            new DefaultFeatureErrorsDescriptor(),
            Untouched.Create<IHostIdentityAccessor>(),
            new BenchmarkTenant()
        );

        if (
            (await ReadFirst()).Value is not "500"
            || (await ReadDefault()).Value is not "false"
            || (await ReadOwn()).Value is not "500"
            || await ReadTyped() != 500
            || await ReadEnabled()
        )
        {
            throw new InvalidOperationException("The cached values did not decide the read.");
        }
    }

    [GlobalCleanup]
    public void Cleanup() => _cache.Dispose();

    [Benchmark(Description = "Set at the first provider")]
    public Task<FeatureValue> ReadFirst() => _manager.GetValueAsync(_SetForTenant);

    [Benchmark(Description = "Set at no provider, reads the default")]
    public Task<FeatureValue> ReadDefault() => _manager.GetValueAsync(_SetNowhere);

    [Benchmark(Description = "One named provider, no fallback")]
    public Task<FeatureValue> ReadOwn() =>
        _manager.GetValueAsync(_SetForTenant, FeatureValueProviderNames.Tenant, providerKey: null, fallback: false);

    [Benchmark(Description = "Typed read, set at the first provider")]
    public Task<int> ReadTyped() => _manager.GetAsync(_SetForTenant);

    [Benchmark(Description = "On or off, reads the default")]
    public Task<bool> ReadEnabled() => _manager.IsEnabledAsync(_SetNowhere);

    private async Task _SetAsync(string name, string? value) =>
        await _cache.UpsertAsync(
            FeatureValueCacheItem.CalculateCacheKey(name, FeatureValueProviderNames.Tenant, BenchmarkTenant.TenantId),
            new FeatureValueCacheItem(value),
            TimeSpan.FromHours(1)
        );

    private sealed class Definitions(IReadOnlyList<FeatureDefinition> features) : IFeatureDefinitionManager
    {
        private readonly Dictionary<string, Task<FeatureDefinition?>> _byName = features.ToDictionary(
            static x => x.Name,
            static x => Task.FromResult<FeatureDefinition?>(x),
            StringComparer.Ordinal
        );

        public Task<FeatureDefinition?> FindAsync(string name, CancellationToken cancellationToken = default) =>
            _byName[name];

        public Task<IReadOnlyList<FeatureDefinition>> GetFeaturesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(features);

        public Task<IReadOnlyList<FeatureGroupDefinition>> GetGroupsAsync(
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();
    }

    private sealed class Providers(IReadOnlyList<IFeatureValueReadProvider> providers) : IFeatureValueProviderManager
    {
        public IReadOnlyList<IFeatureValueReadProvider> ValueProviders => providers;
    }
}
