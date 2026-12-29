// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Settings;

namespace Tests.Fakes;

public sealed class FakeSettingValueProvider : ISettingValueProvider
{
    private readonly Dictionary<(string Name, string? Key), string?> _values = [];

    public string Name { get; init; } = "Fake";

    public SettingScope Scope { get; init; } = SettingScope.Global;

    /// <summary>Number of batch reads served, so tests can assert the manager does not fan out per definition.</summary>
    public int GetAllCallCount { get; private set; }

    /// <summary>Refuses an empty batch the way the store-backed providers do.</summary>
    public bool RefuseEmptyBatch { get; init; }

    public Task<string?> GetOrDefaultAsync(
        SettingDefinition setting,
        string? providerKey = null,
        CancellationToken cancellationToken = default
    )
    {
        return Task.FromResult(_values.GetValueOrDefault((setting.Name, providerKey)));
    }

    public Task SetAsync(
        SettingDefinition setting,
        string value,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        _values[(setting.Name, providerKey)] = value;
        return Task.CompletedTask;
    }

    public Task ClearAsync(
        SettingDefinition setting,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        _values.Remove((setting.Name, providerKey));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> DeleteAllAsync(string? providerKey, CancellationToken cancellationToken)
    {
        var removed = _values.Keys.Where(x => string.Equals(x.Key, providerKey, StringComparison.Ordinal)).ToList();

        foreach (var key in removed)
        {
            _values.Remove(key);
        }

        return Task.FromResult<IReadOnlyList<string>>(removed.ConvertAll(x => x.Name));
    }

    public Task<IReadOnlyList<KeyValuePair<string?, IReadOnlyList<string>>>> DeleteAllAsync(
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken
    )
    {
        var results = new List<KeyValuePair<string?, IReadOnlyList<string>>>();

        foreach (var providerKey in providerKeys.Distinct(StringComparer.Ordinal))
        {
            var removed = _values.Keys.Where(x => string.Equals(x.Key, providerKey, StringComparison.Ordinal)).ToList();

            foreach (var key in removed)
            {
                _values.Remove(key);
            }

            if (removed.Count > 0)
            {
                results.Add(
                    new KeyValuePair<string?, IReadOnlyList<string>>(providerKey, removed.ConvertAll(x => x.Name))
                );
            }
        }

        return Task.FromResult<IReadOnlyList<KeyValuePair<string?, IReadOnlyList<string>>>>(results);
    }

    public Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteByProviderKeyPrefixAsync(
        string providerKeyPrefix,
        CancellationToken cancellationToken
    )
    {
        var removed = _values
            .Keys.Where(x => x.Key is not null && x.Key.StartsWith(providerKeyPrefix, StringComparison.Ordinal))
            .ToList();
        var grouped = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (var key in removed)
        {
            _values.Remove(key);

            if (!grouped.TryGetValue(key.Key!, out var names))
            {
                names = [];
                grouped[key.Key!] = names;
            }

            names.Add(key.Name);
        }

        return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<string>>>(
            grouped.ToDictionary(static x => x.Key, static x => (IReadOnlyList<string>)x.Value, StringComparer.Ordinal)
        );
    }

    public Task<List<SettingValue>> GetAllAsync(
        SettingDefinition[] settings,
        string? providerKey = null,
        CancellationToken cancellationToken = default
    )
    {
        GetAllCallCount++;

        if (RefuseEmptyBatch && settings.Length == 0)
        {
            throw new ArgumentException("The batch must name at least one setting.", nameof(settings));
        }

        return Task.FromResult(
            settings.Select(d => new SettingValue(d.Name, _values.GetValueOrDefault((d.Name, providerKey)))).ToList()
        );
    }

    public void SetValue(string settingName, string? value, string? providerKey = null)
    {
        _values[(settingName, providerKey)] = value;
    }

    public void Clear()
    {
        _values.Clear();
    }
}
