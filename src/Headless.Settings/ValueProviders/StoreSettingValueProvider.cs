// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.UnitOfWork;

namespace Headless.Settings;

/// <summary>Base class for <see cref="ISettingValueProvider"/> implementations that delegate persistence to an <see cref="ISettingValueStore"/>.</summary>
public abstract class StoreSettingValueProvider(ISettingValueStore store) : IEnlistableSettingValueProvider
{
    /// <inheritdoc/>
    public abstract string Name { get; }

    /// <inheritdoc/>
    public abstract SettingScope Scope { get; }

    /// <inheritdoc/>
    public bool StoresEncryptedValues => true;

    internal ISettingValueStore Store { get; } = store;

    /// <inheritdoc/>
    public async Task<string?> GetOrDefaultAsync(
        SettingDefinition setting,
        string? providerKey = null,
        CancellationToken cancellationToken = default
    )
    {
        return await Store
            .GetOrDefaultAsync(setting.Name, Name, NormalizeProviderKey(providerKey), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<List<SettingValue>> GetAllAsync(
        SettingDefinition[] settings,
        string? providerKey = null,
        CancellationToken cancellationToken = default
    )
    {
        return await Store
            .GetAllAsync(
                settings.Select(x => x.Name).ToHashSet(StringComparer.Ordinal),
                Name,
                NormalizeProviderKey(providerKey),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task SetAsync(
        SettingDefinition setting,
        string value,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        await Store
            .SetAsync(setting.Name, value, Name, NormalizeProviderKey(providerKey), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task ClearAsync(
        SettingDefinition setting,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        await Store
            .DeleteAsync(setting.Name, Name, NormalizeProviderKey(providerKey), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<string>> DeleteAllAsync(string? providerKey, CancellationToken cancellationToken)
    {
        return Store.DeleteAsync(Name, NormalizeProviderKey(providerKey), cancellationToken);
    }

    /// <inheritdoc/>
    public async Task SetAllAsync(
        IReadOnlyList<KeyValuePair<SettingDefinition, string?>> values,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        var valuesByName = new Dictionary<string, string?>(values.Count, StringComparer.Ordinal);

        foreach (var (setting, value) in values)
        {
            valuesByName[setting.Name] = value;
        }

        await Store
            .SetAllAsync(valuesByName, Name, NormalizeProviderKey(providerKey), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public Task<string?> GetOrDefaultEnlistedAsync(
        IUnitOfWork unitOfWork,
        SettingDefinition setting,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        return Store.GetOrDefaultEnlistedAsync(
            unitOfWork,
            setting.Name,
            Name,
            NormalizeProviderKey(providerKey),
            cancellationToken
        );
    }

    /// <inheritdoc/>
    public Task<List<SettingValue>> GetAllEnlistedAsync(
        IUnitOfWork unitOfWork,
        SettingDefinition[] settings,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        return Store.GetAllEnlistedAsync(
            unitOfWork,
            settings.Select(x => x.Name).ToHashSet(StringComparer.Ordinal),
            Name,
            NormalizeProviderKey(providerKey),
            cancellationToken
        );
    }

    /// <inheritdoc/>
    public Task SetAllEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyList<KeyValuePair<SettingDefinition, string?>> values,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        var valuesByName = new Dictionary<string, string?>(values.Count, StringComparer.Ordinal);

        foreach (var (setting, value) in values)
        {
            valuesByName[setting.Name] = value;
        }

        return Store.SetAllEnlistedAsync(
            unitOfWork,
            valuesByName,
            Name,
            NormalizeProviderKey(providerKey),
            cancellationToken
        );
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<string>> DeleteAllEnlistedAsync(
        IUnitOfWork unitOfWork,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        return Store.DeleteEnlistedAsync(unitOfWork, Name, NormalizeProviderKey(providerKey), cancellationToken);
    }

    /// <inheritdoc/>
    public Task<VersionedSettingValues> GetAllVersionedAsync(
        IReadOnlyList<SettingDefinition> settings,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        return Store.GetAllVersionedAsync(
            settings.Select(x => x.Name).ToHashSet(StringComparer.Ordinal),
            Name,
            NormalizeProviderKey(providerKey),
            cancellationToken
        );
    }

    /// <inheritdoc/>
    public Task<string> SetAllVersionedAsync(
        IReadOnlyList<KeyValuePair<SettingDefinition, string?>> values,
        string? providerKey,
        string expectedVersion,
        CancellationToken cancellationToken = default
    )
    {
        var valuesByName = new Dictionary<string, string?>(values.Count, StringComparer.Ordinal);

        foreach (var (setting, value) in values)
        {
            valuesByName[setting.Name] = value;
        }

        return Store.SetAllVersionedAsync(
            valuesByName,
            Name,
            NormalizeProviderKey(providerKey),
            expectedVersion,
            cancellationToken
        );
    }

    /// <inheritdoc/>
    public Task<string> SetAllVersionedEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyList<KeyValuePair<SettingDefinition, string?>> values,
        string? providerKey,
        string expectedVersion,
        CancellationToken cancellationToken
    )
    {
        var valuesByName = new Dictionary<string, string?>(values.Count, StringComparer.Ordinal);

        foreach (var (setting, value) in values)
        {
            valuesByName[setting.Name] = value;
        }

        return Store.SetAllVersionedEnlistedAsync(
            unitOfWork,
            valuesByName,
            Name,
            NormalizeProviderKey(providerKey),
            expectedVersion,
            cancellationToken
        );
    }

    /// <summary>The key <see cref="GetOrDefaultAsync"/> reads the store with for <paramref name="providerKey"/>.</summary>
    internal string? ResolveProviderKey(string? providerKey)
    {
        return NormalizeProviderKey(providerKey);
    }

    /// <summary>Normalizes the provider key before it is forwarded to the store. Override to apply provider-specific scoping logic.</summary>
    /// <param name="providerKey">The raw provider key supplied by the caller.</param>
    /// <returns>The normalized key to use when accessing the store, or <see langword="null"/> if not scoped.</returns>
    protected virtual string? NormalizeProviderKey(string? providerKey)
    {
        return providerKey;
    }
}
