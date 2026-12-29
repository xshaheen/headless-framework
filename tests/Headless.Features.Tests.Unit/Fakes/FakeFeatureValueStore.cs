// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Features;
using Headless.UnitOfWork;

namespace Tests.Fakes;

/// <summary>An in-memory <see cref="IFeatureValueStore"/> keyed by name, provider name, and provider key.</summary>
internal sealed class FakeFeatureValueStore : IFeatureValueStore
{
    private readonly Dictionary<(string Name, string ProviderName, string? ProviderKey), string?> _values = [];

    public IReadOnlyCollection<(string Name, string ProviderName, string? ProviderKey)> Keys => _values.Keys;

    public void Seed(string name, string providerName, string? providerKey, string value)
    {
        _values[(name, providerName, providerKey)] = value;
    }

    public string? Find(string name, string providerName, string? providerKey)
    {
        return _values.GetValueOrDefault((name, providerName, providerKey));
    }

    public Task<string?> GetOrDefaultAsync(
        string name,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        return Task.FromResult(_values.GetValueOrDefault((name, providerName, providerKey)));
    }

    public Task<List<FeatureValue>> GetAllAsync(
        HashSet<string> names,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        var values = names
            .Select(name => new FeatureValue(name, _values.GetValueOrDefault((name, providerName, providerKey))))
            .ToList();

        return Task.FromResult(values);
    }

    public Task SetAsync(
        string name,
        string value,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        _values[(name, providerName, providerKey)] = value;

        return Task.CompletedTask;
    }

    public Task DeleteAsync(
        string name,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        _values.Remove((name, providerName, providerKey));

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> DeleteAsync(
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        var keysToRemove = _values
            .Keys.Where(k =>
                string.Equals(k.ProviderName, providerName, StringComparison.Ordinal)
                && string.Equals(k.ProviderKey, providerKey, StringComparison.Ordinal)
            )
            .ToList();

        var removedNames = new List<string>(keysToRemove.Count);

        foreach (var key in keysToRemove)
        {
            _values.Remove(key);
            removedNames.Add(key.Name);
        }

        return Task.FromResult<IReadOnlyList<string>>(removedNames);
    }

    public Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteAsync(
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken
    )
    {
        var keySet = providerKeys.ToHashSet(StringComparer.Ordinal);
        var keysToRemove = _values
            .Keys.Where(k =>
                string.Equals(k.ProviderName, providerName, StringComparison.Ordinal)
                && k.ProviderKey is not null
                && keySet.Contains(k.ProviderKey)
            )
            .ToList();
        var grouped = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (var key in keysToRemove)
        {
            _values.Remove(key);

            if (!grouped.TryGetValue(key.ProviderKey!, out var names))
            {
                names = [];
                grouped[key.ProviderKey!] = names;
            }

            names.Add(key.Name);
        }

        return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<string>>>(
            grouped.ToDictionary(static x => x.Key, static x => (IReadOnlyList<string>)x.Value, StringComparer.Ordinal)
        );
    }

    public Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteByProviderKeyPrefixAsync(
        string providerName,
        string providerKeyPrefix,
        CancellationToken cancellationToken
    )
    {
        var keysToRemove = _values
            .Keys.Where(k =>
                string.Equals(k.ProviderName, providerName, StringComparison.Ordinal)
                && k.ProviderKey is not null
                && k.ProviderKey.StartsWith(providerKeyPrefix, StringComparison.Ordinal)
            )
            .ToList();
        var grouped = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (var key in keysToRemove)
        {
            _values.Remove(key);

            if (!grouped.TryGetValue(key.ProviderKey!, out var names))
            {
                names = [];
                grouped[key.ProviderKey!] = names;
            }

            names.Add(key.Name);
        }

        return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<string>>>(
            grouped.ToDictionary(static x => x.Key, static x => (IReadOnlyList<string>)x.Value, StringComparer.Ordinal)
        );
    }

    public Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken
    )
    {
        throw new NotSupportedException("The fake cannot run inside a unit of work.");
    }

    public Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteByProviderKeyPrefixEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        string providerKeyPrefix,
        CancellationToken cancellationToken
    )
    {
        throw new NotSupportedException("The fake cannot run inside a unit of work.");
    }

    public Task SetAllAsync(
        IReadOnlyDictionary<string, string?> values,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        foreach (var (name, value) in values)
        {
            if (value is null)
            {
                _values.Remove((name, providerName, providerKey));
            }
            else
            {
                _values[(name, providerName, providerKey)] = value;
            }
        }

        return Task.CompletedTask;
    }

    public Task<string> SetAllVersionedEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyDictionary<string, string?> values,
        string providerName,
        string? providerKey,
        string expectedVersion,
        CancellationToken cancellationToken
    )
    {
        throw new NotSupportedException("The fake keeps no versions.");
    }
}
