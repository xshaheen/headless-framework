// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using BenchmarkDotNet.Attributes;
using Headless.Caching;
using Headless.Context;
using Headless.Permissions;
using Headless.Permissions.Resources;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Headless.Management.Benchmarks;

/// <summary>What the cached grants of the checked permissions decide.</summary>
public enum GrantOutcome
{
    /// <summary>One role grants each permission.</summary>
    Granted,

    /// <summary>One role grants each permission and the user is denied it, so the denial wins.</summary>
    Denied,
}

/// <summary>The permission check of one request, for a user with two roles and every grant in the cache.</summary>
public class PermissionCheckBenchmarks
{
    private const int _Count = 20;

    private readonly BenchmarkUser _user = new();
    private InMemoryCache _cache = null!;
    private PermissionManager _manager = null!;
    private Permission[] _permissions = null!;

    [Params(GrantOutcome.Granted, GrantOutcome.Denied)]
    public GrantOutcome Outcome { get; set; }

    [GlobalSetup]
    public async Task SetupAsync()
    {
        _permissions =
        [
            .. Enumerable
                .Range(0, _Count)
                .Select(static i =>
                    Permission.FromRuntimeName(string.Create(CultureInfo.InvariantCulture, $"Orders.Action{i}"))
                ),
        ];
        var group = new PermissionGroupDefinition("Orders");

        foreach (var permission in _permissions)
        {
            group.AddChild(permission);
        }

        _cache = BenchmarkCache.Create();

        foreach (var name in _permissions.Select(static x => x.Name))
        {
            await _SetAsync(name, PermissionGrantProviderNames.Role, "admin", isGranted: true);
            await _SetAsync(name, PermissionGrantProviderNames.Role, "editor", isGranted: null);
            await _SetAsync(
                name,
                PermissionGrantProviderNames.User,
                BenchmarkUser.Id.ToString(),
                isGranted: Outcome == GrantOutcome.Denied ? false : null
            );
        }

        var definitions = new Definitions(group.Permissions);
        var store = new PermissionGrantStore(
            definitions,
            Untouched.Create<IPermissionGrantRepository>(),
            Untouched.Create<IGuidGenerator>(),
            new Cache<PermissionGrantCacheItem>(_cache),
            new BenchmarkTenant(),
            Options.Create(new PermissionManagementOptions()),
            NullLogger<PermissionGrantStore>.Instance
        );
        _manager = new PermissionManager(
            definitions,
            new Providers([new RolePermissionGrantProvider(store), new UserPermissionGrantProvider(store)]),
            store,
            new DefaultPermissionErrorsDescriptor(),
            Untouched.Create<IHostIdentityAccessor>(),
            new BenchmarkTenant()
        );

        var one = await CheckOne();
        var many = await CheckTwenty();
        var expected = Outcome == GrantOutcome.Granted;

        if (one.IsGranted != expected || many.Any(x => x.IsGranted != expected))
        {
            throw new InvalidOperationException("The cached grants did not decide the check.");
        }
    }

    [GlobalCleanup]
    public void Cleanup() => _cache.Dispose();

    [Benchmark(Description = "Check one permission")]
    public Task<GrantedPermissionResult> CheckOne() => _manager.GetAsync(_permissions[0], _user);

    [Benchmark(Description = "Check 20 permissions")]
    public Task<IReadOnlyList<GrantedPermissionResult>> CheckTwenty() => _manager.GetAllAsync(_permissions, _user);

    private async Task _SetAsync(string name, string providerName, string providerKey, bool? isGranted) =>
        await _cache.UpsertAsync(
            PermissionGrantCacheItem.CalculateCacheKey(name, providerName, providerKey),
            new PermissionGrantCacheItem(isGranted),
            TimeSpan.FromHours(1)
        );

    private sealed class Definitions(IReadOnlyList<PermissionDefinition> permissions) : IPermissionDefinitionManager
    {
        private readonly Dictionary<string, Task<PermissionDefinition?>> _byName = permissions.ToDictionary(
            static x => x.Name,
            static x => Task.FromResult<PermissionDefinition?>(x),
            StringComparer.Ordinal
        );

        public Task<PermissionDefinition?> FindAsync(string name, CancellationToken cancellationToken = default) =>
            _byName[name];

        public Task<IReadOnlyList<PermissionDefinition>> GetPermissionsAsync(
            CancellationToken cancellationToken = default
        ) => Task.FromResult(permissions);

        public Task<IReadOnlyList<PermissionGroupDefinition>> GetGroupsAsync(
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();
    }

    private sealed class Providers(IReadOnlyList<IPermissionGrantProvider> providers) : IPermissionGrantProviderManager
    {
        public IReadOnlyList<IPermissionGrantProvider> ValueProviders => providers;
    }
}
