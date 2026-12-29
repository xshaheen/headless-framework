// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Threading;

namespace Headless.Features;

/// <summary>
/// Carries the names a store delete removed past the cache fault it then throws. The fault replaces the return value
/// that lists them, and the feature manager still has to announce the change, because the rows are gone.
/// </summary>
internal static class CommittedFeatureDeletes
{
    private static readonly AmbientValue<HashSet<string>> _Names = new();
    private static readonly AmbientValue<CommittedFeatureDeleteGroups> _Groups = new();

    /// <summary>
    /// Adds every name reported in the current flow to <paramref name="names"/> until the returned handle is disposed.
    /// </summary>
    public static IDisposable CollectInto(HashSet<string> names) => _Names.Push(names);

    /// <summary>
    /// Adds every grouped (provider key, feature names) entry reported in the current flow to
    /// <paramref name="groups"/> until the returned handle is disposed.
    /// </summary>
    public static IDisposable CollectGroupedInto(CommittedFeatureDeleteGroups groups) => _Groups.Push(groups);

    /// <summary>Reports names whose delete committed although the call that deleted them is about to throw.</summary>
    public static void Report(IReadOnlyCollection<string> names)
    {
        if (_Names.Current is not { } collected)
        {
            return;
        }

        // A custom provider may run several store deletes at once.
        lock (collected)
        {
            collected.UnionWith(names);
        }
    }

    /// <summary>
    /// Reports grouped names whose delete committed although the call that deleted them is about to throw.
    /// </summary>
    public static void Report(IReadOnlyDictionary<string, List<string>> namesByKey)
    {
        if (_Groups.Current is not { } collected)
        {
            return;
        }

        lock (collected)
        {
            collected.AddRange(namesByKey);
        }
    }

    /// <summary>
    /// Reports grouped names (including null-keyed scopes) whose delete committed although the call is about to throw.
    /// </summary>
    public static void Report(CommittedFeatureDeleteGroups groups)
    {
        if (_Groups.Current is not { } collected || groups.IsEmpty)
        {
            return;
        }

        lock (collected)
        {
            collected.UnionWith(groups);
        }
    }
}

/// <summary>Accumulates deleted feature names grouped by nullable provider key.</summary>
internal sealed class CommittedFeatureDeleteGroups
{
    private HashSet<string>? _nullKeyNames;
    private readonly Dictionary<string, HashSet<string>> _byKey = [with(StringComparer.Ordinal)];

    public bool IsEmpty => (_nullKeyNames is null || _nullKeyNames.Count == 0) && _byKey.Count == 0;

    public void Add(string? providerKey, IEnumerable<string> names)
    {
        if (providerKey is null)
        {
            foreach (var name in names)
            {
                _nullKeyNames ??= [with(StringComparer.Ordinal)];
                _nullKeyNames.Add(name);
            }

            return;
        }

        HashSet<string>? set = null;

        foreach (var name in names)
        {
            if (set is null && !_byKey.TryGetValue(providerKey, out set))
            {
                set = [with(StringComparer.Ordinal)];
                _byKey[providerKey] = set;
            }

            set.Add(name);
        }
    }

    public void AddRange(IReadOnlyDictionary<string, IReadOnlyList<string>> source)
    {
        foreach (var (providerKey, names) in source)
        {
            if (names.Count > 0)
            {
                Add(providerKey, names);
            }
        }
    }

    public void AddRange(IReadOnlyDictionary<string, List<string>> source)
    {
        foreach (var (providerKey, names) in source)
        {
            if (names.Count > 0)
            {
                Add(providerKey, names);
            }
        }
    }

    public void AddRange(IReadOnlyList<KeyValuePair<string?, IReadOnlyList<string>>> source)
    {
        foreach (var (providerKey, names) in source)
        {
            if (names.Count > 0)
            {
                Add(providerKey, names);
            }
        }
    }

    public void UnionWith(CommittedFeatureDeleteGroups other)
    {
        if (other._nullKeyNames is { Count: > 0 })
        {
            Add(providerKey: null, other._nullKeyNames);
        }

        foreach (var (providerKey, names) in other._byKey)
        {
            if (names.Count > 0)
            {
                Add(providerKey, names);
            }
        }
    }

    public IReadOnlyList<KeyValuePair<string?, IReadOnlyList<string>>> ToResult()
    {
        var count = _byKey.Count + (_nullKeyNames is { Count: > 0 } ? 1 : 0);

        if (count == 0)
        {
            return [];
        }

        var result = new List<KeyValuePair<string?, IReadOnlyList<string>>>(count);

        if (_nullKeyNames is { Count: > 0 })
        {
            result.Add(new KeyValuePair<string?, IReadOnlyList<string>>(null, [.. _nullKeyNames]));
        }

        foreach (var (providerKey, names) in _byKey)
        {
            if (names.Count > 0)
            {
                result.Add(new KeyValuePair<string?, IReadOnlyList<string>>(providerKey, [.. names]));
            }
        }

        return result;
    }

    public List<(string? ProviderKey, string[] Names)> Snapshot()
    {
        var result = new List<(string? ProviderKey, string[] Names)>(
            _byKey.Count + (_nullKeyNames is { Count: > 0 } ? 1 : 0)
        );

        if (_nullKeyNames is { Count: > 0 })
        {
            result.Add((null, [.. _nullKeyNames]));
        }

        foreach (var (providerKey, names) in _byKey)
        {
            if (names.Count > 0)
            {
                result.Add((providerKey, [.. names]));
            }
        }

        return result;
    }
}
