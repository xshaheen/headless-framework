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
    private static readonly AmbientValue<Dictionary<string, HashSet<string>>> _NamesByKey = new();

    /// <summary>
    /// Adds every name reported in the current flow to <paramref name="names"/> until the returned handle is disposed.
    /// </summary>
    public static IDisposable CollectInto(HashSet<string> names) => _Names.Push(names);

    /// <summary>
    /// Adds every grouped (provider key, feature names) entry reported in the current flow to
    /// <paramref name="namesByKey"/> until the returned handle is disposed.
    /// </summary>
    public static IDisposable CollectGroupedInto(Dictionary<string, HashSet<string>> namesByKey) =>
        _NamesByKey.Push(namesByKey);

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
        if (_NamesByKey.Current is not { } collected)
        {
            return;
        }

        lock (collected)
        {
            foreach (var (providerKey, names) in namesByKey)
            {
                if (names.Count == 0)
                {
                    continue;
                }

                if (!collected.TryGetValue(providerKey, out var set))
                {
                    set = [with(StringComparer.Ordinal)];
                    collected[providerKey] = set;
                }

                set.UnionWith(names);
            }
        }
    }
}
