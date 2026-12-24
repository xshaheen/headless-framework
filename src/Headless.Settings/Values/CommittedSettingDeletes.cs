// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Threading;

namespace Headless.Settings;

/// <summary>
/// Carries the names a store delete removed past the cache fault it then throws. The fault replaces the return value
/// that lists them, and the setting manager still has to announce the change, because the rows are gone.
/// </summary>
internal static class CommittedSettingDeletes
{
    private static readonly AmbientValue<HashSet<string>> _Names = new();

    /// <summary>
    /// Adds every name reported in the current flow to <paramref name="names"/> until the returned handle is disposed.
    /// </summary>
    [MustDisposeResource]
    public static IDisposable CollectInto(HashSet<string> names) => _Names.Push(names);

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
}
