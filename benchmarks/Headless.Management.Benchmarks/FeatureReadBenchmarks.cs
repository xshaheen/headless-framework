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
    private const string _SetForTenant = "Billing.Seats";
    private const string _SetNowhere = "Billing.Export";

    private InMemoryCache _cache = null!;
    private FeatureManager _manager = null!;

    [GlobalSetup]
    public async Task SetupAsync()
    {
        _cache = BenchmarkCache.Create();
        await _SetAsync(_SetForTenant, "500");
        await _SetAsync(_SetNowhere, value: null);

        var group = new FeatureGroupDefinition("Billing");
        group.AddChild(new FeatureDefinitionCreateOptions { Name = _SetForTenant, DefaultValue = "10" });
        group.AddChild(new FeatureDefinitionCreateOptions { Name = _SetNowhere, DefaultValue = "false" });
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
        )
        {
            throw new InvalidOperationException("The cached values did not decide the read.");
        }
    }

    [GlobalCleanup]
    public void Cleanup() => _cache.Dispose();

    [Benchmark(Description = "Set at the first provider")]
    public Task<FeatureValue> ReadFirst() => _manager.GetAsync(_SetForTenant);

    [Benchmark(Description = "Set at no provider, reads the default")]
    public Task<FeatureValue> ReadDefault() => _manager.GetAsync(_SetNowhere);

    [Benchmark(Description = "One named provider, no fallback")]
    public Task<FeatureValue> ReadOwn() =>
        _manager.GetAsync(_SetForTenant, FeatureValueProviderNames.Tenant, providerKey: null, fallback: false);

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
